using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cameo;
using Cameo.Templates;

// Compare identical rendering work, including the VM startup and output checks.
// Each run validates every row against an independent C# calculation.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var schema = JsonNode.Parse("""
    {"type":"object","required":["values"],"properties":{
      "values":{"type":"array","items":{"type":"integer"}}}}
    """)!.AsObject();
int[] values = Enumerable.Range(1, 1000).ToArray();
var plan = ConfigSchema.Compile(schema);
var model = plan.Resolve(ConfigSource.Parse(JsonSerializer.Serialize(new { values })));
const string source = "{for n in values}{let square = n * n}{n}={square}\n{end}";
var expected = new StringBuilder();
foreach (int n in values) expected.Append(n).Append('=').Append(n * n).Append('\n');
string reference = expected.ToString();
var cache = new TemplateCache(4);
const int repeats = 10;

string Validate(TemplateProgram program)
{
    string result = program.Render(model);
    if (!string.Equals(result, reference, StringComparison.Ordinal))
        throw new InvalidDataException("Rendered rows differ from expected squares");
    return result;
}

void Measure(string label, Func<TemplateProgram> load)
{
    Validate(load());
    var watch = Stopwatch.StartNew();
    for (int i = 0; i < repeats; i++) Validate(load());
    watch.Stop();
    Console.WriteLine($"{label}: {watch.Elapsed.TotalMilliseconds / repeats:F3} ms per render, {repeats} renders, {reference.Length} characters");
}
// Keep both compiled artifacts when the layout is stable and the input changes.
var view = plan.CompileTemplate(source);
var another = plan.Resolve(ConfigSource.Parse("""{"values":[3,5]}"""));
if (view.Render(another) != "3=9\n5=25\n") throw new InvalidDataException("Stale rows");
Measure("reuse compiled template", () => view);
Measure("compile and render", () => TemplateProgram.Compile(source, schema));
Measure("cache lookup and render", () => cache.Get(source, schema));
