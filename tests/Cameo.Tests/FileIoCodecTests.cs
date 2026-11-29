using Cameo;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using CsCheck;
using Xunit;

namespace Cameo.Tests;

/// <summary>
/// Verifies structured file load/save (binary, JSON, CSV, hex) and Verilog $readmemh/$readmemb
/// codecs and file I/O (REQ-IO-001 through REQ-IO-007).
/// </summary>
public sealed class FileIoCodecTests
{
    private static string MakeTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cameo-fileio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void BinaryFileRoundTrip_AndPolicy()
    {
        string dir = MakeTempDir();
        try
        {
            string binPath = Path.Combine(dir, "sample.bin").Replace('\\', '/');
            using var engine = new CameoEngine();
            var values = engine.RunString($$"""
                let payload = "\x00\x01\x7f\x80\xff\x00cameo"
                let ok, werr = fs.write("{{binPath}}", payload)
                let loaded, rerr = fs.read("{{binPath}}")
                return ok, werr == nil, rerr == nil, loaded == payload, #loaded
                """);
            Assert.True(values[0].IsTruthy);
            Assert.True(values[1].IsTruthy);
            Assert.True(values[2].IsTruthy);
            Assert.True(values[3].IsTruthy);
            Assert.Equal(11, values[4].I);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void JsonLoadSave_RoundTripAndErrors()
    {
        string dir = MakeTempDir();
        try
        {
            string jsonPath = Path.Combine(dir, "config.json").Replace('\\', '/');
            string badPath = Path.Combine(dir, "never-created.json").Replace('\\', '/');
            string invalidPath = Path.Combine(dir, "broken.json").Replace('\\', '/');
            string missingPath = Path.Combine(dir, "does-not-exist.json").Replace('\\', '/');
            File.WriteAllText(invalidPath, "{ bad json");

            using var engine = new CameoEngine();
            var values = engine.RunString($$"""
                let data = #{ "name": "cameo", "ports": [80, 443], "enabled": true }
                let ok, serr = json.save("{{jsonPath}}", data, { indent = 2, sortKeys = true })
                let loaded, lerr = json.load("{{jsonPath}}")
                let cycle: {string: any} = {}
                cycle.self = cycle
                let badOk, badErr = json.save("{{badPath}}", cycle)
                let broken, brokenErr = json.load("{{invalidPath}}")
                let missing, missErr = json.load("{{missingPath}}")
                return ok, serr == nil, lerr == nil,
                    loaded.name, loaded.ports[1], loaded.ports[2], loaded.enabled,
                    badOk == nil, badErr.kind, fs.exists("{{badPath}}"),
                    broken == nil, brokenErr.kind,
                    missing == nil, missErr.kind
                """);
            Assert.True(values[0].IsTruthy);
            Assert.True(values[1].IsTruthy);
            Assert.True(values[2].IsTruthy);
            Assert.Equal("cameo", values[3].AsString);
            Assert.Equal(80, values[4].I);
            Assert.Equal(443, values[5].I);
            Assert.True(values[6].IsTruthy);
            Assert.True(values[7].IsTruthy);
            Assert.Equal("cycle", values[8].AsString);
            Assert.False(values[9].IsTruthy);
            Assert.True(values[10].IsTruthy);
            Assert.Equal("syntax", values[11].AsString);
            Assert.True(values[12].IsTruthy);
            Assert.Equal("not_found", values[13].AsString);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CsvLoadSave_RoundTripAndCameoLists()
    {
        string dir = MakeTempDir();
        try
        {
            string csvPath = Path.Combine(dir, "bom.csv").Replace('\\', '/');
            string tsvPath = Path.Combine(dir, "noheader.tsv").Replace('\\', '/');
            using var engine = new CameoEngine();
            var values = engine.RunString($$"""
                let rows: List<any> = [
                    #{ "part": "R1", "value": "10k, 1%", "qty": 4 },
                    #{ "part": "C1", "value": "100nF", "qty": 2 },
                ]
                let ok, serr = csv.save("{{csvPath}}", rows, { columns = ["part", "value", "qty"] })
                let loaded, lerr = csv.load("{{csvPath}}")

                let rawRows: List<any> = [
                    ["alpha", "1"],
                    ["beta", "2"],
                ]
                let ok2, serr2 = csv.save("{{tsvPath}}", rawRows, { header = false, separator = "\t" })
                let loaded2, lerr2 = csv.load("{{tsvPath}}", { header = false, separator = "\t" })
                let rawLoaded = loaded2 as { {string} }

                return ok, serr == nil, lerr == nil,
                    #loaded, loaded[1].part, loaded[1].value, loaded[2].qty,
                    ok2, serr2 == nil, lerr2 == nil,
                    #rawLoaded, rawLoaded[1][1], rawLoaded[2][2]
                """);
            Assert.True(values[0].IsTruthy);
            Assert.True(values[1].IsTruthy);
            Assert.True(values[2].IsTruthy);
            Assert.Equal(2, values[3].I);
            Assert.Equal("R1", values[4].AsString);
            Assert.Equal("10k, 1%", values[5].AsString);
            Assert.Equal("2", values[6].AsString);
            Assert.True(values[7].IsTruthy);
            Assert.True(values[8].IsTruthy);
            Assert.True(values[9].IsTruthy);
            Assert.Equal(2, values[10].I);
            Assert.Equal("alpha", values[11].AsString);
            Assert.Equal("2", values[12].AsString);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void HexLoadSave_WhitespaceCommentsAndFormatting()
    {
        string dir = MakeTempDir();
        try
        {
            string hexPath = Path.Combine(dir, "firmware.hex").Replace('\\', '/');
            string annotatedPath = Path.Combine(dir, "annotated.hex").Replace('\\', '/');
            string oddPath = Path.Combine(dir, "odd.hex").Replace('\\', '/');
            File.WriteAllText(annotatedPath, "# header comment\nDE AD // inline comment\nbe ef 00 ff\n");
            File.WriteAllText(oddPath, "abc");

            using var engine = new CameoEngine();
            var values = engine.RunString($$"""
                let raw = "\xde\xad\xbe\xef\x00\xff"
                let ok, serr = hex.save("{{hexPath}}", raw, { bytesPerLine = 4, uppercase = true, separator = " " })
                let text = unwrap(fs.read("{{hexPath}}"))
                let loaded, lerr = hex.load("{{hexPath}}")
                let ann, aerr = hex.load("{{annotatedPath}}")
                let bad, berr = hex.load("{{oddPath}}")
                return ok, serr == nil, text, lerr == nil, loaded == raw,
                    aerr == nil, ann == raw,
                    bad == nil, berr.kind
                """);
            Assert.True(values[0].IsTruthy);
            Assert.True(values[1].IsTruthy);
            Assert.Equal("DE AD BE EF\n00 FF\n", values[2].AsString);
            Assert.True(values[3].IsTruthy);
            Assert.True(values[4].IsTruthy);
            Assert.True(values[5].IsTruthy);
            Assert.True(values[6].IsTruthy);
            Assert.True(values[7].IsTruthy);
            Assert.Equal("invalid_hex", values[8].AsString);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ParseAndFormatMem_HexBinAddressesAndComments()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString(""""
            let src = """
            // Boot ROM image
            dead_beef 0x1234_5678 /* inline block
            comment */
            @04
            cafe_babe
            """
            let words, err = hex.parseMem(src, { length = 6, fill = 0xff })
            let binWords, berr = hex.parseMem("1010_0101 // byte 0\n@02\n0b1111_0000", { radix = "bin", length = 4 })
            let formatted = hex.formatMem([0xdeadbeef, 0x12, 0x34], { width = 32, wordsPerLine = 2, uppercase = true })
            let binFmt = hex.formatMem([0xa5, 0x0f], { radix = "bin", width = 8 })
            let bad1, e1 = hex.parseMem("/* unterminated")
            let bad2, e2 = hex.parseMem("deadbeef", { length = 0 })
            let bad3, e3 = hex.parseMem("102", { radix = "bin" })
            return err == nil, words.len(), words[0], words[1], words[2], words[4], words[5],
                berr == nil, binWords.len(), binWords[0], binWords[1], binWords[2],
                formatted, binFmt,
                bad1 == nil, e1.kind, bad2 == nil, e2.kind, bad3 == nil, e3.kind
            """");
        Assert.True(values[0].IsTruthy);
        Assert.Equal(6, values[1].I);
        Assert.Equal(0xdeadbeefL, values[2].I);
        Assert.Equal(0x12345678L, values[3].I);
        Assert.Equal(0xffL, values[4].I);
        Assert.Equal(0xcafebabeL, values[5].I);
        Assert.Equal(0xffL, values[6].I);
        Assert.True(values[7].IsTruthy);
        Assert.Equal(4, values[8].I);
        Assert.Equal(0xa5L, values[9].I);
        Assert.Equal(0L, values[10].I);
        Assert.Equal(0xf0L, values[11].I);
        Assert.Equal("DEADBEEF 00000012\n00000034\n", values[12].AsString);
        Assert.Equal("10100101\n00001111\n", values[13].AsString);
        Assert.True(values[14].IsTruthy);
        Assert.Equal("invalid_mem", values[15].AsString);
        Assert.True(values[16].IsTruthy);
        Assert.Equal("invalid_mem", values[17].AsString);
        Assert.True(values[18].IsTruthy);
        Assert.Equal("invalid_mem", values[19].AsString);
    }

    [Fact]
    public void ReadWriteMem_FilesAndPolicy()
    {
        string dir = MakeTempDir();
        try
        {
            string memPath = Path.Combine(dir, "rom.mem").Replace('\\', '/');
            using var engine = new CameoEngine();
            var values = engine.RunString($$"""
                let image = [0x00000013, 0x00100093, 0xdeadbeef, 0x0000006f]
                let ok, werr = hex.writemem("{{memPath}}", image, { width = 32, start = 0x10 })
                let loaded, rerr = hex.readmem("{{memPath}}", { start = 0x10 })
                let text = unwrap(fs.read("{{memPath}}"))
                return ok, werr == nil, rerr == nil, loaded.len(),
                    loaded[0], loaded[1], loaded[2], loaded[3],
                    string.sub(text, 1, 4)
                """);
            Assert.True(values[0].IsTruthy);
            Assert.True(values[1].IsTruthy);
            Assert.True(values[2].IsTruthy);
            Assert.Equal(4, values[3].I);
            Assert.Equal(0x00000013L, values[4].I);
            Assert.Equal(0x00100093L, values[5].I);
            Assert.Equal(0xdeadbeefL, values[6].I);
            Assert.Equal(0x0000006fL, values[7].I);
            Assert.Equal("@10\n", values[8].AsString);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ProfileIsolation_HermeticAndSandboxed()
    {
        foreach (CameoLibraries lib in new[] { CameoLibraries.Hermetic, CameoLibraries.Sandboxed, CameoLibraries.Extended })
        {
            using var engine = new CameoEngine(new CameoRuntimeOptions
            {
                Libraries = lib,
                TypeCheck = false,
            });
            var values = engine.RunString("""
                let words, err = hex.parseMem("dead_beef 01")
                let text = hex.formatMem(words, { width = 32 })
                return json.load == nil, json.save == nil,
                    csv.load == nil, csv.save == nil,
                    hex.load == nil, hex.save == nil,
                    hex.readmem == nil, hex.writemem == nil,
                    err == nil, words.len(), words[0], words[1], text
                """);
            for (int i = 0; i < 9; i++)
                Assert.True(values[i].IsTruthy, $"Profile {lib}: check #{i} failed");
            Assert.Equal(2, values[9].I);
            Assert.Equal(0xdeadbeefL, values[10].I);
            Assert.Equal(1L, values[11].I);
            Assert.Equal("deadbeef\n00000001\n", values[12].AsString);
        }
    }

    [Fact]
    public void FilePolicyEnforcement_AllHelpers()
    {
        string allowedDir = MakeTempDir();
        string deniedDir = MakeTempDir();
        try
        {
            string deniedJson = Path.Combine(deniedDir, "x.json").Replace('\\', '/');
            string deniedCsv = Path.Combine(deniedDir, "x.csv").Replace('\\', '/');
            string deniedHex = Path.Combine(deniedDir, "x.hex").Replace('\\', '/');
            string deniedMem = Path.Combine(deniedDir, "x.mem").Replace('\\', '/');
            File.WriteAllText(deniedJson, "{}");
            File.WriteAllText(deniedCsv, "a\n1\n");
            File.WriteAllText(deniedHex, "00");
            File.WriteAllText(deniedMem, "00");

            var policy = new FilePolicy([new FileRule(allowedDir, allowWrite: false)]);
            using var engine = new CameoEngine(new CameoRuntimeOptions { FilePolicy = policy });
            var values = engine.RunString($$"""
                let _, e1 = json.load("{{deniedJson}}")
                let _, e2 = json.save("{{deniedJson}}", #{ "a": 1 })
                let _, e3 = csv.load("{{deniedCsv}}")
                let _, e4 = csv.save("{{deniedCsv}}", [#{ "a": "1" }])
                let _, e5 = hex.load("{{deniedHex}}")
                let _, e6 = hex.save("{{deniedHex}}", "ab")
                let _, e7 = hex.readmem("{{deniedMem}}")
                let _, e8 = hex.writemem("{{deniedMem}}", [1, 2])
                return e1.kind, e2.kind, e3.kind, e4.kind, e5.kind, e6.kind, e7.kind, e8.kind
                """);
            for (int i = 0; i < 8; i++)
                Assert.Equal("permission_denied", values[i].AsString);
        }
        finally
        {
            Directory.Delete(allowedDir, recursive: true);
            Directory.Delete(deniedDir, recursive: true);
        }
    }

    [Fact]
    public void MemRoundTrip_Property()
    {
        var gen = Gen.Select(
            Gen.UInt.Array[0, 32],
            Gen.Bool,
            Gen.Int[1, 8],
            Gen.Bool);

        gen.Sample((words, isBin, wpl, upper) =>
        {
            using var engine = new CameoEngine(new CameoRuntimeOptions { Libraries = CameoLibraries.Hermetic });
            string radix = isBin ? "bin" : "hex";
            string elems = string.Join(", ", words.Select(w => w.ToString()));
            string up = upper ? "true" : "false";
            var res = engine.RunString($$"""
                let src = [{{elems}}]
                let text = hex.formatMem(src, { radix = "{{radix}}", width = 32, wordsPerLine = {{wpl}}, uppercase = {{up}} })
                let dst, err = hex.parseMem(text, { radix = "{{radix}}" })
                if err != nil { return false }
                if dst.len() != src.len() { return false }
                for i = 0, src.len() - 1 {
                    if dst[i] != src[i] { return false }
                }
                return true
                """);
            Assert.True(res[0].IsTruthy);
        }, iter: 40);
    }
}
