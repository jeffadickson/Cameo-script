# Cameo 1.0 Language Specification

**Status:** Locked (`_VERSION == "Cameo 1.0"`)  
**Implementation:** `Cameo.Runtime` / `Cameo.Language` (.NET 11) and `Cameo.Embed` (freestanding C++20 static VM)

---

## 1. Design Contract

Cameo 1.0 is a statically typed, deterministic, embeddable scripting language combining:

- **Starlark-grade hermeticity** (`--hermetic` / `CameoEngine.CreateHermetic`): frozen stdlib modules and global stdlib keys, zero wall-clock/RNG/I/O/filesystem/network/debug/dynamic-`load` exposure, deterministic insertion-ordered `Dict<K, V>` and `Set<T>`, cycle-safe deep `freeze()`, mutation-during-iteration guards, deterministic `tostring()` (zero object hash leaks), deterministic `parallel.map`, and explicit-seed `math.rng(seed)`.
- **F#-inspired functional modeling**: algebraic discriminated `union` types, immutable-by-default `record` types (with structural equality/hashing, auto-freeze, `expr with { field = val }` copy-update, and explicit `mut record` opt-in for mutable records), expression-position `if ... { ... } else { ... }`, exhaustive `match` (unions, enums, `Result<T, E>`, booleans, ranges `a..=b`/`a..b`, record destructuring, OR-patterns, `is Type(binding)`, `if` guards), pipe `|>` with `_` placeholder, forward composition `>>`, complete `Result<T, E>` monadic combinators, complete `List<T>` functional combinators, and O(1)-stack tail-call optimization (TCO) in both Interpreter and IL JIT.
- **Starlark-grade ergonomics**: default parameter values, compile-time zero-overhead named arguments (including `.NET` `Register`/`Expose` delegates), `#{ k: v }` Dict literals, `#[a, b]` Set literals, multi-clause list/dict/set comprehensions, `in`/`!in` membership, and 0-based half-open slicing `x[start:end]`.
- **Unified 0-based indexing convention:** 0-based indexing across `List<T>`, `args` (CLI arguments), `FloatArray`, `Cameo.Embed` fixed `[...]` arrays (`arr[0]`, `arr.len()`, `#arr`), Cameo tuples (`{A, B}`), `enumerate()`, `indexOf()`, array destructuring, half-open slicing `x[start:end]` (with negative-index support), range loops `for i in 0..n`, `Future.race`/`Context.select`, and `Ptr`/`MemView` offsets. (Legacy Lua `table.*` / `arg[1]` / `.tl` files remain 1-based for Teal/Lua compatibility.)
- **Go-, Swift-, and Kotlin-inspired pragmatic ergonomics**: lexical `defer` (LIFO cleanup on block exit, `return`, `try`, `break`, `continue`), Swift-style `guard` (`guard cond else { ... }`, `guard let x = expr else { ... }`, `guard let v, ok = expr; cond else { ... }` with compile-time exit checking & flow narrowing), scoped `if let/var ...; cond { ... }` and optional-binding `if let x = expr { ... }`, range `for i in 0..n` / `0..=n` loops and `x in 0..=100` / `x !in 0..n` bounds checks, labeled loops (`outer: for/while` with `break`/`continue outer`), distinct nominal newtypes (`type TaskId integer`), integer/bitmask `enum`s with `iota`, compile-time extension functions (`fn Type.method(...)` — 100% hermetic, zero metatables), schema-driven `json.decodeAs<T>` / `csv.decodeAs<T>` (`Result<T, DecodeError>`), contextual error wrapping (`Error.wrap`/`is`/`chain`, `Result.withContext`), `Context` & `TaskScope` (`errGroup`, `Context.select`, `Future.race`), orthogonal `Reader`/`Writer`/`Closer` + hermetic `BytesBuffer`, table-driven `test.*` subtests & benchmarks, and `cameo check --strict`.
- **Embedded profile (`Cameo.Embed`)**: zero-heap, zero-exceptions, zero-RTTI, integer-only-by-default static subset compiling to Castagnoli CRC-32C `CEMB` v1 packages for bare-metal and NexRT targets (supporting immutable/`mut` records with statically devirtualized inline methods, non-recursive scalar-payload `union`s, integer/bitmask `enum`s, distinct newtypes, `defer`, `guard`, range `for`/`in`, static extension functions, fallible/signed `Ptr`, `peek`/`poke`, and bounded `.bss` `MemView` slices).

