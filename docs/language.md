# Cameo 1.0 Language Guide

**Cameo 1.0** (`_VERSION == "Cameo 1.0"`) is a statically typed, deterministic, embeddable
scripting language on the `Cameo.Runtime` VM, bytecode compiler, optional IL JIT target,
and freestanding C++20 `Cameo.Embed` toolchain. Cameo uses `.cameo` files, the `cameo` CLI
(including `cameo fmt` and `cameo lsp`), and the managed `Cameo.CameoEngine` API in assembly
`Cameo.Language`.

See [docs/spec-v1.md](spec-v1.md) for the formal Cameo 1.0 specification (EBNF grammar,
operator precedence, static type rules, hermeticity contract, and `Cameo.Embed` matrix).

## Strings

An ordinary `string` carries bytes. Source text uses UTF-8, while file contents and
`string.char` can contain any byte, including zero. Existing `len()` and string
offsets count bytes. Use the following managed types to express stronger contracts.

| Type | Construct | Read |
| --- | --- | --- |
| `bytes` | `bytes.new(raw)` | `byteLength()`, `tostring()` for the original bytes, `decode()` for strict UTF-8 |
| `utf8` | `utf8.new(raw)` | `byteLength()`, `runeLength()`, `utf16Length()`, `tostring()` |
| `rune` | `rune.new(127757)` | `codepoint()` returns the scalar, `tostring()` its UTF-8 encoding |
| `utf16` | `utf16.new(raw)` | `len()` counts UTF-16 code units, `tostring()` encodes to UTF-8 |

The three length methods also work on ordinary strings. `byteLength()` accepts
any contents. The other two scan the input and raise an error at the first
malformed sequence, with a one-based byte position. Validate once with
`utf8.new` when reading several lengths. The immutable value caches the counts.
The existing `utf8.len`, `utf8.codes` and other library functions still take
ordinary strings. Use `value.tostring()` to pass a validated value to them.

