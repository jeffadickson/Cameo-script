using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Types;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

public sealed class AllocationRegressionTests
{
    [Theory]
    [InlineData(CameoLibraries.Standard)]
    [InlineData(CameoLibraries.Extended)]
    [InlineData(CameoLibraries.All)]
    [InlineData(CameoLibraries.Sandboxed)]
    [InlineData(CameoLibraries.Hermetic)]
    public void FirstTransferUsesRegistrationTimeBindings(CameoLibraries profile)
    {
        var source = new LuaState();
        var target = new LuaState();
        StdlibRegistry.OpenAll(source, profile);
        StdlibRegistry.OpenAll(target, profile);
        var math = source.Globals.GetStr("math").AsTable;
        var original = math.GetStr("sqrt");
        var expected = target.Globals.GetStr("math").AsTable.GetStr("sqrt");
        Assert.True(original.IsFunction);
        Assert.NotSame(original.O, expected.O);

        // Replacing both the field and the module must not change the captured path.
        // sqrt is both a global and a module member. Globals take precedence.
        Assert.Same(original.O, source.Globals.GetStr("sqrt").O);
        source.Globals.SetStr("sqrt", Value.FromInt(0));
        math.SetStr("sqrt", Value.FromInt(0));
        source.Globals.SetStr("math", Value.FromTable(new Table()));
        Parallel.For(0, 12, new ParallelOptions { MaxDegreeOfParallelism = 3 }, _ =>
        {
            var transfer = new ValueTransfer(source, target);
            Assert.True(transfer.TryCopy(original, out var copy, out var error), error);
            Assert.Same(expected.O, copy.O);
        });
        Assert.Equal("sqrt", source.StdPaths[original.O!]);
        Assert.Same(math, source.StdByPath["math"].O);
    }

    [Fact]
    public void SnapshotSkipsRemovedAndNonStringKeysAndRetainsValueKinds()
    {
        var state = new LuaState();
        var module = new Table();
        var hidden = new Table();
        var wrapped = new Table();
        module.SetInt(1, Value.FromTable(hidden));
        module.SetInt(40, Value.FromTable(hidden));
        module.SetStr("gone", Value.FromTable(hidden));
        module.SetStr("gone", default);
        module.SetStr("kept", Value.FromUserdata(wrapped));
        state.Globals.SetStr("custom", Value.FromTable(module));
        state.SnapshotStdlib();
        Assert.False(state.StdPaths.ContainsKey(hidden));
        Assert.False(state.StdByPath.ContainsKey("custom.gone"));
        Assert.Same(wrapped, state.StdByPath["custom.kept"].O);
        Assert.Equal(ValueKind.Userdata, state.StdByPath["custom.kept"].Kind);
    }

    [Fact]
    public void ExplicitSnapshotsPreserveAliasesAndExtendBindings()
    {
        var state = new LuaState();
        var first = new Table();
        state.Globals.SetStr("first", Value.FromTable(first));
        state.Globals.SetStr("alias", Value.FromTable(first));
        state.SnapshotStdlib();
        var replacement = new Table();
        state.Globals.SetStr("first", Value.FromTable(replacement));
        state.SnapshotStdlib();
        Assert.Equal("first", state.StdPaths[first]);
        Assert.Equal("first", state.StdPaths[replacement]);
        Assert.Same(replacement, state.StdByPath["first"].O);
        Assert.False(state.StdByPath.ContainsKey("alias"));
    }

    [Fact]
    public void LibraryHintsPreserveInsertionOrderAcrossGrowthAndRemoval()
    {
        Properties.Prop.Cs(CsCheck.Gen.Int[1, 85], capacity =>
        {
            var table = Table.Library(capacity);
            var keys = Enumerable.Range(0, capacity + 3).Select(i => $"key{i}").ToArray();
            for (int i = 0; i < keys.Length; i++) table.SetStr(keys[i], Value.FromInt(i));
            table.SetStr(keys[0], default);
            Assert.True(table.GetStr(keys[0]).IsNil);
            Assert.Equal(keys.Skip(1), table.Pairs().Select(p => p.Key.AsString));
            for (int i = 1; i < keys.Length; i++) Assert.Equal(i, table.GetStr(keys[i]).I);
        }, iter: 100);
    }

    [Theory]
    [InlineData("SharpUnits.Quantity")]
    [InlineData("safenum.Decimal128")]
    public void ExtensionRegistrationRetainsExistingMetatables(string name)
    {
        var state = new LuaState();
        var existing = state.MetaFor(name);
        existing.SetStr("host_marker", Value.FromInt(23));
        for (int pass = 0; pass < 2; pass++)
        {
            Cameo.Units.UnitsLibrary.Open(state);
            Cameo.SafeNumerics.SafeNumericsLibrary.Open(state);
            Assert.Same(existing, state.MetaFor(name));
            Assert.Equal(23, existing.GetStr("host_marker").I);
            Assert.Equal(name, existing.GetStr("__name").AsString);
            Assert.False(existing.GetStr("__index").IsNil);
            Assert.True(existing.GetStr("__add").IsFunction);
        }
    }

    [Fact]
    public void ReservingLibraryCapacityPreservesHostGlobalsAndPermissions()
    {
        var state = new LuaState();
        state.Globals.SetStr("existing", Value.FromInt(42));
        StdlibRegistry.OpenAll(state, CameoLibraries.Hermetic);
        Assert.Equal(42, state.Globals.GetStr("existing").I);
        Assert.True(state.Globals.GetStr("io").IsNil);
        Assert.True(state.Globals.GetStr("os").IsNil);
        Assert.True(state.Globals.GetStr("math").IsTable);
    }

    [Fact]
    public void ParallelPreludeLoadsKeepGenericClosersPrivate()
    {
        // Exercise both profiles while parsing nested generics in user code.
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            if (i % 2 == 0) Assert.Empty(new TypeChecker().PreludeErrors);
            using var host = CameoEngine.CreateHermetic();
            var result = host.RunString("let data: List<List<integer>> = [ [41] ]\nreturn data[0][0] + 1");
            Assert.Equal(42, result[0].I);
        });
    }
}