---

## 2. Lexical Grammar

- **Comments:** `// ...` (line), `/* ... */` (nestable block), `//#pragma ...` (checker pragma).
- **Identifiers:** `[A-Za-z_][A-Za-z0-9_]*`.
- **Keywords:** `and`, `as`, `break`, `catch`, `continue`, `defer`, `do`, `else`, `enum`, `export`, `extends`, `false`, `fn`, `for`, `from`, `function`, `global`, `goto`, `guard`, `if`, `implements`, `import`, `in`, `interface`, `iota`, `is`, `let`, `local`, `match`, `mut`, `nil`, `not`, `or`, `readonly`, `record`, `repeat`, `require`, `return`, `self`, `static`, `then`, `true`, `try`, `type`, `union`, `until`, `using`, `var`, `where`, `while`, `with`.
- **Literals:**
  - Integers: decimal (`42`), hex (`0x2A`).
  - Floats: `3.14`, `1e-6`, `0x1.8p2`. (In Cameo mode, `.` followed immediately by `.` is NOT consumed by number lexing so range patterns `0..=100` and `0..10` tokenize cleanly.)
  - Physical unit quantities: decimal/integer directly followed by an ISO 80000 unit suffix (e.g., `2.5V`, `100nF`, `4.7kOhm`, `50Ω`, `4.7µH`, `40mm`, `10ns`, `24h`), compiling to dimension-checked `SharpUnits.Quantity` values.
  - Strings: `"..."`, `'...'`, multi-line raw `"""..."""`, interpolated `$"..."`, `$'...'`, `$"""..."""`. With n dollars (`$$"..."`) a hole is written with n braces and shorter runs of braces are text. An interpolated string directly after a name or dotted path is a tagged template (Section 3).
  - Regex: `/pattern/flags` (contextually after `=~`, `!~`, or expression-start positions).

---

## 3. Core EBNF Grammar

