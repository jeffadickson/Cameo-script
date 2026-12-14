using Cameo.Runtime.Types;
using Xunit;

namespace Cameo.Tests;

public class PreludeTests
{
    // The compiler uses object identity for magic types. Exercise the actual
    // symbol export so distinct-but-equal copies cannot pass unnoticed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuiltinsKeepIdentityWithinOneProfileOnly(bool tagged)
    {
        static RecordType Future(bool tagged)
        {
            var checker = new TypeChecker(null, tagged) { CollectSymbols = true };
            var result = checker.Check(Cameo.Runtime.Syntax.Parser.Parse("", "empty.tl"));
            Assert.Empty(result.Errors);
            var globals = result.Globals!;
            Assert.Equal(tagged, globals.ContainsKey("Result"));
            var file = Assert.IsType<RecordType>(globals["FILE"].TypeDef);
            Assert.Equal("io.type(self)", file.WhereSource?.Trim());
            var units = Assert.IsType<RecordType>(globals["SharpUnits"].TypeDef);
            var resistance = Assert.IsType<QuantityType>(units.Nested["Resistance"]);
            Assert.Equal(PhysicalDimension.Resistance, resistance.Dimension);
            Assert.Same(units.Nested["Quantity"], resistance.Def);
            var future = Assert.IsType<RecordType>(globals["Future"].TypeDef);
            Assert.Equal(tagged, future.Fields.ContainsKey("result"));
            Assert.IsType<FuncType>(future.Fields["await"]);
            if (tagged)
            {
                var method = Assert.IsType<FuncType>(future.Fields["result"]);
                var instance = Assert.IsType<InstType>(Assert.Single(method.Returns));
                Assert.Same(globals["Result"].TypeDef, instance.Def);
                Assert.Single(future.FieldOrder, name => name == "result");
            }
            return future;
        }

        var first = Future(tagged);
        var second = Future(tagged);
        Assert.NotSame(first, second);
        Assert.NotSame(first.Fields["await"], second.Fields["await"]);
        first.Fields.Clear();
        Assert.True(second.Fields.ContainsKey("await"));
    }

    // A mistake in the built-in declaration files would otherwise show up only as every
    // program failing with "unknown variable: print".
    [Fact]
    public void The_built_in_declarations_load_without_errors()
    {
        var checker = new TypeChecker();
        Assert.True(checker.PreludeErrors.Count == 0, string.Join("\n", checker.PreludeErrors));
    }
}
