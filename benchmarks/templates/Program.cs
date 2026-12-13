using Cameo;
using Cameo.Templates;
using Fluid;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args is ["plans"] or ["plans", "reverse"])
{
    RenderProfile.Fresh(args.Length == 2);
    return;
}

if (args is ["fresh"])
{
    RenderProfile.Fresh();
    return;
}

if (args is ["profile"])
{
    RenderProfile.Run();
    return;
}

// Every engine receives the same prebuilt data and must match an independent oracle.
var rows = Enumerable.Range(0, 512).Select(i => "reg_" + i).ToArray();
var expected = string.Concat(rows.Select(row => row + "=0;\n"));
var json = JsonSerializer.Serialize(new { rows });
var schema = JsonNode.Parse("""{"type":"object","required":["rows"],"properties":{"rows":{"type":"array","items":{"type":"string"}}}}""")!.AsObject();
var data = CameoConfig.Resolve(schema, ConfigSource.Parse(json));
var native = TemplateProgram.Compile("{for row in rows}{row}=0;\n{end}", schema);
var parsed = JsonNode.Parse(json)!.AsObject();
var liquid = new FluidParser().Parse("{% for row in rows %}{{ row }}=0;\n{% endfor %}");
var scriban = Scriban.Template.Parse("{{ for row in rows }}{{ row }}=0;\n{{ end }}");
if (scriban.HasErrors) throw new InvalidOperationException(string.Join(", ", scriban.Messages));
var model = new { rows };
Time("Cameo", () => native.Render(data));
Time("Fluid", () => liquid.Render(new TemplateContext(parsed)));
Time("Scriban", () => scriban.Render(model));

void Time(string name, Func<string> render)
{
    // Warm compilation and runtime caches separately from the reported samples.
    var times = new List<double>();
    for (int sample = -2; sample < 9; sample++)
    {
        var start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 20; i++)
            if (render() != expected) throw new InvalidDataException(name);
        if (sample >= 0) times.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds / 20);
    }
    times.Sort();
    Console.WriteLine(FormattableString.Invariant($"{name} median {times[4]:F2} us ({times[0]:F2}..{times[8]:F2})"));
}