```ebnf
Program       := { Statement } ;

Statement     := ExportDecl
               | ImportDecl | UseDecl
               | FnDecl
               | RecordDecl
               | UnionDecl
               | InterfaceDecl
               | EnumDecl
               | TypeAliasDecl
               | LetDecl
               | VarDecl
               | IfStat
               | GuardStat
               | WhileStat
               | ForStat
               | DoBlock
               | DeferStat
               | UsingStat
               | ReturnStat
               | BreakStat | ContinueStat
               | AssignOrCallStat ;

DeferStat     := "defer" ( BraceBlock | Statement ) ;
GuardStat     := "guard" ( ( LetDecl | VarDecl ) [ ";" Expr ] | Expr ) "else" BraceBlock ;
LoopLabel     := Ident ":" ( ForStat | WhileStat ) ;
IfInitStat    := "if" ( LetDecl | VarDecl ) ( ";" Expr BraceBlock | BraceBlock ) ... ;
RangeForStat  := "for" Ident "in" Expr ( ".." | "..=" ) Expr BraceBlock ;
RangeInExpr   := Expr ( "in" | "!in" ) Expr ( ".." | "..=" ) Expr ;
DistinctType  := [ "global" ] "type" Ident Type ;
ExtFnDecl     := "fn" Type "." Ident [ TypeParams ] "(" [ ParamList ] ")" [ "->" TypeList ] BraceBlock ;

ExportDecl    := "export" ( FnDecl | LetDecl | VarDecl | RecordDecl | UnionDecl | InterfaceDecl | EnumDecl | TypeAliasDecl ) ;
UseDecl       := "use" Ident { "." Ident } [ "as" Ident | "{" ImportItem { "," ImportItem } "}" ] ;
ImportDecl    := "import" ( "{" ImportItem { "," ImportItem } "}" | Ident ) "from" StringLit ;
ImportItem    := Ident [ "as" Ident ] ;

FnDecl        := [ "global" ] "fn" Ident [ TypeParams ] "(" [ ParamList ] ")" [ "->" TypeList ] BraceBlock ;
ParamList     := Param { "," Param } ;
Param         := Ident [ "?" ] [ ":" Type ] [ "=" Expr ] ;

RecordDecl    := [ "global" ] [ "mut" | "readonly" ] "record" Ident [ TypeParams ] [ "implements" TypeList ] "{" { RecordMember } "}" ;
RecordMember  := Ident [ "?" ] ":" Type
               | [ "static" ] "fn" Ident [ TypeParams ] "(" [ ParamList ] ")" [ "->" TypeList ] BraceBlock ;

UnionDecl     := [ "global" ] "union" Ident [ TypeParams ] "{" UnionCase { "," UnionCase } [ "," ] "}" ;
UnionCase     := Ident [ "(" [ UnionField { "," UnionField } ] ")" ] ;
UnionField    := [ Ident ":" ] Type ;

InterfaceDecl := [ "global" ] "interface" Ident [ TypeParams ] [ ("extends" | "is") TypeList ] "{" { InterfaceMember } "}" ;
EnumDecl      := [ "global" ] "enum" Ident [ ":" "integer" ] "{" ... "}" ;
TypeAliasDecl := [ "global" ] "type" Ident [ TypeParams ] "=" Type ;

LetDecl       := "let" ( BindingList [ ":" TypeList ] "=" ExprList | DestructurePattern "=" Expr ) ;
VarDecl       := "var" ( BindingList [ ":" TypeList ] "=" ExprList | DestructurePattern "=" Expr ) ;

IfExpr        := "if" Expr BraceBlockExpr { "else" "if" Expr BraceBlockExpr } "else" BraceBlockExpr ;
WithExpr      := PostfixExpr "with" "{" Ident "=" Expr { "," Ident "=" Expr } [ "," ] "}" ;

MatchExpr     := "match" Expr "{" MatchArm { "," MatchArm } [ "," ] "}" ;
MatchArm      := MatchPattern { "|" MatchPattern } [ "if" Expr ] "=>" ( BraceBlock | Expr ) ;
MatchPattern  := "_"
               | LowerIdent
               | Literal [ ("..=" | "..") Literal ]
               | "is" Type [ "(" Ident ")" ]
               | ( "Ok" | "Err" ) "(" CaseArg ")"
               | [ UpperIdent "." ] UpperIdent [ "(" CaseArg { "," CaseArg } ")" ]
               | UpperIdent "{" RecordPatField { "," RecordPatField } [ "," ] "}" ;
CaseArg       := Literal | Ident | "_" ;
RecordPatField := Ident [ "=" Literal ] ;

ListItem      := Expr | "..." Expr ;
ListExpr      := "[" [ ListItem { "," ListItem } [ "," ] ] "]"
               | "[" Expr CompClauses "]" ;
SetExpr       := "#[" [ Expr { "," Expr } [ "," ] ] "]"
               | "#[" Expr CompClauses "]" ;
DictExpr      := "#{" [ Expr ":" Expr { "," Expr ":" Expr } [ "," ] ] "}"
               | "#{" Expr ":" Expr CompClauses "}" ;
CompClauses   := { "for" Ident [ "," Ident ] "in" Expr [ "if" Expr ] }+ ;

TaggedTemplate := Ident { "." Ident } InterpStringLit ;   (* no whitespace before the "$" *)
SliceExpr     := PostfixExpr "[" [ Expr ] ":" [ Expr ] "]" ;
ArrowExpr     := "(" [ ParamList ] ")" [ "->" TypeList ] "=>" ( BraceBlock | Expr ) ;
```

Note: Inside a `{ ... }` match arm block, a trailing `if ... { ... } else { ... }` expression or `match ... { ... }` expression is accepted directly as the arm's value expression, propagating expected types (such as `Result<T, E>`).

---

## 4. Operator Precedence (Lowest to Highest)

