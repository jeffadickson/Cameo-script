using System.Text;
using Xunit;
using Cameo.Runtime.Vm;
namespace Cameo.Tests;

/// <summary>Letters outside ASCII survive every way of reading and writing a configuration.</summary>
public sealed class ConfigTextTests : IDisposable
{
    const string Word = "Hawaiʻi Ünal 東京 🌺";
    readonly string dir = Directory.CreateTempSubdirectory("cameo-text").FullName;
    public void Dispose() => Directory.Delete(dir, true);
    string File(string name, string text) { string p = Path.Combine(dir, name); System.IO.File.WriteAllText(p, text, new UTF8Encoding(false)); return p; }
    string Schema(string key = "place") => File("s.json", "{\"type\":\"object\",\"properties\":{\"" + key + "\":{\"type\":\"string\"},\"n\":{\"type\":\"integer\"}},\"additionalProperties\":false}");

    [Theory]
    [InlineData("a.cameo", "return { place = \"" + Word + "\" }")]
    [InlineData("a.json", "{\"place\":\"" + Word + "\"}")]
    [InlineData("a.yaml", "place: \"" + Word + "\"\n")]
    [InlineData("a.toml", "place = \"" + Word + "\"\n")]
    public void ExportWritesTheLettersThemselves(string name, string text)
    {
        var r = CameoCommands.Execute(new CameoConfigExportCommand(Schema(), File(name, text)), TextWriter.Null, TextWriter.Null);
        Assert.Equal("{\"place\":\"" + Word + "\"}\n", r.Text);
    }

    [Fact]
    public void KeysAndLayersKeepTheirLetters()
    {
        string key = "ʻāina", s = Schema(key), a = File("a.cameo", "return { n = 1 }"), b = File("b.cameo", "return { [\"" + key + "\"] = \"" + Word + "\" }");
        var c = CameoConfig.Load(s, a, "--with", b);
        Assert.Equal(Word, c.Bind<Dictionary<string, object>>()[key].ToString());
        Assert.Contains("\"" + key + "\":\"" + Word + "\"", c.Json);
    }

    [Fact]
    public void EscapesThatJsonNeedsStay()
    {
        string json = CameoConfig.Load(Schema(), File("a.cameo", "return { place = \"a\\\"b\\\\c\\n\\1<é\" }")).Json;
        Assert.Equal("a\"b\\c\n\u0001<é", System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("place").GetString());
        Assert.All(json, ch => Assert.False(char.IsControl(ch) || ch == '<'));
        Assert.Contains("é", json);
    }

    [Theory]
    [InlineData("yaml")]
    [InlineData("toml")]
    [InlineData("json")]
    public void ConvertKeepsLetters(string format) =>
        Assert.Contains(Word, CameoCommands.Execute(new CameoConfigConvertCommand(Schema(), File("a.cameo", "return { place = \"" + Word + "\" }"), format), TextWriter.Null, TextWriter.Null).Text);

    [Fact]
    public void TextThatLooksLikeAnEscapeIsNotTouched() =>
        Assert.Equal("{\"place\":\"\\\\ud83c\\\\udf3a \\u2028\"}", CameoConfig.Load(Schema(), File("a.json", "{\"place\":\"\\\\ud83c\\\\udf3a \\u2028\"}")).Json);

    [Fact]
    public void TypedReadersKeepLetters()
    {
        using var engine = new CameoEngine();
        string code = """
            enum Season { "été", "hiver" }
            record Row { place: string, kind: Season }
            let a = json.decodeAs<Row>('{"place":"Hawaiʻi 🌺","kind":"\\u00e9t\\u00e9"}').value()
            let b = csv.decodeAs<Row>("place,kind\nHawaiʻi 🌺,été\n").value()
            let bad = json.decodeAs<Row>('{"place":"x","kind":"ü"}')
            return a.place, a.kind, b[0].place, b[0].kind, bad.isErr()
            """;
        var run = engine.TryRunString(code, "t.cameo");
        Assert.True(run.Value is RunCompleted, run.Value?.ToString());
        var v = ((RunCompleted)run.Value!).Values;
        Assert.Equal(["Hawaiʻi 🌺", "été", "Hawaiʻi 🌺", "été"], v.Take(4).Select(x => LuaText.Decode(x.AsString)));
    }
}
