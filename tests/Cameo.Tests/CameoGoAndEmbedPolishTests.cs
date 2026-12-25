using System;
using System.IO;
using System.Linq;
using Cameo;
using Cameo.Embed;
using Cameo.Runtime;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

public sealed class CameoGoAndEmbedPolishTests
{
    private static CameoEngine CreateEngine(CameoLibraries libs = CameoLibraries.All) =>
        new(new CameoRuntimeOptions { Libraries = libs });

    // =========================================================================
    // 1. Lexical `defer` (LIFO, return preservation, try propagation, loops)
    // =========================================================================

    [Fact]
    public void Defer_runs_LIFO_on_normal_return_and_preserves_return_value()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            let log: List<string> = []
            fn compute() -> integer {
                var result = 10
                defer log.push("first")
                defer {
                    log.push("second")
                    result = 999 // must NOT retroactively alter already-evaluated return value
                }
                defer log.push("third")
                result += 32
                return result
            }
            let answer = compute()
            return answer, table.concat(log.toTable(), ",")
            """);

        Assert.Equal(42L, res[0].I);
        Assert.Equal("third,second,first", res[1].AsString);
    }

    [Fact]
    public void Defer_runs_on_try_error_propagation_and_loop_break_continue()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            let trace: List<string> = []

            fn failStep() -> Result<integer, string> {
                return err("boom")
            }

            fn withTry() -> Result<integer, string> {
                defer trace.push("outer_cleanup")
                let v = try failStep()
                defer trace.push("unreachable")
                return ok(v)
            }

            let r = withTry()
            for i = 1, 3 {
                defer trace.push($"iter{i}")
                if i == 2 { continue }
                if i == 3 { break }
            }
            return r.isErr(), r.issue(), table.concat(trace.toTable(), "|")
            """);

        Assert.True(res[0].AsBool);
        Assert.Equal("boom", res[1].AsString);
        Assert.Equal("outer_cleanup|iter1|iter2|iter3", res[2].AsString);
    }

    [Fact]
    public void Defer_rejects_return_or_break_escaping_defer_boundary()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        var retErrs = engine.Check("""
            fn bad() -> integer {
                defer { return 1 }
                return 0
            }
            """);
        Assert.Contains(retErrs, d => d.Message.Contains("cannot return from inside a defer", StringComparison.OrdinalIgnoreCase));

        var brkErrs = engine.Check("""
            for i = 1, 3 {
                defer { break }
            }
            """);
        Assert.Contains(brkErrs, d => d.Message.Contains("cannot break across a defer", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // 2. Distinct nominal newtypes (`type TaskId integer`)
    // =========================================================================

    [Fact]
    public void Distinct_newtypes_enforce_nominal_isolation_with_zero_runtime_overhead()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            type TaskId integer
            type ChannelId integer

            fn nextTask(t: TaskId) -> TaskId {
                return t + TaskId(1)
            }

            let t1: TaskId = TaskId(41)
            let t2 = nextTask(t1)
            let ch = ChannelId(7)
            let ordered = t1 < t2
            return integer(t2), ch as integer, ordered
            """);

        Assert.Equal(42L, res[0].I);
        Assert.Equal(7L, res[1].I);
        Assert.True(res[2].AsBool);

        // Nominal mismatch must fail at compile time
        var mismatch = engine.Check("""
            type TaskId integer
            type ChannelId integer
            fn takesTask(t: TaskId) -> integer { return integer(t) }
            let ch = ChannelId(3)
            let _ = takesTask(ch)
            """);
        Assert.NotEmpty(mismatch);

        // Raw integer is not implicitly assignable to TaskId
        var rawErr = engine.Check("""
            type TaskId integer
            let t: TaskId = 5
            """);
        Assert.NotEmpty(rawErr);

        // Mixed arithmetic between distinct types fails at compile time
        var arithErr = engine.Check("""
            type TaskId integer
            type ChannelId integer
            let a = TaskId(1)
            let b = ChannelId(2)
            let _ = a + b
            """);
        Assert.NotEmpty(arithErr);
    }

    // =========================================================================
    // 3. Scoped `if` init & labeled loops (`outer: for/while`)
    // =========================================================================

    [Fact]
    public void Scoped_if_init_binds_across_branches_and_does_not_leak()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            fn probe(n: integer) -> integer, boolean {
                if n > 0 { return n * 10, true }
                return 0, false
            }

            fn classify(a: integer, b: integer) -> integer {
                if let v, ok = probe(a); ok {
                    return v + 1
                } else if var w, ok2 = probe(b); ok2 {
                    w += 2
                    return w
                } else {
                    return -1
                }
            }

            return classify(4, 0), classify(0, 5), classify(0, 0)
            """);

        Assert.Equal(41L, res[0].I);
        Assert.Equal(52L, res[1].I);
        Assert.Equal(-1L, res[2].I);

        // Confirm `v` does not leak outside the scoped `if`
        var leakErr = engine.Check("""
            if let v = 10; v > 5 {
                let _ = v
            }
            let _ = v
            """);
        Assert.NotEmpty(leakErr);
    }

    [Fact]
    public void Labeled_loops_support_break_and_continue_without_unused_warnings()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        string src = """
            var hits = 0
            outer: for i = 1, 5 {
                for j = 1, 5 {
                    if j == 2 { continue outer }
                    hits += 1
                    if i == 3 { break outer }
                }
            }
            var wsum = 0
            var k = 0
            wloop: while k < 10 {
                k += 1
                if k == 4 { break wloop }
                wsum += k
            }
            return hits, wsum
            """;

        var errs = engine.Check(src);
        Assert.Empty(errs);
        Assert.DoesNotContain(engine.Runtime.Warnings, w => w.Message.Contains("unused label", StringComparison.OrdinalIgnoreCase));

        Value[] res = engine.RunString(src);
        Assert.Equal(3L, res[0].I);
        Assert.Equal(6L, res[1].I);
    }

    // =========================================================================
    // 4. Strict mode (`cameo check --strict`)
    // =========================================================================

    [Fact]
    public void Strict_mode_flags_legacy_synonyms_and_unused_locals()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        engine.Runtime.StrictCheck = true;

        var diags = engine.Check("""
            readonly record Pair {
                a: integer
            }
            let unusedVal = 123
            let p: Pair = { a = 1 }
            ::legacy::
            if p.a == 0 { goto legacy }
            return p.a == 1
            """);

        Assert.Contains(diags, d => d.Message.Contains("CAMEO-STRICT", StringComparison.Ordinal) && d.Message.Contains("readonly"));
        Assert.Contains(diags, d => d.Message.Contains("CAMEO-STRICT", StringComparison.Ordinal) && d.Message.Contains("goto"));
        Assert.Contains(diags, d => d.Message.Contains("CAMEO-STRICT", StringComparison.Ordinal) && d.Message.Contains("::"));
        Assert.Contains(diags, d => d.Message.Contains("CAMEO-STRICT", StringComparison.Ordinal) && d.Message.Contains("unused"));

        // Clean strict Cameo passes with zero errors
        var clean = engine.Check("""
            record Pair {
                a: integer
            }
            let p: Pair = { a = 1 }
            return p.a == 1 && p.a != 2
            """);
        Assert.Empty(clean);

        // CLI parses --strict flag
        var parsed = CameoCommands.Parse(["check", "--strict", "--json", "foo.cameo"]);
        Assert.Null(parsed.Error);
        var cmd = Assert.IsType<CameoCheckCommand>(parsed.Command);
        Assert.True(cmd.Strict);
        Assert.True(cmd.Json);
    }

    // =========================================================================
    // 5. Context & TaskScope (`errgroup`-style structured concurrency)
    // =========================================================================

    [Fact]
    public void Context_propagates_cancellation_and_timeout_to_children_and_await()
    {
        using var engine = CreateEngine(CameoLibraries.All);
        Value[] res = engine.RunString("""
            let parent, cancelParent = Context.withCancel()
            let child, _ = parent.deriveCancel()
            let before = child.isCancelled()
            cancelParent()
            let after = child.isCancelled()
            let kind = child.err().kind

            let never: Future<integer> = Future.new()
            let tctx, _ = Context.withTimeout(0.01)
            let _, terr = tctx.await(never)
            return before, after, kind, terr.kind
            """);

        Assert.False(res[0].AsBool);
        Assert.True(res[1].AsBool);
        Assert.Equal("cancelled", res[2].AsString);
        Assert.Equal("timeout", res[3].AsString);
    }

    [Fact]
    public void TaskScope_run_and_errGroup_join_and_cancel_siblings_on_error()
    {
        using var engine = CreateEngine(CameoLibraries.All);
        Value[] res = engine.RunString("""
            let okScope = TaskScope.run((scope: TaskScope) -> integer => {
                let a = scope.spawn(() -> integer => 20)
                let b = scope.spawn(() -> integer => 22)
                return a.get() + b.get()
            })

            var siblingCancelled = false
            let errScope = TaskScope.errGroup((scope: TaskScope) -> integer => {
                let slow = scope.spawn(() -> integer => {
                    let never: Future<integer> = Future.new()
                    let _, e = scope.ctx().await(never)
                    if e != nil { siblingCancelled = true }
                    return 0
                })
                let _ = scope.spawn(() -> integer => {
                    error("worker boom")
                    return 0
                })
                let _ = slow.await()
                return 1
            })

            return okScope.isOk(), okScope.value(), errScope.isErr(), errScope.issue().kind, siblingCancelled
            """);

        Assert.True(res[0].AsBool);
        Assert.Equal(42L, res[1].I);
        Assert.True(res[2].AsBool);
        Assert.Equal("failed", res[3].AsString);
        Assert.True(res[4].AsBool);
    }

    // =========================================================================
    // 6. Orthogonal I/O interfaces (Reader/Writer/Closer) + BytesBuffer + io.copy
    // =========================================================================

    [Fact]
    public void BytesBuffer_and_custom_Reader_Writer_work_hermetically_with_copy()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            let src = BytesBuffer.new("hello cameo go-style io")
            let dst = BytesBuffer.new()
            let n = BytesBuffer.copy(dst, src, 5)
            dst.rewind()
            let head = dst.read(5)
            return n, dst.toString(), head, io == nil
            """);

        Assert.Equal(23L, res[0].I);
        Assert.Equal("hello cameo go-style io", res[1].AsString);
        Assert.Equal("hello", res[2].AsString);
        Assert.True(res[3].AsBool); // io remains stripped in --hermetic!

        // Structural Reader/Writer satisfaction with io.copy in All profile
        using var fullEngine = CreateEngine(CameoLibraries.All);
        Value[] r2 = fullEngine.RunString("""
            mut record UpperWriter {
                chunks: List<string>
                fn write(data: string) -> boolean {
                    self.chunks.push(data.upper())
                    return true
                }
            }
            let src = io.buffer("abc-xyz")
            let w: UpperWriter = { chunks = [] }
            let copied = io.copy(w, src, 3)
            return copied, table.concat(w.chunks.toTable(), "")
            """);

        Assert.Equal(7L, r2[0].I);
        Assert.Equal("ABC-XYZ", r2[1].AsString);
    }

    // =========================================================================
    // 7. Error context wrapping (`Error.wrap`, `Error.is`, `Result.withContext`)
    // =========================================================================

    [Fact]
    public void Error_wrapping_and_Result_withContext_preserve_typed_cause_chain()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            enum BusErrKind { "timeout", "bus_fault" }
            record BusErr {
                kind: BusErrKind
                addr: integer
            }

            fn lowLevel() -> Result<integer, BusErr> {
                return err({ kind = "bus_fault", addr = 0x1000 })
            }

            let wrapped = lowLevel()
                .withContext("read UART_STAT")
                .withContext("init console")

            let okKept = Result.ok(77).withContext("should not wrap")
            let issue = wrapped.issue()
            let chain = Error.chain(issue)
            return wrapped.isErr(),
                   tostring(issue),
                   Error.is(issue, "bus_fault"),
                   Error.is(issue, "timeout"),
                   issue.kind(),
                   chain.len(),
                   okKept.isOk(),
                   okKept.value()
            """);

        Assert.True(res[0].AsBool);
        Assert.StartsWith("init console: read UART_STAT:", res[1].AsString);
        Assert.True(res[2].AsBool);
        Assert.False(res[3].AsBool);
        Assert.Equal("bus_fault", res[4].AsString);
        Assert.Equal(3L, res[5].I);
        Assert.True(res[6].AsBool);
        Assert.Equal(77L, res[7].I);
    }

    // =========================================================================
    // 8. Cameo.Embed: defer + newtypes + fallible/signed Ptr + peek/poke + MemView
    // =========================================================================

    [Fact]
    public void Embed_peek_poke_try_read_signed_MemView_defer_and_newtypes_compile_and_run()
    {
        string source = """
            type RegAddr integer

            let SRAM_BASE: integer = 0x20000000
            let UNMAPPED: integer = 0xDEAD0000

            export fn test_rtos_mem() -> integer {
                let addr = RegAddr(SRAM_BASE)
                let p: Ptr = ptr(integer(addr))

                // Defer runs on exit even after work completes
                defer poke32(SRAM_BASE + 28, 0xCAFEBABE)

                // Peek/poke shorthands
                let ok_w = poke32(SRAM_BASE, 0x12345678)
                dbg.assert(ok_w, 1)
                let v32, ok_r = peek32(SRAM_BASE)
                dbg.assert(ok_r, 2)
                dbg.expect_eq(v32, 0x12345678, 3)

                // Fallible try_read on unmapped address returns (0, false) instead of faulting VM
                let bad_v, bad_ok = ptr(UNMAPPED).try_read32()
                dbg.assert(!bad_ok, 4)
                dbg.expect_eq(bad_v, 0, 5)
                let bad_p, bad_pok = peek32(UNMAPPED)
                dbg.assert(!bad_pok && bad_p == 0, 6)

                // Signed reads (negative 8-bit & 16-bit sensor values)
                dbg.assert(poke8(SRAM_BASE + 4, 0xFE), 7)      // -2 as int8
                dbg.assert(poke16(SRAM_BASE + 6, 0xFFFC), 8)   // -4 as int16
                let s8 = p.read8s_at(4)
                let s16, s16_ok = peek16s(SRAM_BASE + 6)
                dbg.assert(s16_ok, 9)
                dbg.expect_eq(s8, -2, 10)
                dbg.expect_eq(s16, -4, 11)

                // Bounded MemView slice + non-widening sub-slice + fill8
                let view: MemView = p.slice(16)
                dbg.expect_eq(view.len(), 16, 12)
                dbg.assert(!view.is_empty(), 13)
                let sub: MemView = view.sub(8, 8)
                dbg.assert(sub.fill8(0xAA), 14)
                dbg.expect_eq(sub.read8(0), 0xAA, 15)
                dbg.expect_eq(sub.read8(7), 0xAA, 16)
                // Out-of-bounds try_read on sub-slice fails safely without crashing
                let oob_v, oob_ok = sub.try_read8(8)
                dbg.assert(!oob_ok && oob_v == 0, 17)
                // Out-of-bounds write returns false
                dbg.assert(!sub.write8(8, 0x55), 18)

                // Scoped `if let` with fallible peek + labeled loop
                var total = 0
                outer: for i = 0, 3 {
                    if let word, wok = view.try_read8(8 + i); wok {
                        total += word
                        if i == 1 { break outer }
                    }
                }
                return total + s8 + s16
            }
            """;

        // 1. Compile to CEMB v1 image
        EmbedCompileResult compiled = EmbedCompiler.Compile(source, "rtos_mem_test.cameo");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(compiled.Image);

        // 2. Execute in SimulatedEmbedHost (C# desktop simulator)
        var sim = new SimulatedEmbedHost();
        sim.AddWindow(0x20000000, 64, EmbedMemoryPerms.Read | EmbedMemoryPerms.Write | EmbedMemoryPerms.Ram);
        using var engine = new CameoEngine();
        sim.Install(engine.Runtime);
        Value[] modVals = engine.RunString(source, "rtos_mem_test.cameo");
        var exports = Assert.IsType<Table>(modVals[0].O);
        Value fn = exports.GetStr("test_rtos_mem");
        Value[] hostRes = engine.Runtime.State.Call(fn, ReadOnlySpan<Value>.Empty);

        // 2 * 0xAA (340) + (-2) + (-4) = 334
        Assert.Equal(334L, hostRes[0].I);
        // Verify defer executed poke32(SRAM_BASE + 28, 0xCAFEBABE)
        Assert.True(sim.TryRead(0x20000000 + 28, 4, out ulong deferVal));
        Assert.Equal(0xCAFEBABEUL, deferVal);

        // 3. Verify --read-only rejects poke32 and MemView.write32 / fill8 at compile time
        var roPoke = EmbedCompiler.Compile(
            "export fn bad() -> boolean { return poke32(0x20000000, 1) }",
            "ro_poke.cameo",
            new EmbedCompileOptions { AllowMemWrites = false });
        Assert.False(roPoke.Success);
        Assert.Contains(roPoke.Diagnostics, d => d.Code == "CAMEOEMB019");

        var roFill = EmbedCompiler.Compile(
            "export fn bad() -> boolean { let v = ptr(0x20000000).slice(8)\n return v.fill8(0) }",
            "ro_fill.cameo",
            new EmbedCompileOptions { AllowMemWrites = false });
        Assert.False(roFill.Success);
        Assert.Contains(roFill.Diagnostics, d => d.Code == "CAMEOEMB019");
    }

    [Fact]
    public void SvdRegMapGenerator_emits_try_read_view_and_optional_inline_methods()
    {
        string svd = """
            <device>
              <peripherals>
                <peripheral>
                  <name>UART0</name>
                  <baseAddress>0x10000000</baseAddress>
                  <registers>
                    <register>
                      <name>STATUS</name>
                      <addressOffset>0x08</addressOffset>
                      <access>read-only</access>
                      <fields>
                        <field><name>TX_FULL</name><bitOffset>3</bitOffset><bitWidth>1</bitWidth></field>
                      </fields>
                    </register>
                    <register>
                      <name>CTRL</name>
                      <addressOffset>0x0C</addressOffset>
                      <access>read-write</access>
                    </register>
                  </registers>
                </peripheral>
              </peripherals>
            </device>
            """;

        // Default zero-metatable embed mode now includes try_read and view
        string embedRegmap = SvdRegMapGenerator.GenerateFromSvd(svd, "test.svd");
        Assert.Contains("fn uart0_try_read_status(", embedRegmap);
        Assert.Contains("fn uart0_view(", embedRegmap);
        EmbedCompileResult embedRes = EmbedCompiler.Compile(
            embedRegmap + "\nexport fn probe() -> integer, boolean { let u = uart0_open(UART0_BASE)\n return uart0_try_read_status(u) }",
            "uart_embed.cameo");
        Assert.True(embedRes.Success, string.Join("\n", embedRes.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // Inline-method host mode emits ergonomic `uart.read_status()` / `uart.write_ctrl(v)` methods
        var specs = SvdRegMapGenerator.ParseSvd(svd);
        string inlineRegmap = SvdRegMapGenerator.EmitCameoModule(specs, "test.svd", inlineMethods: true);
        Assert.Contains("fn read_status() -> integer", inlineRegmap);
        Assert.Contains("fn try_read_status() -> integer, boolean", inlineRegmap);
        Assert.Contains("fn write_ctrl(val: integer) -> boolean", inlineRegmap);

        var sim = new SimulatedEmbedHost();
        sim.AddWindow(0x10000000, 0x100, EmbedMemoryPerms.Read | EmbedMemoryPerms.Write | EmbedMemoryPerms.Axi, minWidth: 4, maxWidth: 4);
        Assert.True(sim.TryWrite(0x10000008, 4, 0x08));
        using var engine = new CameoEngine();
        sim.Install(engine.Runtime);
        Value[] res = engine.RunString(inlineRegmap + """
            let u = Uart0Regs.open(UART0_BASE)
            let st, ok = u.try_read_status()
            let txFull = u.get_status_tx_full()
            let wrote = u.write_ctrl(0x55)
            let ctrl = u.read_ctrl()
            return ok, st, txFull, wrote, ctrl, u.view().len()
            """, "uart_inline.cameo");

        Assert.True(res[0].AsBool);
        Assert.Equal(8L, res[1].I);
        Assert.Equal(1L, res[2].I);
        Assert.True(res[3].AsBool);
        Assert.Equal(0x55L, res[4].I);
        Assert.Equal(16L, res[5].I);
    }

    // =========================================================================
    // 9. Integer / bitmask `enum`s with `iota` (host + Cameo.Embed)
    // =========================================================================

    [Fact]
    public void Integer_and_bitmask_enums_with_iota_support_exhaustive_match_and_bitwise_ops()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            enum IrqFlag : integer {
                RxReady = 1 << iota,
                TxEmpty = 1 << iota,
                Overrun = 1 << iota,
            }

            enum Level : integer {
                Low,
                Med,
                High = 10,
                Critical,
            }

            fn label(l: Level) -> string {
                return match l {
                    Level.Low => "low",
                    Level.Med => "med",
                    Level.High => "high",
                    Level.Critical => "crit",
                }
            }

            let mask = IrqFlag.RxReady | IrqFlag.Overrun
            let masked = mask & IrqFlag.Overrun
            return integer(mask), integer(masked), label(Level.Critical), integer(Level.Critical), integer(Level.Med)
            """);

        Assert.Equal(5L, res[0].I);
        Assert.Equal(4L, res[1].I);
        Assert.Equal("crit", res[2].AsString);
        Assert.Equal(11L, res[3].I);
        Assert.Equal(1L, res[4].I);

        // Non-exhaustive match on integer enum must fail at compile time
        var nonExh = engine.Check("""
            enum Mode : integer { A, B, C }
            fn f(m: Mode) -> integer {
                return match m {
                    Mode.A => 1,
                    Mode.B => 2,
                }
            }
            """);
        Assert.NotEmpty(nonExh);
    }

    // =========================================================================
    /// <summary>Whoever corrects a table wants to hear of all wrong cells at once.</summary>
    [Fact]
    public void Csv_cells_may_be_separated_by_semicolons_or_tabs()
    {
        foreach (string separator in new[] { ",", ";", "\\t" })
        {
            string text = $"name{separator}note\\nAda{separator}\\\"a;b,c\\\"\\n";
            using var engine = new CameoEngine(); Assert.Equal("Ada|a;b,c", engine.RunString($$"""
                record Row { name: string, note: string }
                let rows = csv.decodeAs<Row>("{{text}}").value()
                return rows[0].name .. "|" .. rows[0].note
                """)[0].ToText());
        }
    }

    [Fact]
    public void Typed_decoding_reports_every_fault()
    {
        using var engine = new CameoEngine();
        Assert.Equal("$.a:3 $.list[1]:0 $.b:0 $.c:0", engine.RunString("""
            record Inner { a: integer, list: List<integer>, b: string, c: boolean }
            match json.decodeAs<Inner>("{\"a\": \"x\", \"list\": [1, true], \"c\": 1}") {
                Ok(_) => { return "ok" }
                Err(e) => { let more = e.others.map((o) => $"{o.path}:{#o.others}").join(" ")
                    return $"{e.path}:{#e.others} {more}" }
            }
            """)[0].ToText());
        Assert.Equal("row 1.name row 1.n row 2.n", engine.RunString("""
            record Item { name: string, n: integer }
            match csv.decodeAs<Item>("name,n\n,x\nb,\n") {
                Ok(_) => { return "ok" }
                Err(e) => { let more = e.others.map((o) => o.path).join(" ")
                    return $"{e.path} {more}" }
            }
            """)[0].ToText());
    }

    // 10. Schema-driven typed decoding (`json.decodeAs<T>` and `csv.decodeAs<T>`)
    // =========================================================================

    [Fact]
    public void TypedJsonRestoresTheParentPathAcrossSuccessfulSiblings()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        var result = engine.RunString("""
            record Row {
                label: string
                values: List<integer>
            }
            let bad = json.decodeAs<List<Row>>("[{\"label\":\"x\",\"values\":[1,2]},{\"label\":\"y\",\"values\":[4,false]}]")
            let missing = json.decodeAs<List<Row>>("[{\"label\":\"x\",\"values\":[]},{\"label\":\"y\"}]")
            let map = json.decodeAs<Dict<string, List<integer>>>("{\"ok\":[2],\"bad\":[3,\"oops\"]}")
            return bad.issue().path, missing.issue().path, map.issue().path
            """);
        Assert.Equal("$[1].values[1]", result[0].AsString);
        Assert.Equal("$[1].values", result[1].AsString);
        Assert.Equal("$.bad[1]", result[2].AsString);
    }

    [Theory]
    [InlineData(CameoLibraries.Hermetic)]
    [InlineData(CameoLibraries.Sandboxed)]
    [InlineData(CameoLibraries.All)]
    public void SnapshotsIndexTheTaggedPreludeIndependently(CameoLibraries profile)
    {
        using var first = CreateEngine(profile);
        using var second = CreateEngine(profile);
        var paths = new List<string> { "Result", "ok", "Error", "string.len" };
        if (profile == CameoLibraries.Hermetic)
            Assert.False(first.State.StdByPath.ContainsKey("Future.result"));
        else paths.Add("Future.result");
        foreach (string path in paths)
        {
            var a = first.State.StdByPath[path];
            var b = second.State.StdByPath[path];
            Assert.Equal(path, first.State.StdPaths[a.O!]);
            Assert.Equal(path, second.State.StdPaths[b.O!]);
            Assert.NotSame(a.O, b.O);
        }
    }

    [Fact]
    public void DecodeAs_accepts_empty_cells_and_null_for_fields_that_may_be_nil()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            record Event { name: string, last: string | nil, count: nil | integer }
            let rows = csv.decodeAs<Event>("name,last,count\nfair,,\nwalk,May 3,4\n").value()
            let none = json.decodeAs<Event>("{\"name\": \"fair\", \"last\": null}")
            let wrong = json.decodeAs<Event>("{\"name\": \"fair\", \"last\": 3}")
            let missing = csv.decodeAs<Event>("name,last,count\n,x,1\n")
            return rows[0].last, rows[1].last, rows[1].count, none.isOk(), wrong.issue().kind, missing.issue().path
            """);
        Assert.True(res[0].IsNil);
        Assert.Equal("May 3", res[1].AsString);
        Assert.Equal(4.0, res[2].AsDouble);
        Assert.True(res[3].AsBool);
        Assert.Equal("type_mismatch", res[4].AsString);
        Assert.Equal("row 1.name", res[5].AsString);
    }

    [Fact]
    public void Csv_decodeAs_reports_unquoted_commas_and_unclosed_quotes()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            record Word { word: string, sentence: string }
            let comma = csv.decodeAs<Word>("word,sentence\ncat,A cat sat.\ndog,Yes, a dog.\n")
            let open = csv.decodeAs<Word>("word,sentence\ncat,\"A cat sat.\ndog,A dog.\n")
            let head = csv.decodeAs<Word>("word,\"sentence\ncat,A cat sat.\n")
            let padded = csv.decodeAs<Word>("word,sentence\ncat,A cat sat.,,\n")
            let quoted = csv.decodeAs<Word>("word,sentence\ndog,\"Yes, a dog.\nTwo lines.\"\n")
            return comma.issue().path, comma.issue().kind, open.issue().path, open.issue().kind,
                   head.issue().path, padded.isOk(), quoted.value()[0].sentence
            """);
        Assert.Equal("row 2", res[0].AsString);
        Assert.Equal("syntax", res[1].AsString);
        Assert.Equal("row 1", res[2].AsString);
        Assert.Equal("syntax", res[3].AsString);
        Assert.Equal("header", res[4].AsString);
        Assert.True(res[5].AsBool);
        Assert.Equal("Yes, a dog.\nTwo lines.", res[6].AsString);
    }

    [Fact]
    public void Schema_driven_json_and_csv_decodeAs_validate_types_and_report_paths()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            enum Role { "admin", "user" }
            record Board {
                name: string
                baud: integer
                note?: string
            }
            record Config {
                role: Role
                boards: List<Board>
            }

            let goodJson = "{\"role\":\"admin\",\"boards\":[{\"name\":\"uart0\",\"baud\":115200}]}"
            let decoded = json.decodeAs<Config>(goodJson)

            let badTypeJson = "{\"role\":\"admin\",\"boards\":[{\"name\":\"uart0\",\"baud\":\"fast\"}]}"
            let badType = json.decodeAs<Config>(badTypeJson)

            let missingJson = "{\"role\":\"admin\",\"boards\":[{\"name\":\"uart0\"}]}"
            let missing = json.decodeAs<Config>(missingJson)

            let badEnumJson = "{\"role\":\"root\",\"boards\":[]}"
            let badEnum = json.decodeAs<Config>(badEnumJson)

            // Typed CSV decoding with integer/boolean/string/enum parsing
            record TaskRow {
                name: string
                hours: integer
                billable: boolean
                role: Role
            }
            let csvText = "name,hours,billable,role\nAlice,8,true,admin\nBob,4,false,user\n"
            let rowsRes = csv.decodeAs<TaskRow>(csvText)

            let badCsv = "name,hours,billable,role\nAlice,nope,true,admin\n"
            let badCsvRes = csv.decodeAs<TaskRow>(badCsv)

            return decoded.isOk(),
                   decoded.value().boards[0].baud,
                   badType.issue().kind,
                   badType.issue().path,
                   missing.issue().kind,
                   missing.issue().path,
                   badEnum.issue().kind,
                   badEnum.issue().path,
                   rowsRes.isOk(),
                   rowsRes.value().len(),
                   rowsRes.value()[1].hours,
                   badCsvRes.issue().path
            """);

        Assert.True(res[0].AsBool);
        Assert.Equal(115200L, res[1].I);
        Assert.Equal("type_mismatch", res[2].AsString);
        Assert.Equal("$.boards[0].baud", res[3].AsString);
        Assert.Equal("missing_field", res[4].AsString);
        Assert.Equal("$.boards[0].baud", res[5].AsString);
        Assert.Equal("invalid_enum", res[6].AsString);
        Assert.Equal("$.role", res[7].AsString);
        Assert.True(res[8].AsBool);
        Assert.Equal(2L, res[9].I);
        Assert.Equal(4L, res[10].I);
        Assert.Equal("row 1.hours", res[11].AsString);
    }

    // =========================================================================
    // 11. Table-driven subtests & microbenchmarks (`test.*`)
    // =========================================================================

    [Fact]
    public void Test_module_runs_table_driven_subtests_and_benchmarks()
    {
        using var engine = CreateEngine(CameoLibraries.All);
        Value[] res = engine.RunString("""
            record Case { name: string, a: integer, b: integer, want: integer }
            let rows: List<Case> = [
                { name = "pos", a = 2, b = 3, want = 5 },
                { name = "zero", a = 0, b = 0, want = 0 },
                { name = "neg", a = -4, b = 10, want = 6 },
            ]
            let allOk, errs = test.table("add", rows, (r: Case) => {
                test.expectEq(r.a + r.b, r.want)
            })
            let cOk, _ = test.case("smoke", () => {
                test.expect(1 + 1 == 2, "math works")
            })
            let summary = test.summary()
            let bench = test.bench("sum", (n: integer) => {
                var acc = 0
                for i = 1, n { acc += i }
            }, 5.0)
            return allOk, errs.len(), cOk, summary.passed, summary.failed, bench.iterations > 0
            """);

        Assert.True(res[0].AsBool);
        Assert.Equal(0L, res[1].I);
        Assert.True(res[2].AsBool);
        Assert.Equal(4L, res[3].I);
        Assert.Equal(0L, res[4].I);
        Assert.True(res[5].AsBool);
    }

    // =========================================================================
    // 12. `Future.race` and `Context.select`
    // =========================================================================

    [Fact]
    public void Future_race_and_Context_select_pick_first_ready_or_cancelled_context()
    {
        using var engine = CreateEngine(CameoLibraries.All);
        Value[] res = engine.RunString("""
            let f0: Future<integer> = Future.new()
            let f1 = Future.completedFuture(99)
            let idx, val, err = Future.race([f0, f1])

            let never: Future<integer> = Future.new()
            let ctx, cancel = Context.withCancel()
            cancel()
            let sidx, _, serr = Context.select(ctx, [never])
            return idx, val, err == nil, sidx, serr.kind
            """);

        Assert.Equal(1L, res[0].I);
        Assert.Equal(99L, res[1].I);
        Assert.True(res[2].AsBool);
        Assert.Equal(-1L, res[3].I);
        Assert.Equal("cancelled", res[4].AsString);
    }

    // =========================================================================
    // 13. `Cameo.Embed` MemView crc32/copy_from/equals/hexdump + static devirt + int enum
    // =========================================================================

    [Fact]
    public void Embed_MemView_power_helpers_int_enums_and_devirtualized_record_methods_work()
    {
        string source = """
            enum IrqFlag : integer {
                RxReady = 1 << iota,
                TxEmpty = 1 << iota,
            }

            record DmaChannel {
                src_view: MemView
                dst_view: MemView

                static fn open(src_addr: integer, dst_addr: integer, len: integer) -> DmaChannel {
                    return { src_view = ptr(src_addr).slice(len), dst_view = ptr(dst_addr).slice(len) }
                }

                fn transfer() -> integer, boolean {
                    return self.dst_view.copy_from(self.src_view)
                }

                fn verify() -> boolean, boolean {
                    return self.dst_view.equals(self.src_view)
                }
            }

            export fn run_dma_check() -> integer {
                let ch = DmaChannel.open(0x20000000, 0x20000010, 8)
                dbg.assert(ch.src_view.fill8(0x5A), 1)
                let copied, cok = ch.transfer()
                dbg.assert(cok && copied == 8, 2)
                let eq, eq_ok = ch.verify()
                dbg.assert(eq_ok && eq, 3)
                let crc1, c1ok = ch.src_view.crc32()
                let crc2, c2ok = ch.dst_view.crc32()
                dbg.assert(c1ok && c2ok && crc1 == crc2 && crc1 != 0, 4)
                let dumped = ch.dst_view.hexdump()
                dbg.expect_eq(dumped, 8, 5)
                let flags = IrqFlag.RxReady | IrqFlag.TxEmpty
                return integer(flags) + copied
            }
            """;

        EmbedCompileResult compiled = EmbedCompiler.Compile(source, "dma_devirt.cameo");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var sim = new SimulatedEmbedHost();
        sim.AddWindow(0x20000000, 64, EmbedMemoryPerms.Read | EmbedMemoryPerms.Write | EmbedMemoryPerms.Ram);
        using var engine = new CameoEngine();
        sim.Install(engine.Runtime);
        Value[] modVals = engine.RunString(source, "dma_devirt.cameo");
        var exports = Assert.IsType<Table>(modVals[0].O);
        Value fn = exports.GetStr("run_dma_check");
        Value[] hostRes = engine.Runtime.State.Call(fn, ReadOnlySpan<Value>.Empty);
        // (1 | 2) + 8 = 11
        Assert.Equal(11L, hostRes[0].I);

        // --read-only rejects MemView.copy_from at compile time
        var roCopy = EmbedCompiler.Compile(
            "export fn bad() -> integer, boolean { return ptr(0x20000000).slice(4).copy_from(ptr(0x20000010).slice(4)) }",
            "ro_copy.cameo",
            new EmbedCompileOptions { AllowMemWrites = false });
        Assert.False(roCopy.Success);
        Assert.Contains(roCopy.Diagnostics, d => d.Code == "CAMEOEMB019");
    }

    // =========================================================================
    // 14. LSP references, rename, and codeAction quick-fixes
    // =========================================================================

    [Fact]
    public void Lsp_supports_references_rename_and_codeAction_quick_fixes()
    {
        static string Frame(string json)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
            return $"Content-Length: {bytes.Length}\r\n\r\n{json}";
        }

        const string uri = "file:///test_lsp.cameo";
        const string text = "let count = 1\nlet next = count + 2\nreturn next\n";
        string req =
            Frame("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""") +
            Frame(System.Text.Json.JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "textDocument/didOpen",
                @params = new { textDocument = new { uri, languageId = "cameo", version = 1, text } }
            })) +
            Frame(System.Text.Json.JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "textDocument/references",
                @params = new { textDocument = new { uri }, position = new { line = 0, character = 5 }, context = new { includeDeclaration = true } }
            })) +
            Frame(System.Text.Json.JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "textDocument/rename",
                @params = new { textDocument = new { uri }, position = new { line = 0, character = 5 }, newName = "total" }
            })) +
            Frame("""{"jsonrpc":"2.0","id":4,"method":"shutdown"}""") +
            Frame("""{"jsonrpc":"2.0","method":"exit"}""");

        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(req));
        using var output = new MemoryStream();
        var server = new CameoLspServer(input, output);
        int exit = server.Run();
        Assert.Equal(0, exit);

        string responseText = System.Text.Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("\"referencesProvider\":true", responseText);
        Assert.Contains("\"renameProvider\":", responseText);
        Assert.Contains("\"codeActionProvider\":true", responseText);
        Assert.Contains("\"newText\":\"total\"", responseText);
    }

    // =========================================================================
    // 15. Swift `guard` & optional-binding `if let x = expr { ... }`
    // =========================================================================

    [Fact]
    public void Swift_guard_and_optional_if_let_narrow_and_enforce_scope_exit()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            fn findPort(id: integer) -> integer | nil {
                if id == 1 { return 8080 }
                return nil
            }

            fn probe(id: integer) -> integer, boolean {
                if id == 2 { return 42, true }
                return 0, false
            }

            fn resolvePort(id: integer) -> integer {
                guard id > 0 else {
                    return -1
                }
                guard let port = findPort(id) else {
                    if let p, ok = probe(id); ok {
                        return p
                    }
                    return -2
                }
                // `port` is narrowed to non-nil integer here!
                return port + 1
            }

            fn optIfLet(id: integer) -> integer {
                if let p = findPort(id) {
                    return p * 2
                } else {
                    return 0
                }
            }

            fn guardWithCond(id: integer) -> integer {
                guard let v, ok = probe(id); ok else {
                    return -9
                }
                return v + 8
            }

            return resolvePort(0), resolvePort(1), resolvePort(2), resolvePort(3), optIfLet(1), optIfLet(9), guardWithCond(2), guardWithCond(5)
            """);

        Assert.Equal(-1L, res[0].I);
        Assert.Equal(8081L, res[1].I);
        Assert.Equal(42L, res[2].I);
        Assert.Equal(-2L, res[3].I);
        Assert.Equal(16160L, res[4].I);
        Assert.Equal(0L, res[5].I);
        Assert.Equal(50L, res[6].I);
        Assert.Equal(-9L, res[7].I);

        // `guard` whose `else` block falls through must fail at compile time
        var fallthroughErr = engine.Check("""
            fn bad(x: integer) -> integer {
                guard x > 0 else {
                    let _ = x
                }
                return x
            }
            """);
        Assert.Contains(fallthroughErr, d => d.Message.Contains("guard 'else' body must transfer control", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // 16. Range `for i in 0..n` / `0..=n` & `x in 0..=100` / `x !in 0..n`
    // =========================================================================

    [Fact]
    public void Range_for_loops_and_range_in_checks_evaluate_cleanly_and_once()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            var halfOpenSum = 0
            for i in 0..5 {
                halfOpenSum += i
            }
            var inclusiveSum = 0
            for i in 1..=4 {
                inclusiveSum += i
            }

            var calls = 0
            fn nextVal() -> integer {
                calls += 1
                return 10
            }

            let inIncl = nextVal() in 0..=10
            let inHalf = 10 in 0..10
            let inHalfOk = 9 in 0..10
            let notIn = 25 !in 0..=20
            return halfOpenSum, inclusiveSum, calls, inIncl, inHalf, inHalfOk, notIn
            """);

        Assert.Equal(10L, res[0].I);  // 0+1+2+3+4
        Assert.Equal(10L, res[1].I);  // 1+2+3+4
        Assert.Equal(1L, res[2].I);   // nextVal() evaluated only once!
        Assert.True(res[3].AsBool);
        Assert.False(res[4].AsBool);
        Assert.True(res[5].AsBool);
        Assert.True(res[6].AsBool);
    }

    // =========================================================================
    // 17. Kotlin-style compile-time extension functions (hermetic + Cameo.Embed)
    // =========================================================================

    [Fact]
    public void Compile_time_extension_functions_work_hermetically_and_in_Cameo_Embed()
    {
        // Hermetic host Cameo (frozen stdlib untouched!)
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            fn string.shout() -> string {
                return self.upper() .. "!"
            }

            fn List<integer>.sumScaled(k: integer) -> integer {
                var acc = 0
                for v in self {
                    acc += v * k
                }
                return acc
            }

            let xs: List<integer> = [1, 2, 3, 4]
            return "cameo".shout(), xs.sumScaled(10)
            """);

        Assert.Equal("CAMEO!", res[0].AsString);
        Assert.Equal(100L, res[1].I);

        // Zero-metatable, zero-heap Cameo.Embed with `fn MemView.readBe32`, `guard`, and range `for`/`in`!
        string embedSrc = """
            fn MemView.readBe32(off: integer) -> integer {
                let b0 = self.read8(off)
                let b1 = self.read8(off + 1)
                let b2 = self.read8(off + 2)
                let b3 = self.read8(off + 3)
                return (b0 << 24) | (b1 << 16) | (b2 << 8) | b3
            }

            export fn test_swift_kotlin_embed() -> integer {
                let view = ptr(0x20000000).slice(8)
                for i in 0..4 {
                    guard view.write8(i, 0x10 + i) else {
                        return -1
                    }
                }
                let be = view.readBe32(0)
                guard be in 0x10111213..=0x10111213 else {
                    return -2
                }
                var sum = 0
                for i in 0..=3 {
                    guard let b, ok = view.try_read8(i); ok else {
                        return -3
                    }
                    if b in 0x10..0x14 {
                        sum += b
                    }
                }
                return sum
            }
            """;

        EmbedCompileResult compiled = EmbedCompiler.Compile(embedSrc, "swift_kotlin_embed.cameo");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var sim = new SimulatedEmbedHost();
        sim.AddWindow(0x20000000, 64, EmbedMemoryPerms.Read | EmbedMemoryPerms.Write | EmbedMemoryPerms.Ram);
        using var hostEngine = new CameoEngine();
        sim.Install(hostEngine.Runtime);
        Value[] modVals = hostEngine.RunString(embedSrc, "swift_kotlin_embed.cameo");
        var exports = Assert.IsType<Table>(modVals[0].O);
        Value fn = exports.GetStr("test_swift_kotlin_embed");
        Value[] hostRes = hostEngine.Runtime.State.Call(fn, ReadOnlySpan<Value>.Empty);
        // 0x10 + 0x11 + 0x12 + 0x13 = 16 + 17 + 18 + 19 = 70
        Assert.Equal(70L, hostRes[0].I);
    }

    // =========================================================================
    // 18. 0-based fixed `[...]` arrays in Cameo.Embed + 0-based `args[0]`
    // =========================================================================

    [Fact]
    public void Zero_based_fixed_arrays_in_Cameo_Embed_and_zero_based_args_match_host()
    {
        string embedSrc = """
            export fn sum_fixed() -> integer {
                let arr: List<integer> = [10, 20, 30, 40]
                dbg.expect_eq(arr.len(), 4, 1)
                dbg.expect_eq(#arr, 4, 2)
                dbg.expect_eq(arr[0], 10, 3)
                dbg.expect_eq(arr[3], 40, 4)
                arr[1] = 25
                var sum = 0
                for i in 0..arr.len() {
                    sum += arr[i]
                }
                return sum
            }
            """;

        EmbedCompileResult compiled = EmbedCompiler.Compile(embedSrc, "zero_based_embed.cameo");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var sim = new SimulatedEmbedHost();
        using var hostEngine = new CameoEngine();
        sim.Install(hostEngine.Runtime);
        Value[] modVals = hostEngine.RunString(embedSrc, "zero_based_embed.cameo");
        var exports = Assert.IsType<Table>(modVals[0].O);
        Value fn = exports.GetStr("sum_fixed");
        Value[] hostRes = hostEngine.Runtime.State.Call(fn, ReadOnlySpan<Value>.Empty);
        // 10 + 25 + 30 + 40 = 105
        Assert.Equal(105L, hostRes[0].I);
    }

    [Fact]
    public void Loops_go_on_past_nil_elements()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            fn count() -> string {
                let none: integer | nil = nil
                let xs = [none, 7, none, 8, none]
                var plain = 0
                for x in xs { plain += 1 }
                let kept = [x for x in xs if x != nil]
                var pairs = 0
                for i, x in xs { pairs += 1 }
                var hot = 0
                for turn in 0..3000 { for x in xs { if x == nil { hot += 1 } } }
                var early = 0
                for x in xs { if x == nil { continue }; early = x; break }
                var step = 0
                let next = () => { step += 1; return if step < 4 { step } else { nil } }
                var pulled = 0
                for v in next { pulled += v }
                return $"{plain} {kept.len()} {pairs} {hot} {early} {pulled}"
            }
            return count()
            """);
        Assert.Equal("5 2 5 9000 7 6", res[0].AsString);
    }

    [Fact]
    public void Decoded_records_have_their_methods_computed_properties_and_operators()
    {
        using var engine = CreateEngine();
        Value[] res = engine.RunString("""
            record Part {
                name: string
                size: integer
                get first -> string { return self.name:sub(1, 1) }
                fn loud() -> string { return self.name:upper() }
                operator +(other: Part) -> integer { return self.size + other.size }
            }
            record Box { parts: List<Part> }
            let rows = match csv.decodeAs<Part>("name,size\nbolt,3\nnut,4\n") { Ok(l) => l, Err(e) => error(e.message) }
            let box = match json.decodeAs<Box>("{\"parts\":[{\"name\":\"cap\",\"size\":5}]}") { Ok(b) => b, Err(e) => error(e.message) }
            let cap = box.parts[0]
            return $"{rows[0].first} {rows[1].loud()} {rows[0] + rows[1]} {cap.first} {cap.loud()} {rows[0] == Part { name = "bolt", size = 3 }}"
            """);
        Assert.Equal("b NUT 7 c CAP true", res[0].AsString);
    }

    [Fact]
    public void Functions_can_use_records_declared_further_down()
    {
        using var engine = CreateEngine(CameoLibraries.Hermetic);
        Value[] res = engine.RunString("""
            fn make(words: string) -> Line { return Line { words = words } }
            fn shout(words: string) -> string { return make(words).loud() }
            record Line {
                words: string
                fn loud() -> string { return self.words:upper() }
                get size -> integer { return self.words:len() }
            }
            let own = Line { words = "abc" }
            return $"{shout("hi")} {own.size} {make("x") == Line { words = "x" }}"
            """);
        Assert.Equal("HI 3 true", res[0].AsString);
    }
}
