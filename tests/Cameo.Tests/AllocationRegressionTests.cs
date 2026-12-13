using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Types;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

public sealed class AllocationRegressionTests
{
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
    public void ParallelPreludeParsesKeepGenericClosersPrivate()
    {
        // Exercise both ordinary and tagged-result profiles during repeated
        // declaration parsing. A shared rewritten token corrupts later parses.
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            if (i % 2 == 0) Assert.Empty(new TypeChecker().PreludeErrors);
            using var host = CameoEngine.CreateHermetic();
            var result = host.RunString("let data: List<List<integer>> = [ [41] ]\nreturn data[0][0] + 1");
            Assert.Equal(42, result[0].I);
        });
    }
}
