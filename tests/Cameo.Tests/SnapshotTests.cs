using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

public class SnapshotTests
{
    [Fact]
    public void SnapshotIsIndependentWhereCloneSharesChildren()
    {
        using var engine = new CameoEngine();
        var output = engine.RunString("""
            let child = [1]
            let source = [child, child]
            let shallow = source.clone()
            let frozen = snapshot(source)
            child.push(2)
            return frozen[0] == frozen[1], frozen[0].len(), shallow[0].len(), isFrozen(frozen[0]), isFrozen(child)
            """);
        Assert.True(output[0].IsTruthy);
        Assert.Equal(1, output[1].I);
        Assert.Equal(2, output[2].I);
        Assert.True(output[3].IsTruthy);
        Assert.False(output[4].IsTruthy);
    }

    [Fact]
    public void CyclesAndRejectedInputsDoNotFreezeOriginals()
    {
        using var engine = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false });
        var output = engine.RunString("""
            let xs = []
            xs.push(xs)
            let copy = snapshot(xs)
            let accepted = pcall(() => copy.push(42))
            let bad = pcall(() => snapshot([xs, print]))
            xs.push(1)
            return copy[0] == copy, copy.len(), xs.len(), accepted, bad
            """);
        Assert.True(output[0].IsTruthy);
        Assert.Equal(1, output[1].I);
        Assert.Equal(2, output[2].I);
        Assert.False(output[3].IsTruthy);
        Assert.False(output[4].IsTruthy);
    }

    [Fact]
    public void SnapshotKeepsRecordMethodsAndFreezesNestedData()
    {
        using var engine = new CameoEngine();
        var output = engine.RunString("""
            mut record Sample {
                values: List<integer>
                fn size() -> integer { return self.values.len() }
            }
            let row = Sample { values = [4] }
            let copy = snapshot(row)
            row.values.push(5)
            return copy.size(), isFrozen(copy), isFrozen(copy.values)
            """);
        Assert.Equal(1, output[0].I);
        Assert.True(output[1].IsTruthy && output[2].IsTruthy);
    }
}