A rune is one Unicode scalar, U+0000 through U+10FFFF excluding U+D800–U+DFFF.
A displayed character can contain multiple scalars. For example, `"e" .. utf8.char(769)`
has two scalars even when displayed as one accented letter. Counting never normalizes text.
See [the Unicode recipe](cookbook.md#24-count-text-and-preserve-binary-data).

## Separators in numbers

Underscores may stand between the digits of a number, so that a long one can be read:

```cameo
let budget = 1_000_000
let mask = 0xFFFF_0000
let tick = 0.000_001
```

The value is the same without them, and the formatter leaves them where they are. Each underscore needs a
digit on both sides: `1_`, `1__000` and `1_.5` are errors. Text that is read as a number, as by `tonumber`
or from a data file, has no underscores.

## Formatting engineering values

For a **SharpUnits quantity**, keep its unit attached. `tostring(q)` and
`$"{q}"` use the default quantity display. Use `q.format("eng:F2")` for
automatic scaling with two decimal places, or `q.in_unit("ms").format("F3")`
to choose the display unit. The binding delegates to SharpUnits
`Quantity.ToString(format, InvariantCulture)`. For instance,
`(2kOhm * 5nF).in_unit("s").format("eng:F2")` yields `10.00 µs`.
Formatting does not change the stored quantity.

For **plain numbers**, use a suffix inside an interpolation hole or pass the same specifier without
the colon to `string.formatNumber(".3f", voltage)`. Both paths use invariant
decimal punctuation. Width and precision each accept up to two digits. Width
is a minimum padded with spaces on the left, or with zeros if it starts with `0`.
The sign counts toward width. `d`, `x`, `X` and `b` take whole numbers only.

| Expression | Output | Convention |
|---|---|---|
| `$"{3.125:.3f} V"` | `3.125 V` | decimal places |
| `$"{1.25e6:.4e} Hz"` | `1.2500e+06 Hz` | digits after the decimal |
| `$"{0.125:.2%}"` | `12.50%` | input is a fraction |
| `$"{1234567:,}"` | `1,234,567` | integer grouping |
| `$"{1234567.891:,.2f}"` | `1,234,567.89` | grouping and decimals; also `,.1%` |
| `$"{7:02d}"` | `07` | whole number, filled with zeros |
| `$"{255:04X}"` | `00FF` | hexadecimal; `x` for small letters |
| `$"{5:08b}"` | `00000101` | binary |
| `$"{12500:.1eng}"` | `12.5e+03` | exponent divisible by three |
| `$"{0.000002:.2si}A"` | `2.00 µA` | base-unit input, prefix supplied by formatter |

Fixed and scientific formats default to six places. Percent, engineering
and SI default to two. SI prefixes cover 10⁻³⁰ through 10³⁰. Outside that
range the formatter uses engineering notation. A base-unit value like
`1.0` has no prefix or trailing space. Add the unit separator yourself
when no prefix is present. An SI suffix has no dimensional information. Preserve typed values for comparisons and serialization.
The comma form uses integer conversion. A `Decimal` stays exact in the `f`, `%` and comma forms and
rounds a half away from zero: `dec("1.005")` with `.2f` is `1.01`. Everything else uses binary floating point.
`sum` and `sumBy` of a list keep a `Decimal`, or any other type with a `+`, as it is.

### Multiline strings

```cameo
let title = "Regression"
let html = $"""
    <section>
        <h2>{title}</h2>
        <p>{{literal braces}}</p>
    </section>
    """.dedent()
print(html)
```

An immediate opening newline is skipped. Newlines normalize to LF. Raw
triple strings keep backslashes, indentation and the spaces before a closing
delimiter. Within interpolated strings, double either brace for literal text.
Use an ordinary quoted string for backslash escapes or interpolate a variable
holding three quotes to include the delimiter itself. The optional `dedent()`
runs after substitution, removes the longest exact common space/tab prefix
of nonblank lines, empties whitespace-only lines and preserves the final
newline. Interpolated newlines participate in that calculation. Interpolation
does no HTML escaping or SQL parameter binding. Use a renderer or parameters
when values come from outside the program.

### Text full of braces

With `$$` a hole takes two braces, and single braces are ordinary text. That suits
generated CSS, JSON, C, LaTeX and Typst:

```cameo
let gap = 4
print($$"p { margin: {{gap}}px; }")     // p { margin: 4px; }
```

Three dollars ask for three braces, and so on. `$$'...'`, `$$"""..."""`, format suffixes
(`{{x:.2f}}`) and tags (`css$$"..."`) work the same way. Such a string has no doubled-brace
escape: to print two braces, use one more dollar. An error inside a hole is reported at its
place inside the string.

### Tagged templates

A name or dotted path written directly before an interpolated string calls that
function with the static text and the hole values kept apart:

```cameo
fn sql(parts: List<string>, values: List<any>) -> string {
    return $"{parts.join("?")} -- {values.len()} bound"
}
let id = 7
print(sql$"select * from runs where id = {id}")   // select * from runs where id = ? -- 1 bound
```

`tag$"a{x}b{y}"` means `tag(["a", "b", ""], [x, y])`. It works with `$"..."`,
`$'...'` and `$"""..."""`.

- `parts` always has one more element than `values`. Adjacent holes, or a hole at either
  end, produce empty strings. Escapes and doubled braces are already decoded. Triple-quoted
  text keeps its indentation, so a tag that wants it removed does that itself.
- Values are passed as they are, with no `tostring`, so records, functions and host objects
  arrive intact. A hole with a format suffix such as `{x:.2f}` passes the formatted string.
  A hole that calls a function passes exactly one value (`nil` if it returns nothing).
- The tag is evaluated first, then the holes once each from left to right, then the call.
- It is checked as an ordinary call and has the tag's result type. Declare the tag as
  `(parts: List<string>, values: List<any>) -> T`; a narrower element type such as
  `List<string | number>` restricts what holes accept. A record's method works as
  `doc.markup$"..."`.
- No space is allowed before the `$`, and other expressions such as `f()$"..."` or
  `a?.b$"..."` cannot be tags; bind them to a name first. Words that already begin a
  statement or expression, such as `match`, keep that meaning.
- In a pipeline, `x |> tag$"..."` calls the tag's result with `x`.

Holes may contain tagged templates, including triple-quoted ones.
[Example 32](../examples/32-tagged-templates.cameo) escapes HTML and binds parameters this way.
For tags written in C#, see [embedding](embedding.md#template-tags-from-the-host).
Tagged templates are not available in `Cameo.Embed`.

## Core Surface

The [example gallery](proposed-gallery.md) distinguishes the brace-style slice from
remaining proposals. See the [authoring guide](authoring.md) for declaration scope,
newline rules, error handling and method extraction.

```text
fn square(value: integer) -> integer {
    return value * value
}

let job = Future.parallel(() => square(21))
print(job.get())
```

Named `fn` functions are local and recursive, using the existing function checker.
Initialized `var` bindings permit reassignment; `let` prevents it. Both `let` and `var`
support table destructuring (`let { a, b = alias } = t`) and array destructuring
(`var [x, _, z] = xs`). Control flow (`if`/`else if`/`else`, `while`, `for`, `do`) and
declarations (`fn`, `record`, `interface`, `enum`) use pure brace syntax (`{ ... }`), while
Teal (`.tl`) retains full Lua/Teal syntax. Return annotations use adjacent `->`, and function
types accept both `fn(T) -> R` and `function(T): R`.

Top-level `fn` functions of a file can call each other in any order, so mutual recursion
needs no preparation:

```text
fn isEven(n: integer) -> boolean { return if n == 0 { true } else { isOdd(n - 1) } }
fn isOdd(n: integer) -> boolean { return if n == 0 { false } else { isEven(n - 1) } }
```

Only function bodies look ahead. The statements of the file run from top to bottom, and there
a function is known from its definition on. Calling a function that uses a later one before
that later one is defined fails at run time (`attempt to call a nil value (upvalue 'isOdd')`).

A `return` of a call gives as many values as the function declares: in a function that returns
one `string`, `return string.gsub(s, "a", "b")` drops the count. Values that are written out
(`return a, b`) must still match the declaration.

Cameo uses C/Rust/SystemVerilog-coherent comments and operators:
- Comments: `//` line comments and nestable `/* ... */` block comments (`//#pragma` for pragmas).
- Logical & comparison: `!`, `&&`, `||`, `!=`, `==`, `<`, `<=`, `>`, `>=`, `=~`, `!~`.
- Bitwise & math: unary `~` (bitwise NOT), `^` / `^=` (bitwise XOR), `&` / `&=`, `|` / `|=`,
  `<<` / `>>`, `**` / `**=` (exponentiation, right-associative, tighter than unary `-`),
  `~/` / `~/=` (floor/integer division, backing `__idiv`), and `/` (floating-point division).
  Bitwise operators bind tighter than comparisons (`flags & MASK == 0`).
- Multi-line raw strings use `"""..."""` and interpolated `$"""..."""`, freeing `[[1, 2], [3, 4]]`
  for nested list literals without extra spaces.
- Type aliases can be declared directly with `type Name = ...` and `export type Name = ...`.

Cameo adds:
- **Interfaces and inline record methods**: braced `interface Name [extends|is Base] { ... }`
  with `fn method(...) -> T` signatures and required data fields; braced `record Name
  [implements I1, I2] { ... }` with inline `fn` instance methods (implicit `self`) and
  `static fn` functions. Explicit `implements` verifies at compile time that every required
  field and method matches; records without `implements` and plain table literals also
  satisfy interfaces structurally (with contextual parameter inference on arrows). Records
  with inline methods construct via typed table literals (`let b: Bot = { ... }`) or
  `Bot { ... }`, support runtime `x is Bot` / `instanceof(x, Bot)`, and dispatch methods
  via unified `.` calls (`g.greet("world")`) with zero `PrepareDotCall` overhead when
  checked (keeping `:` working for compatibility). See `examples/15-interfaces.cameo`.
- Perl-style regex literals `/pattern/flags` with match operators `=~` and `!~`.
- Null-coalescing `a ?? b` (right-associative, falls back only on `nil`, preserving `false`)
  and optional chaining `x?.field`, `x?.[k]`, `x?.method(args)`, and `x?.(args)`.
- Block-body arrow functions `(x) => { ... }` and `(x) -> T => { ... }` (while keeping
  single-expression table-literal arrows `(x) => { a = x }`).
- Expression-position `try`/`catch` (`return try expr`, `f(try expr)`) and multi-statement
  `catch` blocks alongside `catch kind`, `catch kind(e)`, `catch (e)`, and `catch _`.

#### Operators and computed properties of records

A braced `record` can say what an operator does and can compute a property from its fields:

```text
record Vec {
    x: number
    y: number
    operator +(other: Vec) -> Vec { return Vec { x = self.x + other.x, y = self.y + other.y } }
    operator -() -> Vec { return Vec { x = -self.x, y = -self.y } }
    get length -> number { return math.sqrt(self.x ** 2 + self.y ** 2) }
}
let v = Vec { x = 3.0, y = 4.0 } + Vec { x = 0.0, y = 1.0 }
print(v.x, v.length)
```

- Binary: `+ - * / ~/ % ** .. < <= & | ^ << >>`; unary: `- ~ #`. The operand and the result need
  types, and the left operand is always the record. `>` and `>=` follow from `<` and `<=`. `==` cannot
  be defined: immutable records compare by their fields, `mut` ones by identity.
- A computed property is read like a field and computed at each read. It cannot be assigned, and it
  has no place in a literal or in `with`.
- Both work with type parameters (`operator +(other: Box<T>) -> Box<T>`) and in every profile except
  `Cameo.Embed`, which rejects them. They need a record of their own, not one nested in another.

#### Parameter groups

`..name: Style` as the last parameter lets a call name the fields of the record `Style` as if they
were parameters. Functions can share a set of options that way without repeating it:

```text
record Style { stroke?: string, width?: number }
fn circle(at: Point, r: number = 1.0, ..look: Style) { draw(at, r, look.stroke ?? "black") }
fn square(at: Point, ..look: Style) { circle(at, 2.0, look) }

circle(p, stroke = "red", width = 2.0)
circle(p, look = base, width = 3.0) // the fields of base, with another width
```

The group arrives as one record and is always there. Unknown names, duplicates, types and required
fields are checked as in a record literal. (`...name: T` is something else: any number of `T` values.)

#### Naming the caller in warnings and errors

`caller()` gives `"file:line"` of the call to the function that asks, `caller(2)` of the call to that
function's caller, and so on (`"?"` where no script function called). `error(message, 2)` does the same
for an error; a library reports a warning, or several problems at once, like this:

```text
fn check(names: List<string>) {
    let at = caller()
    let problems: List<string> = [$"{at}: empty name at item {i}" for i, n in ipairs(names) if n == ""]
    if #problems > 1 { error(problems.join("\n"), 0) }
    if #problems == 1 { warn(problems[0]) }
}
```

Use the [authoring guide](authoring.md) for canonical complete-script style, callback
repairs and error handling. Prefer named business functions and one pipeline stage per
line. Shared `unwrap(value, issue)` raises the original companion error when non-nil,
preserving false/nil successes; `Future.get()` supplies the future equivalent.
Use these where failure should abort, and explicit railway handling where recovery occurs.
Initialized `let` bindings and direct future calls such as `job.get()` form part of
Cameo's source surface. `let` prevents reassignment, including in no-check compilation;
objects it refers to can still change. Use `var` for initialized mutable bindings.

```cameo
let job = Future.parallel(() => 21 * 2)
let answer = job.get()
print(answer) // 42
```

Direct dot calls automatically supply their receiver across built-in instance types:
`Future<T>`, `Result<T, E>`, `Query<T>`, `string`, `FILE`, `FloatArray`, `bytes`, `rune`, `utf8`, `utf16`, `Regex`,
`Stream`, `Sink`, `Process`, `Watcher`, `HttpSession`, and `Connection`.
Static/module calls remain ordinary (`Future.parallel(...)`, `Query.from(...)`,
`Result.fromPair(...)`, `string.upper(...)`, `json.decode(...)`), and in type-checked Cameo
both module calls and known built-in instance calls compile directly with no `PrepareDotCall`
instruction. Existing colon calls remain valid. Extracted/parenthesized/bracket methods remain
unbound (`let getter = job.get` is called as `getter(job)`).

Cameo supports the left-associative pipeline operator `|>`:

```cameo
let doubled = Query.from({1, 2, 3})
    .where((n) => n > 1)
    .select((n) => n * 2)
    .toList()
print(table.concat(doubled, ", ")) // 4, 6

let banner = "  cameo  " |> string.trim |> string.upper
```

An expression function has parenthesized parameters, optional `-> ReturnType`, an adjacent
`=>`, and either one expression or a statement block `{ ... }`. Parameters use explicit
concrete annotations or an expected function type, as Query supplies above.
`(n: integer) => n * 2` works without context. `() => 42`, captures, nested arrows and
immediate calls also work. The return type is inferred when omitted, including literal
precision needed by enum callbacks. Named `fn` declarations use explicit return rules.

The first version deliberately rejects:

| Code | Boundary |
| --- | --- |
| CAMEO001 | A parameter has no concrete annotation/context, or is `any`. |
| CAMEO002 | The body result is unknown/`any`, zero, multiple, or variadic results. |
| CAMEO003 | A file combines arrows with macros, macro expressions or record `where` reparsing. |
| CAMEO004 | The body has an outer result cast. Use a full function. |
| CAMEO005 | Duplicate parameters or varargs. |

Parentheses do not hide a multi-result body from this check. The check concerns the
body's root return shape; it does not prohibit every multi-result call nested inside
another expression. This is not correlated success/error-pack analysis or a soundness
proof.

Cameo modules resolve `<name>.cameo` or `<name>/init.cameo`. There is no implicit
`.tl` fallback. Existing `.d.tl` declaration plus `.lua` implementation modules retain
the Teal/Lua parser. `load` and parallel worker engines retain their owning language;
dynamic `load` retains the existing unchecked-load behavior. Paths, byte strings,
permissions and VM thread affinity follow the shared engine's contracts.

## Queries

A `Query` is a plan. Each step (`where`, `select`, ...) returns a new query and reads nothing.
Rows are read when a result is asked for, and only as many as the result needs:

```cameo
let big = Query.from([5, 12, 7, 30]).where((n) => n > 6).orderBy((n) => n)
print(big.first())  // 7
for n in big { print(n) }
```

| Steps | Results |
| --- | --- |
| `where`, `select`, `flatMap`, `distinct`, `groupBy`, `join(other, key, otherKey, result)` | `toList`, `tryList`, `toTable`, `toDict`, `toMap`, `for x in query` |
| `orderBy`, `orderByDescending`, then `thenBy`, `thenByDescending` | `first`, `last`, `any`, `all`, `count`, `contains` |
| `take`, `skip`, `reverse`, `concat`, `inMemory` | `sum`, `min`, `max`, `aggregate`, `forEach` |

Sorting is stable. `Query.from(list)` copies the list, so later changes to it do not count.
What follows from laziness:

- A callback runs when its row is read, not when the step is written, and once per result:
  two results of one query run it twice. Use `toList()` to keep rows.
- `first`, `any`, `take` and `break` stop reading, so callbacks after that point never run.
- An error in a callback is raised by the result.
- A variable that a callback captures is read when the callback runs.

### Files

`Query.csv(path)`, `Query.json(path)` (a list at the top) and `Query.jsonl(path)` (one value per
line) read a file while the query runs, with the rules of `csv.decode` and `json.decode`. A file of
any size needs the memory of a few rows, except for steps that must see all of them (sorting,
grouping, `reverse`). Errors name the file and line.

### Databases

`db.sqlite(path)` opens a SQLite database for reading. It needs [permission](embedding.md#permissions).

```cameo
record Order { id: integer, customer: string, cents: integer }

let shop = db.sqlite("shop.db")
let limit = 1000
let best = shop.table<Order>("orders")
    .where((o) => o.cents > limit)
    .groupBy((o) => o.customer)
    .select((g) => ({ name = g.key, total = Query.from(g.items).sum((o) => o.cents) }))
    .orderByDescending((r) => r.total)
    .take(10)
print(best.explain())
for row in best { print(row.name, row.total) }
```

The query becomes one SQL statement. `explain()` shows it:

```text
SQL: SELECT t0."customer", sum(t0."cents") FROM "orders" AS t0 WHERE (t0."cents" > ?1) GROUP BY ...
values: ?1 = 1000
in memory: nothing
```

- **The result is always the one the same steps give in memory.** A step is translated only where
  that is certain. The first one that is not, and all after it, run in memory. `explain()` names it
  and says why.
- **Values never become part of the SQL text.** They are bound. Table and column names are looked up
  in the database first and quoted.
- `shop.query("select ... where x = ?", [value])` takes your own `SELECT`, with one `?` per value.
  More steps can follow. Anything but a single `SELECT` is refused.
- NULL is `nil`. A misspelt column is an error with a suggestion.
- `query.tryList()` returns `nil` and a `DbError` instead of raising. `shop.check()` tells whether
  the file can be read, `shop.tables()` lists its tables.
- The file is opened for a query and closed after it, also after `break` or an error, if the variable
  has the type `Query` (with `any`, when the garbage collector finds it). `shop.open()` keeps it open
  for many small queries until `shop.close()`. All rows of one query come from one state of the database.

What usually stays in memory: function calls, blocks `{ ... }`, `//` and `%`, sums of real numbers
(another order gives other last digits), `<` on a column that holds NULL or mixes numbers and text (an
error in memory), views, `flatMap`, `concat`, and groups whose rows themselves are used. Test
`x != nil && x > 3` for columns with NULL. For a table that is not `STRICT`, SQLite may hold any kind of
value in any column; the columns that a step uses are then checked first, with an index or one scan
(`explain()` says so). `STRICT` tables with `NOT NULL` columns avoid that.

## Futures and typed recovery

A `Future<T>` represents work that may already have completed. Start independent
operations before waiting. Continuations run on the owning VM. Use
`Future.parallel` for worker execution with copied values. Futures are available
in the ordinary CLI and sandbox, outside the hermetic and static profiles.

| Operation | Contract | Compatible spelling |
|---|---|---|
| `Future.ready(x)` | already completed successfully | `completedFuture` |
| `job.map(f)` | apply T → U on success | `thenApply` |
| `job.andThen(f)` | apply T → Future<U> and follow its outcome | `thenCompose` |
| `job.recover(f)` | replace any failure with a T | `exceptionally` |
| `Future.any(jobs)` | mirror first settlement, including failure | `anyOf` |
| `Future.all(jobs)` | ordered Future<List<T>> or first failure | `allOf` retains its legacy table |

Use a nonempty collection for `any`. An empty input leaves it pending.
`all` returns an empty list for empty input and preserves duplicates. Neither
combinator cancels other inputs. Use `Future.race` to wait for a winner's
zero-based index, value and error.

Choose a single boundary for recovery. `job.result()` waits and returns
`Result<T, FutureError>` for `try` or `match`. `job.await()` returns two values
and `job.get()` raises on failure. Success can contain false or nil.
Use `job.result(timeout: 2, cancelOnTimeout: true)` only when you own the
source. The deadline is in seconds. Invalid arguments are programming errors.
See [deadline recovery](../examples/12-recover-deadline.cameo) and
[the file pipeline](../examples/08-file-futures.cameo).

### Choose a task scope

| Method | When to use it | Returned error |
|---|---|---|
| `TaskScope.joinAll` | Every child outcome matters and siblings can finish independently | `List<FutureError>` |
| `TaskScope.errGroup` | An early failure makes sibling work unnecessary | One body or child error with cooperative cancellation |
| `TaskScope.run` | The body handles individual outcomes explicitly | Body error only |

Each takes a callback and optionally a leading parent Context. A successful
scope returns the callback's value inside Ok. Use joinAll for a batch where
dropping a failed future would lose a diagnostic. It skips the body for an
already cancelled parent and captures body failure or context cancellation
before normal teardown. That reason comes first, followed by one error per
failed child in spawn order, even if its handle was read or discarded.
A body that rethrows a child failure can report both occurrences.

The join tracks tasks started through `scope.spawn`, including children
spawned by a sibling. It cannot discover detached work created separately.
Settling a public handle cannot hide a later task failure. If both fail,
the task's error takes precedence. Cancellation before dispatch skips that
child. After dispatch the task must cooperate with the context. If the
scheduler cannot make progress, the join reports deadlock, wakes context
waiters and marks remaining unreachable children cancelled. This gives no
guarantee that external operations have stopped. See [recipe 11](cookbook.md#11-build-a-batch-of-reports).

## Run and embed

From the repository root with its pinned .NET SDK:

```sh
dotnet build Cameo.slnx -c Release
dotnet src/Cameo.Cli/bin/Release/net11.0/cameo.dll check --json examples/02-csv-report.cameo
dotnet src/Cameo.Cli/bin/Release/net11.0/cameo.dll run examples/02-csv-report.cameo examples/fixtures
dotnet src/Cameo.Cli/bin/Release/net11.0/cameo.dll dump examples/01-file-organizer.cameo
dotnet src/Cameo.Cli/bin/Release/net11.0/cameo.dll repl --sandboxed
dotnet src/Cameo.Cli/bin/Release/net11.0/cameo.dll commands
dotnet examples/host/bin/Release/net11.0/CameoHost.dll examples/05-embedded-events.cameo
```

The executable also accepts `cameo file.cameo [args...]`, Perl-style `-e`/`-n`/`-p`/`-a`/
`-F`/`-i[.bak]`/`--begin`/`--end` one-liners, `cameo dump [--no-check] <file.cameo>`, and
`cameo repl [--sandboxed]`. `run` and `eval` accept `--allow-net`, `--allow-run`,
`--allow-db`, `--sandboxed`, `--timeout <seconds>`, `--max-memory <MiB>`,
`--max-steps <N>` (deterministic VM step budget), `--jit` (automatic IL tiering), and the
[`--log` options](#logging).
For files, `run --profile` also emits [owner-thread statistics](jit.md#profile-a-run) to stderr.
Non-sandboxed `CameoEngine` enables the shared `jit` library (`jit.compile`, `jit.auto`,
`jit.status`). The inherited memory watchdog samples `GC.GetTotalMemory(false)` process-wide
every 10ms and aborts the script when observed above the threshold. This includes other
managed host allocations, excludes native memory, permits sampling overshoot, and is not an
isolated per-script allocation budget. Short scripts can finish before a sample. No
threshold is imposed by default. This opt-in product capability is unrelated to
development-job memory policy. Network, process and database permissions default off.
`--sandboxed` runs under `CameoLibraries.Sandboxed` without `io`/`fs`/`aio`/`db`/`cli`/
`debug`; `--hermetic` runs under `CameoLibraries.Hermetic` (and `CameoEngine.CreateHermetic`),
additionally removing wall-clock (`os`/`time`), randomness (`math.random`/`math.randomseed`,
`crypto.randomBytes`/`crypto.randomInt`/`crypto.uuid`), `dofile`, `Future`, and `jit`,
while auto-freezing `require` module exports so runs are strictly deterministic. Hosts
needing OS confinement should still pair VM policies with OS isolation.

### Collections, comprehensions, freezing, and deterministic parallelism

Choose ownership before choosing a construction strategy.

| Operation | Outer collection | Nested data |
|---|---|---|
| `xs.clone()` | fresh mutable list | shared |
| `[head, ...xs, ...ys]` | fresh mutable list | shared |
| `freeze(xs)` | same object, frozen | freezes reachable supported children in place |
| `snapshot(xs)` | independent frozen graph | preserves sharing and cycles within the copy |

Use `List.new(n)` for capacity and `push` for incremental construction.
Spread copies each list before evaluating the next expression. Each input is
evaluated once. Use parentheses around computed sources when needed.
Values already frozen can safely supply a range. Ordinary list addition
continues to leave both inputs unchanged. A later mutation through another
alias is visible in shared nested data.

Snapshots support scalar values, ordinary data tables, records, lists, sets,
dictionaries, union cases and Results with supported payloads. Record methods
use shared type metadata. Executable fields, custom table metatables and
unsupported userdata raise an error. Keep resources outside the data graph.

Cameo provides C#-backed `List<T>` (`[1, 2, 3]`, `[]`, `List.new()`, `List.of(...)`,
`List.from(...)`) and insertion-ordered `Dict<K, V>` (`Dict.new()`, `Dict.from(...)`).
Both preserve nil elements / insertion order, encode unambiguously as JSON `[]` and `{}`,
dispatch instance methods via unified `.` calls with zero `PrepareDotCall` in checked mode,
and transfer cleanly across workers. List comprehensions `[expr for x in xs [if cond]]`
and `[expr for k, v in dict [if cond]]` construct typed `List<T>` values; direct
`for x in collection` and `for k, v in dict` iterate `List`, `Dict`, arrays, maps,
`FloatArray`, and `Query` without `ipairs`/`pairs` (which continue to work unchanged).
Because multi-line strings use `"""..."""`, nested list literals such as `[[1, 2], [3, 4]]`
parse directly with no spaces required.

A clause also takes a numeric range, as `for` does: `[i * i for i in 0..n]` (without `n`),
`[i for i in 1..=n]` (with `n`). In a range `??` belongs to the end next to it: `0..n ?? 24`
means `0..(n ?? 24)`.

Lists are zero-based and may hold nil. `ipairs(list)` therefore gives every item from index 0 on, the
same as `list.enumerate()`; on a Lua table `ipairs` still runs from 1 to the first nil.

`freeze(v)` deeply and cycle-safely freezes `Table`, `List`, and `Dict` graphs, rejecting
subsequent mutations (`set`, `push`, `sort`, `setmetatable`, etc.), and `isFrozen(v)`
queries immutability. `parallel.map(items, fn)` and `list.parallelMap(fn)` partition work
into deterministic chunks across at most `VmLimits.MaxParallelWorkers` isolated worker VMs
inheriting all parent safety policies and step budgets, returning a `List` in input order.

### Pattern matching, required/optional record fields, and `import`/`export` modules

Cameo supports `match expr { ... }` in both expression and statement position, with
literal arms, OR-patterns (`"a" | "b"`), type-test narrowing (`is Type`, `is Type(name)`),
wildcard (`_`), expression or multi-statement block arms, and compile-time exhaustiveness
checking for `enum` scrutinees.

Braced Cameo `record` declarations enforce that non-nullable data fields are provided in
record literals; mark optional fields with `field?: T` (which becomes `T | nil` and may
be omitted).

Modules can declare top-level `export fn`, `export let`, `export var`, `export record`,
`export interface`, `export enum`, and `export type`, and consumers can import them with
`import { a, b as c } from "mod"` or `import mod from "mod"`. Pure type exports
(`interface`, `enum`) bind types without runtime lookups, while `record` exports bind
both the runtime constructor/methods and the static type. In `--hermetic` mode, imported
module exports are automatically deeply frozen.

### Logging

The module `log` says what a program does, for the log of whoever runs it:

```cameo
import { log } from "log"

log.info("rows read", { count = rows.len() })
log.warn("no price", { item = "ink" })
```

There are five levels: `log.trace`, `log.debug`, `log.info`, `log.warn` and `log.error`. The first argument is the
message. The second one, which may be left out, is a record with the values. Numbers, texts and booleans arrive as
they are, `nil` is left out, and everything else is written as `tostring` writes it. The file and the line are added.
Keep the message the same each time and put what changes into the fields. Then a log can be searched for both.

`run` and `eval` send the messages through [LogForge](https://github.com/jeffadickson/LogForge):

| Option | What it does |
| --- | --- |
| `--log` | prints them to standard error, so that the output of the program stays clean |
| `--log-file <file>` | adds one JSON object a line to a file |
| `--log-to <address>` | sends them to a running LogForge, such as `http://localhost:5177` |
| `--log-level <level>` | leaves out what is less serious; `info` if not given |

Without one of these the messages go nowhere, and the program runs just the same. A program cannot read the log or
choose where it goes. That is why `log` is there in `--sandboxed` and `--hermetic` programs, too.

The import is needed: without it, `log(x)` is the logarithm. A file of your own called `log.cameo` comes first.
Programs that embed Cameo set [`LuaState.LogSink`](embedding.md#the-log-of-a-script). See [example 33](../examples/33-logging.cameo).

### Units (`SharpUnits`) and safe numerics (`SharpSafeNumerics`)

Cameo (including `--hermetic` and `--sandboxed`) and `tlvm` integrate
`Cameo.Units` (`units` / `SharpUnits` / `require("sharpunits")`, wrapping
`SharpUnits.Interop.Lua.LuaUnitsBridge`) and `Cameo.SafeNumerics` (`safenum`, wrapping
`SharpSafeNumerics.Core` and `SharpSafeNumerics.Decimal`):

- **`units` (`SharpUnits`)**: `units.unit`, `units.qty`, `units.parse`, `units.point`,
  and SIMD-backed `units.series` (`min`, `max`, `mean`, `rms`, `peak_to_peak`, `in_unit`,
  `auto_scale`). Enforces **both** ISO 80000 compile-time affine safety (`QuantityPoint + Quantity -> QuantityPoint`,
  `QuantityPoint - QuantityPoint -> Quantity`, `QuantityPoint + QuantityPoint` rejected at
  compile time) **and** compile-time SI dimensional checking on `Quantity` / `SymbolicUnit` /
  `QuantitySeries` (`units.qty(2.2, "kOhm")` infers `SharpUnits.Quantity<Resistance>`,
  dimensional algebra propagates through `*`/`/`, mismatched `+`/`-`/`<`/`==`/`in_unit`
  and invalid unit typos fail at compile time, explicit annotations accept
  `SharpUnits.Quantity<"Ohm">` or named aliases such as `SharpUnits.Resistance`,
  `SharpUnits.Voltage`, `SharpUnits.Capacitance`, `SharpUnits.Inductance`, and host methods
  annotated with `[Unit("Ohm")]` accept both plain numbers and dimension-checked `Quantity`
  values with automatic conversion).
- **`safenum` (`SharpSafeNumerics`)**: overflow-checked 64-bit integer operations
  (`intAdd`, `intSub`, `intMul`, `intDiv`, `intNeg`, `intInRange`) with explicit policies
  (`"reject"`, `"saturate"`, `"wrap"`, `"throw"`), SIMD 32-bit `intAddBatch`, exact Q32.32
  `Fixed64` (`fixedFromInt`, `fixedFromRatio`, `fixedFromRaw`), and exact IEEE 754 base-10
  `Decimal64`/`Decimal128` (`dec64`, `dec128`, `tryAdd`/`tryDiv` with `"exact"` or `"to_even"`).

All unit and safe-numeric values are immutable (`isFrozen(v) == true`), dispatch methods
via unified `.` calls with zero `PrepareDotCall` in checked mode, and transfer cleanly
across `parallel.map` workers.

For scientific scripting, `FloatArray` supports `freeze`, `List<number>` conversion
(`FloatArray.from(list)` / `toList()`), cross-worker `parallel.map` transfer, `std`,
`median`, `quantile`, `cumsum`, `diff`, and 1D `FloatArray.interp(x, xp, fp)`. `math`
provides `isnan`, `isinf`, `isfinite`, `isclose`, `clamp`, `lerp`, `gcd`, `lcm`, and the
explicitly seeded, zero-global-state `math.rng(seed)` (`float`, `int`, `normal`, `floats`,
`normals`, `clone`) available even under `--hermetic`. Non-sandboxed/non-hermetic
`CameoEngine` and `cameo` CLI also enable `hdf5` (`Cameo.Hdf5`) and `fst` (`Cameo.Fst`,
with unified `.` calls on `FstWriter`).

### Structured file I/O, everyday helpers & hardware/formal extensions

- **File load/save & Verilog memory images (`docs/requirements/file-io.md`)**:
  - Raw binary & lines: `fs.read`, `fs.write`, `fs.append`, `fs.readLines`, `fs.writeLines`.
  - Format helpers (omitted in `--hermetic`/`--sandboxed`, honoring `FilePolicy`): `json.load`/`json.save`, `csv.load`/`csv.save` (accepting `List`/`Dict` rows), `hex.load`/`hex.save`, and Verilog `$readmemh`/`$readmemb` `hex.readmem`/`hex.writemem` (with pure hermetic string codecs `hex.parseMem`/`hex.formatMem`).
- **Collection, string & crypto helpers**: `Dict.pop`, `Dict.setDefault`, `Dict.update`, tuple-typed `Dict.items() -> List<{K, V}>`, `string.padStart`, `string.padEnd`, literal 0-based `string.indexOf`/`lastIndexOf`, `string.trim`/`ltrim`/`rtrim` (with optional `chars`), `removeprefix`/`removesuffix`, `count`, `rsplit`, `partition`/`rpartition`, `capitalize`/`title`, `isalpha`/`isdigit`/`isalnum`/`isspace`/`islower`/`isupper`, and hermetic `crypto.sha256`/`sha512`/`hmac`.
- **Hardware & formal core (`CAMEO-HL-001..005`)**: signed arithmetic right shift `>>>`/`>>>=`, compile-time-checked `Bv<N>`/`SInt<N>`, hermetic `bit.*` (`bv`, `sint`, `bits`, `concat`, `rep`, `zext`, `sext`, `popcnt`, `ashr`, `clz`, `ctz`, `rotl`, `rotr`, `bswap`, `reverse`), declaration `@attributes`, canonical JSON AST export `cameo ast [--no-check] <file.cameo>` (`cameo.ast.v1`, schema at `docs/schemas/cameo.ast.v1.schema.json`), `Cameo.Formal` prelude (`formal.d.tl`: `prev`, `past`, `initstate`, `rose`, `fell`, `stable`, `changed`, `forall`, `exists`, `assume`, `cover`, `assert_prop`, `implies`, `iff`), and synchronized Rust crate `rust/cameo-parser`.

### Canonical formatter (`cameo fmt`) and VS Code syntax highlighting

`cameo fmt [--check] [--migrate] <file.cameo>...` formats Cameo source files into canonical
4-space indentation, LF line endings, trimmed trailing whitespace, and collapsed blank lines
while preserving comments, regex literals, interpolated strings, and multi-line strings
verbatim and validating syntax before writing. `--migrate` rewrites legacy Lua-surface syntax
(`--` / `--[[...]]`, `not` / `and` / `or` / `~=`, `//` / `//=`, `^` / `^=`, binary `~`,
`[[...]]` / `$[[...]]`, `elseif`) to clean Cameo syntax before formatting. `--check` leaves
files untouched and exits `1` if any file needs formatting. The VS Code extension
(`editors/vscode/`) ships a dedicated Cameo TextMate grammar (`syntaxes/cameo.tmLanguage.json`,
scope `source.cameo`) alongside save-time Cameo diagnostics.

Exit codes: 0 success, 1 compile/runtime/check/fmt-check failure, 2 usage or file-access
exception, 124 timeout, 130 cancellation, 125 memory/step/other runtime abort. A missing
run file returns 2; a missing check input is a collected check diagnostic and returns 1.
Explicit `os.exit` preserves the script's code. Check diagnostics can be JSON; script
stdout remains raw bytes. `CameoCommands.Parse` and `Execute` expose the same typed
operations to managed automation, with stable IDs `cameo.check`, `cameo.run`,
`cameo.eval`, `cameo.dump`, `cameo.repl`, `cameo.fmt`, `cameo.test`, `cameo.help` and
`cameo.describe`. Scripts own their side effects; there is no general undo. MCP transport
is still draft, not implemented by command discovery alone.

```csharp
using var engine = Cameo.CameoEngine.CreateHermetic(maxSteps: 1_000_000);
engine.Register("scale", (double x, double k = 2.0) => x * k, threadSafe: true);
var values = engine.RunString("let xs = [scale(x) for x in [1.0, 2.0, 3.0]] return json.encode(xs)");
Console.WriteLine(values[0].ToText()); // [2.0,4.0,6.0]
```

`CameoEngine` and `ScriptEngine` support typed .NET host binding via `Register` (including
`asFuture: true` for `Task`/`Task<T>` and `threadSafe: true` for `parallel.map` workers),
`Expose` (opt-in `[Expose]` / opt-out `[Hide]` properties and methods), `DefineValue`, and
`DeclareGlobal`, automatically registering signatures with the static type checker (see
[embedding.md](embedding.md)). Use a VM owner thread with an adequate stack (tests/hosts
use 8 MiB). `Runtime` exposes existing host registration, JIT and Start/TryPump/WaitForWorkAsync
APIs; awaiting host work never authorizes another thread to touch VM state.

## Reference programs

`examples` contains 33 numbered programs plus [cookbook](cookbook.md), report, verification and performance scripts.

1. File organizer: asynchronous directory listing and a sorted, reviewable plan;
   it does not move files.
2. CSV report: explicit boundary validation constructs typed work items before a
   Query pipeline. Bad hours, missing fields and invalid booleans stop the report.
3. JSON client: offline fixture by default; optional HTTP uses explicit permission.
   Missing and null names are distinct, and a 64-bit integer survives decoding.
4. Async workflow: existing futures, a parallel worker and cancellation. This does
   not introduce structured concurrency or an asynchronous join-all shutdown.
5. Embedded events: a managed host transfers immutable results and pumps only on
   the VM owner thread while the outer host remains available.

Examples 06–17 cover stock records/control flow, recursion and mutable captures,
file/future composition with SHA-256, explicit typed recovery, cancellation/deadlines
(`cancelOnTimeout: true`), tagged `Result<T, E>` (`11`), deadline recovery (`12`),
`using` resource cleanup (`13`), pipelines and parallel `Result` transfer (`14`),
interfaces and structural conformance (`15`), the flagship strictly `--hermetic`
engineering & financial BOM showcase (`16-hermetic-engineering.cameo`) exercising
`List`/`Dict`, comprehensions, `match`, deep `freeze`, `parallel.map`, `SharpUnits`,
`SharpSafeNumerics`, and `cameo fmt --check`, and the embedded AXI/pointer hardware debugging
script (`17-embed-axi-debug.cameo`) targeting `Cameo.Embed` and the zero-heap static C++20 VM
(see [embed.md](embed.md)).

Examples 18–29 cover functional modeling, build graphs, expression evaluation,
protocols, ETL, simulation, tail calls, hardware configuration, RTOS supervision,
telemetry, binary frames and [reports](report.md). Example 30 composes futures and checks child failures. [Example 31](../examples/31-unicode.cameo) measures Unicode text and preserves binary data. [Example 32](../examples/32-tagged-templates.cameo) defines template tags.

[Example 33](../examples/33-logging.cameo) writes to a [log](#logging).

`bash examples/run.sh` verifies all 33 through CLI, embedded compiler or host entries
after building. The automated suite also checks malformed fixture and denied-network paths.
No live internet service or GUI toolkit is required.

## Direction and deliberate gaps

The positive-minded panel was five simulated design perspectives (C#, F#, Go, Lua
and script authors), reviewed over five rounds; no real language architect participated.
Most core ergonomic pieces from that roadmap are now implemented (`fn`/braces/`let`/`var`,
unified `.` calls, `Result<T, E>`, `try`/`catch`, `using`, `interface`, `match`,
`import`/`export`, `List`/`Dict`/comprehensions, deep `freeze`, `--hermetic`,
`parallel.map`, `units`, `safenum`, `cameo fmt`, and VS Code TextMate highlighting +
diagnostics on save).

Examples 25 and 27 exercise typed decoding and task scopes. Use
`json.decodeAs<T>` and `csv.decodeAs<T>` for schema validation, then check
domain constraints. A cast alone does not validate external data.
Asynchronous JIT compilation and MCP transport remain open.

Reuse decision: keep the established parser/checker/compiler and libraries, with an
explicit source-language strategy and gated syntax, rather than duplicate the VM or
rewrite source text. No dependency is added. The versioned SDK and existing libraries
remain the compatibility baseline. The bounded executable evidence is the paired Teal/
Cameo tests and reference programs, not a claim that the broader design is qualified.

A useful future Dafny experiment is the parenthesis-pairing helper: prove cursor bounds,
progress and matching-index validity, emit C#, and test through the parser. No such
proof/generated integration is included here; parser tests are finite evidence only.

### Source libraries

`use lib.report` binds `report`. A script beside `lib/` can use `use report`
directly. Rename modules with `as` or select exports with braces.
See [library semantics and commands](libraries.md).