| Precedence | Operators | Associativity | Notes |
| --- | --- | --- | --- |
| 1 | `\|>` | Left | Pipeline; substitutes `_` slot or inserts at argument 1 |
| 2 | `??` | Right | Null-coalescing (falls back only on `nil`) |
| 3 | `\|\|` / `or` | Left | Logical OR |
| 4 | `&&` / `and` | Left | Logical AND |
| 5 | `==`, `!=`, `~=`, `<`, `<=`, `>`, `>=`, `=~`, `!~`, `in`, `!in` | Left | Comparisons, regex match, membership |
| 6 | `\|` | Left | Bitwise OR; `Dict \| Dict` merge; `Set \| Set` union |
| 7 | `^` | Left | Bitwise XOR |
| 8 | `&` | Left | Bitwise AND; `Set & Set` intersection |
| 9 | `<<`, `>>` | Left | Bitwise shift; `f >> g` forward function composition |
| 10 | `..` | Right | String concatenation |
| 11 | `+`, `-` | Left | Arithmetic; `List + List` concat; `Set - Set` difference |
| 12 | `*`, `/`, `~/`, `%` | Left | Multiply, float div, floor div (`~/`), modulo |
| 13 | `is`, `as`, `with` | Left | Runtime type test, static cast, record copy-update |
| 14 | `!`, `not`, `#`, `-` (unary), `~` (bitwise NOT) | Right | Prefix unary |
| 15 | `**` | Right | Exponentiation |
| 16 | `.`, `?.`, `[]`, `?[]`, `[:]`, `()`, `?()` | Left | Postfix member, optional chain, index, slice, call |

---

## 5. Static Type System & Collection Guarantees

A list spread starts with `...` followed by a name, list literal or grouped
expression. Bare `...` retains vararg meaning. A spread source has type
`List<T>` with T assignable to the destination element type. Copy the values
shallowly at that point in left-to-right evaluation. Spread cannot be the
body of a comprehension. Static Cameo.Embed rejects dynamic list spread.

