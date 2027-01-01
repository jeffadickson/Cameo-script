using Xunit;

namespace Cameo.Tests;

public sealed class RecordDefaultTests
{
    [Fact]
    public void Contextual_literals_fill_only_omitted_fields()
    {
        using var engine = CameoEngine.CreateHermetic();
        var values = engine.RunString("""
            record Item { enabled: boolean = true, count: integer = 7, label: string = "ok" }
            let item: Item = {}
            let items: List<Item> = [{ count = 0, enabled = false, label = "" }, { count = 3 }]
            return item.enabled, item.count, item.label == "ok", items[0].count,
                items[0].enabled, items[0].label == "", items[1].enabled
            """);
        Assert.True(values[0].AsBool);
        Assert.Equal(7L, values[1].I);
        Assert.True(values[2].AsBool);
        Assert.Equal(0L, values[3].I);
        Assert.False(values[4].AsBool);
        Assert.True(values[5].AsBool);
        Assert.True(values[6].AsBool);
    }

    [Theory]
    [InlineData("record Item { n: integer = \"bad\" } let a: Item = {}")]
    [InlineData("record Item { name: string, n: integer = 1 } let a: Item = {}")]
    public void Defaults_keep_type_and_required_field_checks(string source)
    {
        using var engine = CameoEngine.CreateHermetic();
        Assert.NotEmpty(engine.Check(source));
    }
}
