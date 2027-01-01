# Embedding in .NET, and how the VM works

The shared VM is a library (`src/Cameo.Runtime`, no dependencies outside the base class library) with a
small embedding API in `ScriptEngine`. This page covers the API, the permissions and library
levels a host controls, and the design of the virtual machine.

* [Python and Native AOT with SharpUnits](../examples/native-aot/README.md)
* [The embedding API](#the-embedding-api)
* [Template tags from the host](#template-tags-from-the-host)
* [Strings at the boundary](#strings-at-the-boundary)
* [Permissions](#permissions)
* [Library levels](#library-levels)
* [Futures from the host](#futures-from-the-host)
* [Databases from the host](#databases-from-the-host)
* [Stopping a run](#stopping-a-run)
* [The pipeline](#the-pipeline)
* [The VM](#the-vm)

## The embedding API

```csharp
using Cameo.Runtime;
using Cameo.Runtime.Vm;

var engine = new ScriptEngine();

// Expose a host function
engine.State.SetGlobal("add", Value.FromFunction((ref CallContext c) =>
    c.Return(Value.FromInt(c.CheckInt(0) + c.CheckInt(1))), "add"));

try
{
    Value[] results = engine.RunString("""
        local record Point
           x: number
           y: number
        end
        local p: Point = { x = 1, y = 2 }
        return p.x + p.y
        """);
    Console.WriteLine(results[0]);          // 3
}
catch (TealCompileException e)              // syntax and type errors, with positions
{
    foreach (var d in e.Diagnostics) Console.WriteLine(d);
}
catch (LuaException e)                      // run-time errors (carry the error value + traceback)
{
    Console.WriteLine(e.Message);
}
```

Host functions receive their arguments through `CallContext` (`c[0]`, `c.CheckInt(i)`,
`c.CheckString(i)`, …) and return with `c.Return(...)`. `engine.State.Call(fn, args)` calls
back into Teal code. Output of `print`/`io.write` goes to `engine.State.Stdout`.

### Typed host interop (`Register`, `Expose`, `DefineValue`)

For strongly typed .NET hosts (and `CameoEngine`), `Register`, `Expose`, and `DefineValue`
marshal .NET values automatically **and** register the generated signatures with the static
type checker so scripts need no manual `global` declarations:

```csharp
using Cameo.Runtime.Interop;

public sealed class Inventory
{
    private readonly Dictionary<string, int> _stock = new() { ["apple"] = 3 };
    [Expose] public string Owner { get; set; } = "shop";
    [Expose] public int Count(string item) => _stock.GetValueOrDefault(item);
    public void Wipe() => _stock.Clear(); // hidden because [Expose] opts in
}

engine.Register("add", (int a, int b) => a + b, threadSafe: true);
engine.Register("fetch", async (string k) => await LookupAsync(k), asFuture: true);
engine.Expose("inventory", new Inventory());
engine.DefineValue("weights", new[] { 1.5, 2.5, 3.0 });
```

- `Register(name, delegate, asFuture: false, threadSafe: false)` binds .NET primitives,
  strings, `FloatArray`, `List`/`Dict`, arrays/dictionaries, and C# default parameters;
  `asFuture: true` bridges `Task`/`Task<T>` to `Future<T>`, and `threadSafe: true`
  propagates the function to `parallel.map` / `Future.parallel` workers.
- `Expose(name, target)` exposes public properties as live fields and public methods as
  bound functions (camelCase by default; override with `[Expose("...")]` or exclude with
  `[Hide]`; overloads, generics, and `ref`/`Span` parameters throw `ArgumentException`).
- `DefineValue(name, value)` converts a .NET value into a typed global (including
  `SharpUnits.Quantity<double>`, preserving its compile-time physical dimension); returned
  sequences poll the VM step/abort budget per element so unbounded `IEnumerable<T>` stops
  cleanly.
- `[Unit("Ohm")]` (`Cameo.Runtime.Interop.UnitAttribute`) annotates host `double`/`float`/`decimal`
  parameters (or sequences like `double[]`, or direct `SharpUnits.Quantity<double>` parameters and
  return values) with a physical unit expression. On numeric parameters (`AllowNumber = true` by
  default), Cameo scripts may pass either a plain `number` (interpreted in the target unit) or a
  dimensionally compatible `SharpUnits.Quantity` (automatically converted into the target unit at
  runtime), while incompatible dimensions (such as Volts passed to an `"Ohm"` parameter) are
  rejected at compile time by the Cameo type checker. Set `AllowNumber = false` to require a
  `SharpUnits.Quantity` exclusively.
- `DeclareGlobal(tealDeclaration)` adds custom static declarations directly to the checker.

For low-level `State.SetGlobal` bindings that bypass `Register`/`Expose`, declare globals
in the script (`global add: function(integer, integer): integer`) or in a `.d.tl` file.

### Template tags from the host

A [tagged template](language.md#tagged-templates) such as `typst$"= {title}"` calls the global
`typst` with two lists. `Register` turns them into arrays. Use `Value[]` for the holes to
receive them unconverted, including userdata:

```csharp
// A host type. MetaFor returns one metatable per VM, shared by every instance.
sealed class Content(LuaState state, string text) : IUserdata
{
    public string Text => text;
    public string TypeName => "Content";
    public Table? Metatable { get => state.MetaFor("Content"); set { } }
}

// Lets Register use Content in signatures. The checker sees it as the type "Content".
sealed class ContentMarshaller : IHostTypeMarshaller
{
    public bool CanMarshal(Type t) => t == typeof(Content);
    public string GetTealType(Type t, UnitAttribute? unit) => "Content";
    public string GetTealValueType(object value, Type t) => "Content";
    public object? FromLuaValue(LuaState s, Value v, Type t, UnitAttribute? unit, string label, int index) =>
        v.O as Content ?? throw new LuaException($"{label}: argument {index + 1} must be Content");
    public Value ToLuaValue(LuaState s, object value, Type t) => Value.FromUserdata(value);
}

static string Render(Value v) => v.O is Content c ? c.Text : v.ToText();

engine.State.RegisterExtension(state => state.MetaFor("Content").SetStr("__add", Value.FromFunction(
    (ref CallContext c) => c.Return(Value.FromUserdata(new Content(c.L, Render(c[0]) + Render(c[1])))), "Content.__add")));
engine.State.RegisterHostTypeMarshaller(new ContentMarshaller());
engine.DeclareGlobal("""
    global record Content
        userdata
        metamethod __add: function(Content | string, Content | string): Content
    end
    """);
engine.Register("typst", (string[] parts, Value[] values) =>
{
    var sb = new StringBuilder(parts[0]);
    for (int i = 0; i < values.Length; i++) sb.Append(Render(values[i])).Append(parts[i + 1]);
    return new Content(engine.State, sb.ToString());
});
```

Declare the type before registering functions that mention it. A low-level `State.SetGlobal`
function reads the arguments as `(LuaList)c[0].O!`, using `Count` and the zero-based indexer.
Declare its signature with `DeclareGlobal("global typst: function(parts: List<string>, values: List<any>): Content")`.
Implement `IValueTransferable` on the type if values must cross into parallel workers.

### Inspect and run the same checked source

A host that needs declarations or inferred types before execution can prepare
one source once. Register the host API first. The returned analysis includes
the symbols, globals and warnings that `Analyze` captures.

```csharp
using var engine = new CameoEngine();
var (ast, result, program) = engine.PrepareChecked("let n = 21\nreturn n * 2", "chapter.cameo");
foreach (var diagnostic in result.Errors) Console.Error.WriteLine(diagnostic);
if (program is not null) Console.WriteLine(program.Run()[0].I); // 42
```

Syntax and type errors leave `program` null even if ordinary execution has
type checking disabled. Bytecode emission still raises `CameoCompileException`
on failure. The engine emits bytecode before handing the syntax tree to the
host. Editing the tree or clearing diagnostics cannot authorize different code.

Run on the original engine's owning thread before disposal. Each call uses
the same globals, module state, scheduler and execution limits as `RunString`.
Calls may have side effects. Prepare again if source, imports or host declarations
change. Keep using `Analyze` alone for editor workloads that need no bytecode.

`engine.TryRunFile` / `TryRunString` return a `RunResult` union — `RunCompleted`,
`CompileFailed`, `RuntimeFailed`, `RunAborted(reason)`, `RunExited(code)` — so a host
handles every outcome without catching exceptions. `os.exit` raises `LuaExitException` to
the host instead of terminating the process (the CLI turns it into the exit code).

`engine.TryCall(function, args...)` calls a function of a loaded program (for example
`engine.State.GetGlobal("acquire")`) under the same limits and returns the same union; it
waits for the tasks the call started. See the [managed host example](../examples/host/) and the
[static C++20 profile](embed.md).

`ScriptEngine.Close()` / `Dispose()` closes the state and runs the finalizers of objects still
alive.

`CameoRuntimeOptions` (passed to the engine) holds: `TypeCheck` (default true), `ModulePaths`
(extra directories for `require`), `Timeout`, `MaxMemoryBytes`, `Libraries`, `AllowNetwork`,
`AllowProcesses`, `AllowDatabase`.

## Strings at the boundary

VM strings hold arbitrary bytes with UTF-8 as the text convention (see [Strings](language.md#strings)).
For binary results, return `payload.tostring()` from Cameo and read
`LuaText.ToBytes(result.AsString)` in C#. Calling `ToText()` on malformed
input replaces invalid sequences. Validate with `utf8.new(raw)` or
`bytes.new(raw).decode()` before handing text to a host that requires valid Unicode.
The wrappers reuse immutable VM strings. They do not borrow external byte buffers.
`Value.FromText(text)` / `value.ToText()` convert between .NET text and VM strings (UTF-8),
and `Value.FromUtf16(state, text)` hands a .NET string over as `utf16` without copying. In
native functions use `c.CheckText(i)` and `c.ReturnText(s)`. `Value.FromString` and the
implicit conversion from `string` expect a string that is already in the VM's internal form
(one byte per `char`); for ASCII the two are the same. Internally a byte string is held in a
.NET string with one byte per char, so it uses two bytes of memory per byte of data.

## Permissions

Three kinds of access are off by default. Without them the functions fail with a typed
error of kind `permission_denied` (they do not raise).

| Access | Host | CLI | Functions |
| --- | --- | --- | --- |
| Network | `CameoRuntimeOptions.AllowNetwork` | `--allow-net` | `aio.httpGet`, `httpRequest`, `getJson`, `postJson`, `download`, `httpStream`, `httpSession` |
| Starting programs | `CameoRuntimeOptions.AllowProcesses` | `--allow-run` | `aio.exec`, `aio.spawn` |
| Databases | `CameoRuntimeOptions.AllowDatabase` | `--allow-db` | `db.open`, `db.sqlite` |

File access is not restricted (as with `io.open`). A program can run code with fewer rights
than it has itself with `sandbox.run`: a sandbox can narrow
rights, never widen them.

`AllowProcesses` is a coarse permission. Managed hosts can additionally configure an immutable [process allowlist](../src/Cameo.Runtime/ProcessPolicy.cs) for exact executable/argument/PTY requests. Neither
`Standard` nor `Extended` confines files: both include `io`. Restricting hostile scripts
requires controlling every exposed file/loader/host API or an operating-system boundary.

### Database files

`AllowDatabase` lets a program open databases. Which SQLite files `db.sqlite` may read is decided by
`CameoRuntimeOptions.DatabaseFiles`, a [file policy](../src/Cameo.Runtime/FilePolicy.cs); without one,
files under the folder of the main script and under the working directory. `FilePolicy` applies as well.
`State.BaseFolder` sets where relative paths start.

```csharp
var options = new CameoRuntimeOptions { AllowDatabase = true, DatabaseFiles = new([new FileRule("data")]) };
```

Files are opened read-only, attached databases and writing statements are refused, and the cancellation
and time limits of the engine stop a long statement. The library is `winsqlite3.dll` of Windows or
`libsqlite3` of the system; nothing is shipped. Without it `db.sqlite` gives a `DbError` of kind `unavailable`.

Queries on other databases do not exist yet. `db.open(name)` still reaches any ADO.NET driver of the host
with your own SQL. A new engine needs `ISqlDialect` and `ISqlSession` (in `Stdlib/Sql`):

| | SQL Server | PostgreSQL | MySQL |
| --- | --- | --- | --- |
| Driver, given by the host | Microsoft.Data.SqlClient | Npgsql | MySqlConnector |
| Equality with NULL | `IS NOT DISTINCT FROM` (2022), else `EXISTS (SELECT a INTERSECT SELECT b)` | `IS NOT DISTINCT FROM` | `<=>` |
| Bytewise text | `COLLATE Latin1_General_100_BIN2_UTF8` | `COLLATE "C"` | `COLLATE utf8mb4_0900_bin` |
| Names, values | `[a]`, `@p1` | `"a"`, `$1` | `` `a` ``, `?` |
| Limit | `OFFSET ... FETCH` (needs an order) | `LIMIT ... OFFSET` | `LIMIT ... OFFSET` |
| CTE computed once | temporary table | `AS MATERIALIZED` | optimizer hint `NO_MERGE` |
| One state for all rows | snapshot isolation (enabled per database) | `REPEATABLE READ READ ONLY` | `START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY` |
| Also | integer division and overflow raise errors | `numeric` sums, no row number for unkeyed tables | `/` gives decimals, `sql_mode` |

Such a source should take a connection *name*. The host keeps the server and the password, so a script never sees them.

## The log of a script

Programs write to a log with [`import { log } from "log"`](language.md#logging). The host decides where it goes:

```csharp
using var engine = new CameoEngine();
engine.State.LogSink = entry => logger.Write(entry.Level, entry.Message, entry.Fields, entry.File, entry.Line);
```

`ScriptLogEntry.Fields` holds `long`, `double`, `bool` and `string` values, sorted by name. Without a sink the
messages are dropped. Parallel workers call the same sink from their own threads, so it must be thread-safe.
`Cameo.dll` does not depend on a logging library. The `cameo` command uses LogForge and passes its sink to
`CameoCommands.Execute`.

## Library levels

A host chooses how much of the library a program gets, with `CameoRuntimeOptions.Libraries`:

| Level | Contents |
| --- | --- |
| `Standard` | Core libraries including `string`, `bytes`, `rune`, `utf8`, `utf16` and `BytesBuffer` |
| `Extended` | plus what only computes: string/table/utf8 helpers, `json`, `csv`, `regex`, `base64`/`hex`/`crypto`, `Query`, `FloatArray`, `time` |
| `All` (default) | plus what reaches outside the VM: futures and workers, `aio`, `fs`, `db`, `cli`, `sandbox` |

The type checker knows every library at every level; using one that is not there fails at
run time. Network, process and database access need their permissions at any level.

## Futures from the host

A host adds asynchronous operations of its own: `state.FutureFromTask(Task<Value>)` wraps a
.NET task, and `future.CompleteFromAnyThread(value)` / `FailFromAnyThread(error)` settle a
future from any thread. `future.Result` is a C# union, `Completed | FutureError` (null while
pending). A `LuaState` is single-threaded: never share one across threads.

## Databases from the host

`db` runs SQL through whatever ADO.NET provider the host plugs in; the VM contains no
driver. The host sets `state.DatabaseFactory = name => connection` to decide what a name
means, so scripts never see connection strings. Granting database access alone does
not supply a provider. Configure the factory in the managed host.

## Stopping a run

`CameoRuntimeOptions.Timeout`, `CameoRuntimeOptions.MaxMemoryBytes` and `engine.Cancel()` stop a running
program from outside; the engine can run code again afterwards. See [runtime limits](language.md#run-and-embed)
for memory sampling and exit behavior. `VmLimits` holds the adjustable
bounds (`MaxStackSlots`, `MaxNativeDepth`, `MaxParallelWorkers`, `MaxArrayLength`,
`MaxStringLength`). Hosts can call `LuaState.GcSafePoint()` to offer more points at which
weak tables are swept and finalizers run.

## The pipeline

Teal source is **compiled directly to bytecode for a virtual machine written in C#**. There
is no Lua source in the pipeline at any point:

```
 .tl source ──► Lexer ──► Parser ──► Type checker ──► Resolver ──► Bytecode compiler ──► VM
                (Syntax/)            (Types/)        (Compiler/)                      (Runtime/)
```

The reference `tl` compiler type-checks Teal and then prints Lua, which a separate Lua
interpreter runs. Here the typed syntax tree goes straight to register-based bytecode, and
Teal-only constructs (`record`, `enum`, `interface`, `is`, `as`, type declarations,
`global`) are lowered in the code generator; the table of what each becomes is in
[language.md](language.md#how-teal-constructs-are-compiled).

## The VM

* **Register-based bytecode** (`Runtime/Function.cs` lists the instruction set), one
  `Instruction` = opcode + three operands; operands marked RK address either a register or
  a constant. `cameo dump` prints it with notes.
* **Values** are a three-word struct (payload, object reference, kind). Integers and floats
  are distinct, with Lua 5.4 semantics: 64-bit wrap-around integers, floor division and
  modulo, exact integer/float comparison, integer `for` loops that cannot overflow.
* **Tables** have an array part and an insertion-ordered hash part; removing entries while
  traversing with `next`/`pairs` is safe.
* **Closures** capture variables through heap boxes created where a captured local is
  declared, so there is no open-upvalue list to maintain; each loop iteration gets a fresh
  variable, as in Lua 5.4.
* **Calls between Teal functions do not use the native stack**: frames live in a per-thread
  array, so deep recursion is limited by memory (a `stack overflow` error at 1,000,000
  stack slots), and proper tail calls run in constant space.
* **Coroutines** each have their own value stack and frame array; `coroutine.yield` suspends
  the interpreter loop and `resume` re-enters it. `pcall` of a Teal function is handled
  inside the loop, so yielding across `pcall` works.
* **Errors** are .NET exceptions carrying a Lua value. Messages follow PUC Lua's wording,
  including the `(local 'x')` / `(field 'y')` / `(global 'f')` hints, and carry a
  traceback.
* **Metatables**: `__index`, `__newindex`, `__call`, arithmetic and bitwise operators,
  `__concat`, `__len`, `__unm`, `__eq`, `__lt`, `__le`, `__tostring`, `__name`, `__pairs`,
  `__close`, `__gc`, `__mode`, `__metatable`.

Managed GUI/TUI hosts: [owner thread and event-loop example](../examples/host/).

## Repeated checked runs

The type checker reuses lexed embedded declarations within a loaded runtime
assembly. Each checker parses fresh trees, selects its own Result declarations
and installs its own host types. New assemblies carry their own resources.
No user script, checked AST, permission grant, loaded module or JIT result
is cached across engines by this optimization.

A running engine can retain loaded modules by name. Create a new engine to
observe file edits, including transitive edits, or to change capability policy.
Keep each active engine on its owner thread. See [profiling](jit.md#profile-a-run)
for the typed run command. A request can opt in with
`new CameoRunCommand(path, []) { Profile = true }`. Read the optional
`Profile` property on the returned result before discarding it.

For units, the Cameo quantity wrapper delegates default display and
`q.format("eng:F2")` to SharpUnits using invariant culture. See
[quantity and scalar formatting](language.md#formatting-engineering-values).

## Host futures and scope ownership

A registered task exposed via `asFuture: true` can use the same
[future methods](language.md#futures-and-typed-recovery) as script work.
The VM owner executes continuations. A timeout can settle a wait without
stopping an underlying .NET task. Connect host cancellation separately when
external work must stop. A joined scope accounts for its own spawned tasks.
See [the batch example](../examples/30-async-reports.cameo).
