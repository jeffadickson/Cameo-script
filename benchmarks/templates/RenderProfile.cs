using Cameo;
using Cameo.Templates;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Isolate warm public calls. Check every result and keep oracle setup outside timings.</summary>
internal static class RenderProfile
{
    internal static void Run()
    {
        Console.WriteLine($"Runtime {Environment.Version}, logical processors {Environment.ProcessorCount}");
        var schema = JsonNode.Parse("""{"type":"object","required":["rows"],"properties":{"rows":{"type":"array","items":{"type":"string"}}}}""")!.AsObject();
        // Separate startup from typed decoding. Reuse a checked chunk and engine for decode only.
        Measure("startup/hermetic", 10, _ =>
        {
            using var fresh = CameoEngine.CreateHermetic(maxSteps: 100_000);
            return !fresh.State.Globals.GetStr("json").IsNil;
        });
        var contract = ConfigSchema.Standard(schema);
        var program = TemplateProgram.Compile("{for row in rows}{row}=0;\n{end}", schema);
        foreach (int n in new[] { 0, 512, 4096 })
        {
            var rows = Enumerable.Range(0, n).Select(i => "reg_" + i).ToArray();
            var json = JsonSerializer.Serialize(new { rows });
            string expected = string.Concat(rows.Select(row => row + "=0;\n"));
            CameoConfig Resolve() => CameoConfig.Resolve(schema, ConfigSource.Parse(json));
            var data = Resolve();
            int count = n == 4096 ? 2 : 10;
            using var decoder = CameoEngine.CreateHermetic();
            decoder.DefineValue("payload", JsonSerializer.Serialize(rows));
            var chunk = decoder.Compile("return json.decodeAs<List<string>>(payload).value().len()");
            Measure($"decode/{n}", count, _ => decoder.State.Run(chunk)[0].I == n);
            Measure($"render/{n}", count, _ => program.Render(data) == expected);
            Measure($"validate/{n}", count, _ =>
                ConfigSchema.Validate(ConfigSource.Parse(data.Json), contract).Root["rows"]!.AsArray().Count == n);
            if (n != 512) continue;
            Measure("resolve+render/512", count, _ => program.Render(Resolve()) == expected);
            var alternate = CameoConfig.Resolve(schema, ConfigSource.Parse(json.Replace("reg_", "aux_")));
            string other = expected.Replace("reg_", "aux_");
            Measure("alternate/512", count, i => (i & 1) == 0
                ? program.Render(data) == expected : program.Render(alternate) == other);
        }

        var spec = JsonNode.Parse("""{"type":"object","properties":{"rows":{"type":"array","items":{"type":"object","properties":{"hz":{"type":"integer"},"on":{"type":"boolean"}}}}}}""")!.AsObject();
        var channels = Enumerable.Range(0, 128).Select(i => new { hz = i * 100, on = i % 2 == 0 }).ToArray();
        var model = CameoConfig.Resolve(spec, ConfigSource.Parse(JsonSerializer.Serialize(new { rows = channels })));
        var view = TemplateProgram.Compile("{for c in rows}{if c.on}{c.hz + 1} Hz{else}off{end}{#between}, {end}", spec);
        var report = string.Join(", ", channels.Select(c => c.on ? $"{c.hz + 1} Hz" : "off"));
        Measure("report/128", 10, _ => view.Render(model) == report);
    }

    private static void Measure(string name, int count, Func<int,bool> run)
    {
        double[] times = new double[7], bytes = new double[7];
        for (int batch = -2; batch < times.Length; batch++)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
                if (!run(i)) throw new InvalidDataException(name);
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (batch < 0) continue;
            times[batch] = elapsed.TotalMicroseconds / count;
            bytes[batch] = (GC.GetAllocatedBytesForCurrentThread() - allocated) / (double)count;
        }
        Array.Sort(times);
        Array.Sort(bytes);
        Console.WriteLine(FormattableString.Invariant($"{name} {times[3]:F2} us [{times[0]:F2}..{times[6]:F2}] {bytes[3]:F0} B/call"));
    }
}
