using System.Text;
using Cameo;
using Xunit;

namespace Cameo.Tests;

/// <summary>What the methods of lists and queries give for integers and for records, one line each.</summary>
public sealed class ListMethodTests
{
    private const string Setup = """
        record R { name: string, n: integer }
        let n: List<integer> = [1, 2, 3]
        let r: List<R> = [{ name = "a", n = 1 }, { name = "b", n = 2 }, { name = "c", n = 3 }]
        let e: List<integer> = []

        """;

    public static TheoryData<string, string> Cases => new()
    {
        { "n.sum()", "6" }, { "r.sumBy((i) => i.n)", "6" }, { "r.minBy((i) => i.n).name", "a" }, { "r.maxBy((i) => i.n).name", "c" }, { "n.min()", "1" }, { "n.max()", "3" }, { "r.map((i) => i.n * 2).sum()", "12" }, { "#r.filter((i) => i.n > 1)", "2" },
        { "r.reduce(0, (a: integer, i) => a + i.n)", "6" }, { "r.fold(\"\", (a: string, i) => a .. i.name)", "abc" }, { "n.scan(0, (a: integer, i) => a + i).join(\",\")", "0,1,3,6" }, { "r.flatMap((i) => [i.n, i.n]).join(\"\")", "112233" },
        { "n.zip(r)[1][1].name", "b" }, { "r.enumerate()[2][0]", "2" }, { "n.take(2).join(\"\")", "12" }, { "n.skip(2).join(\"\")", "3" }, { "#n.chunk(2)", "2" }, { "#n.windowed(2)", "2" }, { "[1, 1, 2].distinct().join(\"\")", "12" },
        { "#r.distinctBy((i) => i.n > 1)", "2" }, { "#(r.groupBy((i) => i.n > 1))", "2" }, { "n.slice(1, 3).join(\"\")", "23" }, { "n.reversed().join(\"\")", "321" }, { "n.sorted((a, b) => a > b).join(\"\")", "321" }, { "r.sorted((a, b) => a.n > b.n)[0].name", "c" },
        { "n.indexOf(2)", "1" }, { "n.contains(4)", "false" }, { "r.any((i) => i.n == 2)", "true" }, { "r.all((i) => i.n == 2)", "false" }, { "r.count((i) => i.n > 1)", "2" }, { "r.find((i) => i.n == 2)?.name", "b" }, { "r.first((i) => i.n == 2)?.name", "b" }, { "n.first()", "1" }, { "n.last()", "3" },
        { "[i.name for i in r if i.n > 1].join(\"\")", "bc" }, { "Query.from(r).where((i) => i.n > 1).select((i) => i.name).toList().join(\"\")", "bc" }, { "Query.from(r).orderByDescending((i) => i.n).first().name", "c" }, { "Query.from(r).sum((i) => i.n)", "6" },
        { "Query.from(r).groupBy((i) => i.n > 1).select((g) => ({ k = g.key, t = Query.from(g.items).sum((o) => o.n) })).toList()[1].t", "5" }, { "Query.from(r).toDict((i) => i.name).get(\"b\").n", "2" }, { "Query.from(n).join(Query.from(r), (a) => a, (b) => b.n, (a, b) => $\"{a}{b.name}\").toList().join(\"\")", "1a2b3c" },
        { "math.max(1, 2)", "2" }, { "7 ~/ 2", "3" }, { "string.format(\"%.2f\", 1.005)", "1.00" }, { "\"a,b\".split(\",\")[1]", "a" }, { "\"  x \".trim()", "x" }, { "(\"abc\").upper()", "ABC" }, { "$\"{1 + 1}{\"q\"}\"", "2q" }, { "e[0] ?? \"none\"", "none" }, { "#e", "0" }, { "e.sum()", "0" }, { "[1, 2.5].sum()", "3.5" }, { "e.max()", "nil" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Gives(string expression, string expected)
    {
        using var engine = new CameoEngine();
        string got = engine.RunString(Setup + "return tostring(" + expression + ")")[0].AsString;
        Assert.Equal(expected, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(got)));
    }
}
