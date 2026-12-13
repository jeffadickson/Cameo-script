using Cameo;
using Cameo.Templates;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Isolate warm public calls. Check every result and keep oracle setup outside timings.</summary>
internal static class RenderProfile
{
    // Vary payloads within every batch so caching one resolved document cannot win.
    internal static void Fresh(bool? reversePairs = null)
    {
        Console.WriteLine($"Runtime {Environment.Version}, logical processors {Environment.ProcessorCount}");
        var schema = JsonNode.Parse("""{"type":"object","required":["rows"],"properties":{"rows":{"type":"array","items":{"type":"string"}}}}""")!.AsObject();
        var program = TemplateProgram.Compile("{for row in rows}{row}=0;\n{end}", schema);
        var inputs = Enumerable.Range(0, 10).Select(i =>
        {
            var rows = Enumerable.Range(0, 512).Select(j => $"r{i}_{j}").ToArray();
            var json = JsonSerializer.Serialize(new { rows });
            return (json, source: ConfigSource.Parse(json), output: string.Concat(rows.Select(r => r + "=0;\n")));
        }).ToArray();
        if (reversePairs is null)
        {
            Measure("parse/512", inputs.Length, i => ConfigSource.Parse(inputs[i].json).Origins.Count == inputs[i].source.Origins.Count);
            Measure("validate/512", inputs.Length, i => JsonNode.DeepEquals(ConfigSchema.Validate(inputs[i].source, schema).Root, inputs[i].source.Root));
            Measure("resolve/512", inputs.Length, i => CameoConfig.Resolve(schema, inputs[i].source).Json == inputs[i].json);
        }

        var spec = JsonNode.Parse("""{"type":"object","properties":{"rows":{"type":"array","items":{"type":"object","properties":{"hz":{"type":"integer","minimum":0},"on":{"type":"boolean","default":true}}}}}}""")!.AsObject();
        var view = TemplateProgram.Compile("{for c in rows}{if c.on}{c.hz + 1} Hz{else}off{end}{#between}, {end}", spec);
        var reports = Enumerable.Range(0, 10).Select(i =>
        {
            var rows = Enumerable.Range(0, 128).Select(j => new { hz = j * 100 + i }).ToArray();
            return (json: JsonSerializer.Serialize(new { rows }), output: string.Join(", ", rows.Select(c => $"{c.hz + 1} Hz")));
        }).ToArray();
        bool CurrentList(int i) => program.Render(CameoConfig.Resolve(schema, ConfigSource.Parse(inputs[i].json))) == inputs[i].output;
        bool CurrentReport(int i) => view.Render(CameoConfig.Resolve(spec, ConfigSource.Parse(reports[i].json))) == reports[i].output;
        if (reversePairs is not bool reverse)
        {
            Measure("fresh/512", inputs.Length, CurrentList);
            Measure("fresh/report128", reports.Length, CurrentReport);
            return;
        }

        // Both paths use identical changing inputs and the same precompiled
        // template. Reverse pair order on alternate launches to expose warmup bias.
        Console.WriteLine($"Reverse order: {reverse}");
        void Pair(string name, int count, Func<int, bool> current, Func<int, bool> compiled)
        {
            if (reverse) Measure(name + "/compiled", count, compiled);
            Measure(name + "/current", count, current);
            if (!reverse) Measure(name + "/compiled", count, compiled);
        }

        var capture = JsonNode.Parse(File.ReadAllText("examples/config/capture.schema.json"))!.AsObject();
        var acquisition = ConfigSchema.Compile(capture);
        var samples = Enumerable.Range(1, 100).Select(i =>
        {
            int count = i * 48;
            // Preserve the decimal scale of seconds before scaling to milliseconds.
            decimal ms = count / 48000m * 1000m;
            return (json: JsonSerializer.Serialize(new { samples = count, hz = "48 kHz" }),
                expected: JsonSerializer.Serialize(new { hz = 48000, ms, samples = count, title = "Acquisition" }));
        }).ToArray();
        Measure("compile/capture", 100, _ => ConfigSchema.Compile(capture) != null);
        Pair("capture", samples.Length,
            i => CameoConfig.Resolve(capture, ConfigSource.Parse(samples[i].json)).Json == samples[i].expected,
            i => acquisition.Resolve(ConfigSource.Parse(samples[i].json)).Json == samples[i].expected);

        var listPlan = ConfigSchema.Compile(schema);
        var reportPlan = ConfigSchema.Compile(spec);
        Pair("fresh/512", inputs.Length, CurrentList,
            i => program.Render(listPlan.Resolve(ConfigSource.Parse(inputs[i].json))) == inputs[i].output);
        Pair("fresh/report128", reports.Length, CurrentReport,
            i => view.Render(reportPlan.Resolve(ConfigSource.Parse(reports[i].json))) == reports[i].output);
    }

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