In a Cameo interpolation, a final colon can introduce a numeric format.
The suffix is either a comma or an optional width, optional dot plus precision,
then one of `f`, `e`, `%`, `eng`, `si`. Each specified digit field has one
or two ASCII digits. A comma alone requires an integer-convertible value at runtime;
a comma in front of `f` or `%`, without a width, groups the digits before the point.
The suffix lowers to a typed `formatNumber` call inside the existing string
formatter. Plain holes retain their original conversion. See the
[language guide](language.md#formatting-engineering-values) for examples,
raw string rules and the ownership contract of `snapshot<T>(T)`.

`tag$"p0{e1}p1...{eN}pN"` is the call `tag([p0, ..., pN], [e1, ..., eN])`. The
N+1 parts have escapes and doubled braces decoded. The N values are unconverted,
except that a format suffix passes the formatted string, and each hole contributes
exactly one value. Evaluate the tag, then the holes left to right, then call. The
checker applies the ordinary call rules, with parts of type `List<string>`, and
the result has the tag's return type. As a pipeline stage it is a complete
expression whose result is called. Static Cameo.Embed rejects it (`CAMEOEMB001`).

1. **Records:** Braced `record` declarations enforce all non-optional fields on literals (optional fields `field?: T` are nullable `T | nil` and omittable) and are **immutable by default**: field mutation is rejected at compile time, instances are auto-frozen at runtime, structural `==` and order-independent value hashing (usable as `Dict` keys and `Set` elements) are synthesized automatically, `expr with { ... }` copy-update preserves enum literal checking, and instances transfer cleanly across `parallel.map` / `Future.parallel` workers. Use `mut record` to opt in to mutable fields (`readonly record` is accepted as an alias for `record`). `operator <op>(other: T) -> R { ... }` and unary `operator <op>() -> R { ... }` define operators other than comparison for equality; `get name -> T { ... }` defines a computed read-only property that literals and `with` do not accept. An unknown field, method, export, union case or named argument is reported with the nearest known name (`did you mean 'x'?`).
2. **Algebraic Discriminated Unions:** `union Name[<T>] { Case(f: T), Unit }` generates nominal tagged immutable values with structural `==`, value hashing, deterministic `tostring()`, generic instantiation (including polymorphic unit cases like `Option.None`), parallel worker transfer, and compile-time exhaustive `match` verification.
3. **Exhaustiveness & Patterns:** `match` enforces compile-time exhaustiveness on `enum`, `union`, `Result<T, E>`, and `boolean` scrutinees. Guarded arms (`if cond`) and partial literal sub-patterns (e.g., `Expr.Lit(0)`, `Ok(0)`) do not count as unconditional coverage. Bare lowercase identifiers (`other => ...`) act as catch-all variable bindings; uppercase identifiers (`Empty => ...`) match unqualified unit union cases.
4. **Named Arguments & Defaults:** `Param.Default` validates default expressions against declared types (or infers parameter types). Named arguments (`f(1, tag = "x")`) resolve completely at compile time with zero runtime overhead, including `.NET` `Register`/`Expose` delegates. A comma may follow the last argument. A last parameter `..name: R` (`R` a record type) is a parameter group: named arguments that match a field of `R` become fields of one `R` record, which the call builds at compile time; with an explicit group argument they update a copy of it.
5. **Forward Composition (`f >> g`):** Validates `f`'s return types against `g`'s parameter types at compile time and returns a typed composed function; integer operands retain bitwise right-shift semantics.
6. **Collections (`List<T>`, `Dict<K, V>`, `Set<T>`, `Query<T>`):**
   - `List<T>` separates mutating operations (`push`, `pop`, `set`, `insert`, `remove`, `clear`, `extend`, `reverse`, `sort`) from non-mutating functional operations (`reversed`, `sorted`, `slice`, `map`, `filter`, `flatMap`, `reduce`, `fold`, `scan`, `zip`, `enumerate`, `take`, `skip`, `chunk`, `windowed`, `distinct`, `distinctBy`, `groupBy`, `partition`, `sortBy`, `min`, `max`, `sum`, `minBy`, `maxBy`, `sumBy`, `find`, `first`, `last`, `count`, `any`, `all`, `toDict`, `toSet`, `parallelMap`) and `List.range(first, last [, step])`.
   - `Query<T>.toList()` returns `List<T>` directly (`Query<T>.toDict(...)` returns `Dict<K, V>`, and `Query<T>.toTable()` returns a raw Lua array table when interoperating with `table.*`).
   - `Query<T>` is lazy: steps build a plan, results (`toList`, `first`, `count`, `for`, ...) read the source, run callbacks once per row read and per result, and stop as early as they can. Sorting is stable; `thenBy` must directly follow `orderBy` or `thenBy`. A `for` over a value of static type `Query` closes its source on every exit.
   - Over `db.sqlite(path).table(name)` and `.query(sql, values)`, a prefix of the steps becomes one parameterised statement. The observable result (rows, order, value types, errors) is the one of the same steps after `inMemory()`; a step without a provably equal SQL form ends the prefix. `explain()` shows the statement and the remaining steps. See [Queries](language.md#queries).
   - Explicit type arguments (`f<T>(x)`, `db.table<T>(name)`) bind the type parameters of a generic function in order.
   - `Dict<K, V>` and `Set<T>` remain intentionally lean: transformation is expressed via `#{ k: v for ... }` and `#[ x for ... ]` comprehensions rather than duplicating `List` combinators.
7. **Physical Units & Safe Numerics:** Built-in `units` (`SharpUnits`) enforces ISO 80000 compile-time dimension and affine point safety (`QuantityPoint + QuantityPoint` rejected at compile time). `safenum` (`SharpSafeNumerics`) provides policy-checked integers, `Fixed64`, and `Decimal64`/`Decimal128`.
8. **Structured File I/O & Verilog Memory Images:** See `docs/requirements/file-io.md` (`REQ-IO-001`–`REQ-IO-007`). Raw binary files use `fs.read` / `fs.write`; format modules provide railway one-call `json.load`/`json.save`, `csv.load`/`csv.save`, `hex.load`/`hex.save`, and Verilog `$readmemh`/`$readmemb` `hex.readmem`/`hex.writemem` (with pure string codecs `hex.parseMem`/`hex.formatMem` available in all profiles). Schema-driven `json.decodeAs<T>(text)` and `csv.decodeAs<T>(text)` validate records, optional fields, nested lists/dicts, and enums at runtime against the checked static type, returning `Result<T, DecodeError>` with exact field paths (`$.boards[0].baud`, `row 1.hours`).
9. **Nominal Newtypes, Integer/Bitmask Enums & Static Extension Functions:** `type TaskId integer` defines a zero-overhead nominal type distinct from `integer` (explicitly converted via `TaskId(x)` / `integer(t)`). `enum Flags : integer { A = 1 << iota, B = 1 << iota }` folds members to integer constants at compile time with bitwise ops and exhaustive `match`. `fn Type.method(...) -> Ret { ... }` binds a lexically scoped extension method statically at compile time with zero runtime metatables (safe in `--hermetic` and `Cameo.Embed`); real methods on the receiver type take precedence.
10. **Control Flow, Cleanup & Range Ergonomics:** `defer` executes LIFO on every exit from its enclosing block (evaluating `return` values first; `return`/`break`/`continue` cannot escape a `defer`). `guard` enforces that its `else` block exits scope and narrows bindings/facts for the rest of the enclosing block. `if let x = expr { ... }` narrows non-nil `x` inside the `then` branch. `for i in a..b` (half-open) / `a..=b` (inclusive) and `x in a..b` / `a..=b` lower directly to integer loops/comparisons. A list, dict or set comprehension clause accepts the same ranges. Function bodies see every top-level `fn` of their file, also those defined further down; file-level statements see a `fn` from its definition on. `ipairs` on a `List` or `FloatArray` starts at index 0 and, for a `List`, yields every item including nil.
11. **Concurrency, I/O Contracts, Error Wrapping & Testing:** `Context` (`background`, `withCancel`, `withTimeout`, `deriveCancel`, `deriveTimeout`, `await`, `select`), `TaskScope` (`run`, `errGroup`, `joinAll`), and `Future.race` provide structured cancellation and deadlines. Structural `Reader`/`Writer`/`Closer` interfaces unify `FILE`, hermetic `BytesBuffer`, and user records via `BytesBuffer.copy` / `io.copy`. `Error.wrap`/`unwrap`/`root`/`is`/`chain` and `Result.withContext(msg)` attach context while preserving typed causes. `test.case`/`table`/`expect`/`expectEq`/`expectErr`/`summary`/`bench` provide built-in table-driven subtests and microbenchmarks.

---

## 6. Design Discipline (Intentionally Excluded from Cameo 1.0)

To keep Cameo 1.0 small, predictable, and embeddable without becoming a kitchen-sink language, the following are intentionally **out of scope**:

- **No implicit currying or partial application** (use explicit `(x) => f(a, x)` or pipe placeholder `x |> f(a, _)`).
- **No computation expressions, monad/typeclass syntax, or operator overloading outside record metamethods** (use `try`/`catch`, `Result.andThen`, and explicit interfaces).
- **No custom user-defined infix operators or macro syntax inside Cameo 1.0 surface files**.
- **No duplicate transformation method suites on `Dict`/`Set`** (use comprehensions `#{...}` / `#[...]` or `.keys()`/`.values()`/`.toList()`).
- **No inheritance hierarchies or abstract base classes** (prefer `record`, `union`, and structural/nominal `interface`).
- **No silent null coercion or implicit global state** (explicit `??`/`?.` and explicit-seed `math.rng(seed)`).

---

## 7. Hermeticity Contract (`--hermetic` / `CameoEngine.CreateHermetic`)

When running in `Hermetic` mode:
- **Removed modules/functions:** `os`, `time`, `io`, `fs`, `aio`, `db`, `cli`, `debug`, `dofile`, `Future`, `jit`, `hdf5`, `fst`, `load`, `loadstring`, `setmetatable`, `collectgarbage`, `math.random`, `math.randomseed`, `crypto.random*`, `crypto.uuid`, `json.load`/`save`, `csv.load`/`save`, `hex.load`/`save`, `hex.readmem`/`writemem`.
- **Immutable environment:** All stdlib module tables are deep-frozen before execution; all stdlib/host keys in `_G` are immutable (`Globals.FrozenKeys`); all imported module exports are auto-frozen.
- **Deterministic containers & formatting:** `Dict<K, V>`, `Set<T>`, and `Table` preserve insertion order. `List`, `Dict`, and `Set` guard against mutation during iteration via monotonic version counters. `tostring()` never emits CLR object hashes (`<table>`, `<function name>`, `Point { x = 1, y = 2 }`).
- **Deterministic parallelism & PRNG:** `parallel.map` / `list.parallelMap` isolate workers with value transfer (including `record`, `union`, `Result`, `List`, `Dict`, `Set`, `FloatArray`, `Quantity`, and `Decimal64`) and combine chunks in deterministic order. `math.rng(seed, seed2?)` provides an explicit-seed, zero-global-state PRNG.

---

## 8. `Cameo.Embed` Subset Matrix

| Feature | Host / Hermetic Cameo 1.0 | `Cameo.Embed` (`CEMB` v1 / C++20 `StaticVm`) |
| --- | --- | --- |
| `fn`, `let`, `var`, default/named args, `if` expr, `defer`, `guard`, `if let`, range `for`/`in`, labeled loops | Supported | Supported (zero-heap static lowering) |
| `enum` (string & `iota` integer/bitmask), distinct newtypes (`type T U`), static `fn Type.method(...)` extensions | Supported | Supported (zero-overhead compile-time lowering) |
| `record`, `mut record` (including inline `fn` & `static fn` methods) | Supported | Supported (statically devirtualized, zero metatables) |
| Non-recursive scalar-payload `union` + exhaustive `match` | Supported | Supported (lowered to tagged static tables, zero heap) |
| `match` (literals, ranges, enums, union cases, guards) | Supported | Supported |
| `Ptr` (incl. `try_read*`, `read*s`), `peek*`/`poke*`, `MemView` (`slice`/`sub`/`fill8`/`copy_from`/`equals`/`crc32`/`hexdump`), `axi.*`, `dbg.*`, `rtos.*`, fixed 0-based arrays `[ ... ]` (`arr[0]`, `arr.len()`, `#arr`) | Host simulation (`SimulatedEmbedHost`) | Native zero-heap C++20 opcodes & `.bss` pools |
| Dynamic `List` heap ops (`push`/`map`/`filter`), `Dict`, `Set`, comprehensions, slicing `x[a:b]`, tagged templates | Supported | Rejected (`CAMEOEMB001`) |
| Recursive/generic/heap-payload `union`, `with { ... }`, `units`, `safenum`, `{K: V}` maps | Supported | Rejected (`CAMEOEMB001` / `CAMEOEMB018`) |
| Floats / `math.*` | Supported | Disabled by default (`--floats` opts in) |
| AXI / `Ptr` writes | N/A | Allowed unless `--read-only` |

---

## 9. Managed Concurrency, CLI, Language Server & Reference Examples

### Managed concurrency contract

With the future library enabled, `job.result()` has type `Result<T, FutureError>`.
It accepts the same positional arguments and direct dot-call labels as
`await(timeout: seconds, cancelOnTimeout: flag)`. A timeout ends the wait.
Source cancellation is opt-in. The existing `await` pair and throwing `get`
remain supported. The short names `ready`, `any`, `map`, `andThen` and
`recover` alias `completedFuture`, `anyOf`, `thenApply`, `thenCompose` and
`exceptionally`. `Future.all` resolves to a zero-based List in input order.
Legacy `allOf` returns a table. Neither operation owns sibling cancellation.

`TaskScope.joinAll([parent,] body)` returns `Result<T, List<FutureError>>`.
Return the body value only on success. Report the body or cancellation reason
first, then failed children in spawn order. See the [scope rules](language.md#choose-a-task-scope).
These managed APIs are unavailable in the hermetic and static profiles.

### CLI and language server

- `cameo check [--json] [--strict] <file.cameo>...` — static type check (human or JSON diagnostics; `--strict` rejects legacy Lua/Teal synonyms and promotes unused diagnostics to errors).
- `cameo run [--hermetic|--sandboxed] [--jit] [--profile] [--max-steps N] [--timeout S] <file.cameo> [args...]` — execute script.
- `cameo fmt [--check] [--migrate] <file.cameo>...` — canonical 4-space formatter.
- `cameo test [--json] <file.cameo>...` — isolated test runner.
- `cameo lsp` — JSON-RPC 2.0 Language Server over stdio (diagnostics, hover, go-to-definition, references, prepareRename/rename, codeAction quick-fixes, completion, signature help, formatting).
- `cameo embed [...] <file.cameo>` — static `CEMB` v1 compiler, C++20 `.rodata` header/hex/map emitter, SVD regmap generator, FST trace exporter, and UART uploader.
- `cameo repl [--sandboxed|--hermetic]` / `cameo dump` / `cameo -e|-n|-p`.

### Text and binary values (managed VM and JIT)

Ordinary strings preserve bytes. The immutable types `bytes`, `utf8` and `rune`
are distinct and require explicit conversion. Equality between values of the
same new type compares their exact byte sequences without normalization.
`bytes.new` preserves all octets. `utf8.new` and `bytes.decode` accept only
well-formed UTF-8. `rune.new` accepts integers in [0, 0x10FFFF] excluding
[0xD800, 0xDFFF]. Violations raise runtime errors. `tostring` returns the
underlying bytes. For a `string` or `utf8`, `byteLength()` counts octets,
`runeLength()` counts Unicode scalars and `utf16Length()` counts UTF-16
code units. The latter two require valid UTF-8. See [Strings](language.md#strings).

### Reference Example Gallery (`examples/run.sh` — 33 numbered programs with mode-specific checks)

| Range | Area | Highlights |
| --- | --- | --- |
| `01`–`05` | I/O, Futures & Host Embedding | File organizer, CSV/JSON validation, `Future.allOf` with `List`, managed `CameoHost` event loop |
| `06`–`15` | Core Language & Safety | `readonly record`, range `match`, recursion, futures, `Result<T, E>`, `try`/`catch`, `using`, pipelines, interfaces |
| `16` | Hermetic Engineering BOM | `--hermetic`, `SharpUnits` ISO 80000 affine points + SIMD series, `Decimal64`, `Fixed64`, `parallel.map` |
| `17` | `Cameo.Embed` Bare-Metal / NexRT | Zero-heap `Ptr`, `axi.*` MMIO/burst, `dbg.*` bitfields/trace, `rtos.*` stack guards |
| `18` | Functional Domain Modeling | Unions, `readonly record`, `with`, guards, ranges, record patterns, `\|>` with `_`, `>>` |
| `19` | Hermetic Build Graph (Starlark) | Default/named args, `Dict`/`Set` algebra, multi-clause comprehensions, cycle detection, deep `freeze()` |
| `20` | Algebraic Expression Evaluator | Recursive `union Expr`, literal sub-patterns (`Expr.Lit(0)`), constant folding, `Result<integer, EvalError>` |
| `21` | Event-Sourced State Machine | Immutable `Order` transitions with `with`, guarded `match`, `List.scan` audit trail |
| `22` | Railway ETL & Analytics Pipeline | `flatMap`, `Result.partition`, `distinct`, `groupBy`, `windowed`, `chunk`, `>>`, `\|>` with `_` |
| `23` | Scientific Monte Carlo Simulation | Explicit-seed `math.rng`, `FloatArray` SIMD ops/quantiles/`interp`, `SharpUnits`, `parallel.map` transferring `readonly record`s |
| `24` | Tail-Recursive Functional Algorithms | 50,000-frame O(1)-stack TCO, GCD, Collatz, binary search, `List.range`, slicing `xs[a:b]`, `>>` |
| `25` | Hermetic Board Bring-Up Validator | `json.decodeAs<T>`, `Result.withContext`/`Error.is`, `SharpUnits`, distinct newtypes, `iota` bitmask `enum`, `BytesBuffer`/`Writer`, `test.table` |
| `26` | `Cameo.Embed` RTOS DMA Supervisor | Devirtualized inline methods (`DmaChannel`), `defer`, `iota` `enum`, `RegOffset` newtype, fallible `peek`/`poke`/`try_read32`, `MemView` (`sub`/`fill8`/`copy_from`/`equals`/`crc32`/`hexdump`) |
| `27` | Structured Telemetry Pipeline | `Context`, `TaskScope.run`/`errGroup`, `Future.race`, `Context.select`, LIFO `defer`, `csv.decodeAs<T>`, `FloatArray` median/max |
| `28` | Hardware Protocol Frame Codec | Width-checked `Bv<32>` + `bit.bits`/`concat`/`popcnt` + signed `>>>`, `iota` bitmask `enum`, `union Frame` + guarded exhaustive `match`, `test.table` |
| `29` | Report Generation Module | `examples/lib/report.cameo` shipped as a real `export`/`import` module: typed `record` + `union` document AST, fluent immutable `with` builder, four pure `Writer`/`BytesBuffer` renderers (ASCII, Markdown, HTML, JSON), `test.table` probes, JSON decode/re-encode round-trip |
| `30` | Async reports | Typed futures, ordered batches, first settlement, recovery and collected scope failures |
| `31` | [Unicode](../examples/31-unicode.cameo) | Strict UTF-8, binary payloads, runes and UTF-16 lengths |
| `32` | [Tagged templates](../examples/32-tagged-templates.cameo) | HTML escaping and SQL parameters from `tag$"..."`, nested and dotted tags |
| `33` | [Logging](../examples/33-logging.cameo) | Messages with levels and fields for the log of the host |

See [library search order and dependency rules](libraries.md). Shared example modules live in `examples/lib/` and resolve relative to the entry script (`import { ... } from "lib.report"` → `examples/lib/report.cameo`); example `29` renders its output through all four encoders with zero I/O inside the module.
