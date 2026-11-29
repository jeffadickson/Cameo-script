# Requirements: Structured File Load/Save & Verilog Memory I/O

**Scope:** `Cameo.Runtime` (`FsLib`, `JsonLib`, `TextToolsLib`, `CodecLib`, `StdlibRegistry`), `dotnet.d.tl` prelude types, and `Cameo.Tests`.

---

## Requirements

### `REQ-IO-001` — Raw Binary File I/O (`fs.read` / `fs.write`)
- `fs.read(path)` and `fs.write(path, data)` shall read and write arbitrary byte sequences losslessly (including NUL `0x00` bytes and high bytes `0x80..0xFF`).
- Both operations shall enforce the host `FilePolicy` via `AuthorizeFile` and return railway-style `result, nil` or `nil, IoError` without raising on I/O failures.
- **Verification:** `FileIoCodecTests.BinaryFileRoundTrip_AndPolicy`

### `REQ-IO-002` — One-Call JSON File Load/Save (`json.load` / `json.save`)
- `json.load(path)` shall authorize read access, read the file, and decode JSON in a single call, returning `value, nil` on success or `nil, IoError | JsonError` on failure.
- `json.save(path, value [, options])` shall encode `value` (supporting `{ indent, sortKeys }`, `Table`, `List`, `Dict`, and records) **before** touching the filesystem, then authorize write access and write the encoded UTF-8 bytes, returning `true, nil` or `nil, IoError | JsonError`.
- If encoding fails (e.g. cycle, unsupported value, NaN/Inf), the target file shall not be created or modified.
- **Verification:** `FileIoCodecTests.JsonLoadSave_RoundTripAndErrors`

### `REQ-IO-003` — One-Call CSV File Load/Save (`csv.load` / `csv.save`)
- `csv.load(path [, options])` shall authorize read access, read the file, and decode CSV with `CsvOptions` (`header`, `separator`, UTF-8 BOM handling), returning `rows, nil` or `nil, IoError | CsvError`.
- `csv.save(path, rows [, options])` shall encode `rows` (accepting Lua tables as well as Cameo `List` of rows / `Dict` rows / `List` `columns`) before touching the filesystem, authorize write access, and write the CSV text, returning `true, nil` or `nil, IoError`.
- **Verification:** `FileIoCodecTests.CsvLoadSave_RoundTripAndCameoLists`

### `REQ-IO-004` — Plain Hex File Load/Save (`hex.load` / `hex.save`)
- `hex.load(path)` shall authorize read access, strip ASCII whitespace (`' '`, `'\t'`, `'\r'`, `'\n'`) and line comments (`# ...` and `// ...`), and decode the remaining hex digits to exact raw bytes, returning `bytes, nil` or `nil, IoError | DecodeError`.
- `hex.save(path, data [, options])` shall format `data` as hex with optional `HexOptions` (`bytesPerLine`, `uppercase`, `separator`), authorize write access, and write the file, returning `true, nil` or `nil, IoError`.
- **Verification:** `FileIoCodecTests.HexLoadSave_WhitespaceCommentsAndFormatting`

### `REQ-IO-005` — Verilog `$readmemh` / `$readmemb` Pure Codecs (`hex.parseMem` / `hex.formatMem`)
- `hex.parseMem(text [, options])` shall parse IEEE 1800 Verilog `$readmemh` (default `radix = "hex"`) and `$readmemb` (`radix = "bin"`) memory image text into a 0-based Cameo `List<integer>`, supporting:
  - Whitespace-delimited words, `_` digit separators, optional `0x`/`0X` hex prefix,
  - `// ...` single-line comments and `/* ... */` block comments,
  - `@HHHH` hexadecimal address directives (filling gaps with `fill`, default `0`),
  - Optional `start` address offset, fixed `length` depth (pre-filled with `fill` and bounds-checked), and `fill` value.
- Malformed tokens, unterminated block comments, out-of-range addresses, or words overflowing 64 bits shall return `nil, DecodeError("invalid_mem", ...)`.
- `hex.formatMem(words [, options])` shall format a Cameo `List<integer>` (or 1-based `{integer}` table) into `$readmemh`/`$readmemb` text supporting `radix`, `width` (bit-width zero-padding), `wordsPerLine`, `start` (`@addr` header), and `uppercase`.
- Both `hex.parseMem` and `hex.formatMem` shall be pure string codecs available in all profiles including `Hermetic` and `Sandboxed`.
- **Verification:** `FileIoCodecTests.ParseAndFormatMem_HexBinAddressesAndComments`, `FileIoCodecTests.MemRoundTrip_Property`

### `REQ-IO-006` — Verilog Memory File Load/Save (`hex.readmem` / `hex.writemem`)
- `hex.readmem(path [, options])` shall authorize read access, read the file, and parse it via `hex.parseMem`, returning `List<integer>, nil` or `nil, IoError | DecodeError`.
- `hex.writemem(path, words [, options])` shall format `words` via `hex.formatMem`, authorize write access, and write the file, returning `true, nil` or `nil, IoError`.
- **Verification:** `FileIoCodecTests.ReadWriteMem_FilesAndPolicy`

### `REQ-IO-007` — Profile Isolation & Host File Policy Enforcement
- In `Hermetic`, `Sandboxed`, and `Extended` profiles (where `fs` is absent), `json.load`, `json.save`, `csv.load`, `csv.save`, `hex.load`, `hex.save`, `hex.readmem`, and `hex.writemem` shall **not** be exposed (`nil`), while pure codecs (`json.decode`/`encode`, `csv.decode`/`encode`, `hex.decode`/`encode`, `hex.parseMem`/`formatMem`) remain available and frozen in `Hermetic` mode.
- In `All` profile with a restrictive `FilePolicy`, every file-touching helper shall reject unauthorized reads/writes with `nil, IoError(PermissionDenied)`.
- **Verification:** `FileIoCodecTests.ProfileIsolation_HermeticAndSandboxed`, `FileIoCodecTests.FilePolicyEnforcement_AllHelpers`
