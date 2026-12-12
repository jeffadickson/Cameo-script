using Cameo.Runtime.Vm;
using CsCheck;
using Xunit;

namespace Cameo.Tests;

public class FutureErgonomicsTests
{
    [Fact]
    public void OrderedAggregationMatchesSourceAcrossCompletionOrders()
    {
        using var engine = new CameoEngine();
        Properties.Prop.Cs(Gen.Int[-9, 9].List[1, 8], numbers =>
        {
            string input = string.Join(",", numbers);
            var result = engine.RunString($$"""
                let values = [{{input}}]
                let jobs: List<Future<integer>> = []
                for _ in values { jobs.push(Future.new()) }
                let group = Future.all(jobs)
                for i in 0..values.len() {
                    let j = values.len() - i - 1
                    jobs[j].complete(values[j])
                }
                return json.encode(group.result().value())
                """);
            Assert.Equal($"[{input}]", result[0].ToText());
        }, iter: 60);
    }

    [Fact]
    public void CancellationWinsAnyAndFailsAllWithoutCancellingSiblings()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            let a: Future<boolean> = Future.new()
            let b: Future<boolean> = Future.new()
            let group = Future.all([a, b])
            let first = Future.any([a, b])
            a.cancel()
            let issue = first.result().issue()
            let reason = group.result().issue()
            return issue.kind, reason.kind, b.complete(false), b.result().value()
            """);
        Assert.Equal("cancelled", values[0].ToText());
        Assert.Equal("cancelled", values[1].ToText());
        Assert.True(values[2].IsTruthy && values[3].IsBoolean && !values[3].IsTruthy);
    }

    [Fact]
    public void CheckerPreservesFutureValueAndCallbackTypes()
    {
        using var engine = new CameoEngine();
        Assert.NotEmpty(engine.Check("let wrong: integer = Future.ready('bad').result().value()"));
        Assert.NotEmpty(engine.Check("return Future.ready(1).andThen((x: integer) => x + 1)"));
        Assert.NotEmpty(engine.Check("return Future.ready(1).result(timeout: 'soon')"));
    }

    [Fact]
    public void TypedPipelineFlattensAndRecovers()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            fn twice(n: integer) -> integer { return n * 2 }
            fn label(n: integer) -> Future<string> { return Future.ready($"v={n}") }
            fn fallback(issue: FutureError) -> string { return issue.kind }
            fn read(job: Future<string>) -> Result<string, FutureError> {
                let text = try job.result()
                return ok(text)
            }
            let chain = Future.ready(21).map(twice).andThen(label).recover(fallback)
            let failed: Future<string> = Future.failedFuture("broken")
            return read(chain).value(), failed.recover(fallback).get(), read(failed).issue().message
            """);
        Assert.Equal("v=42", values[0].ToText());
        Assert.Equal("failed", values[1].ToText());
        Assert.Contains("broken", values[2].ToText());
    }

    [Fact]
    public void OrderedListAndFirstSettlementKeepDistinctContracts()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            let a: Future<integer> = Future.new()
            let b: Future<integer> = Future.new()
            let group: Future<List<integer>> = Future.all([a, b, a])
            let first = Future.any([a, b])
            b.complete(2)
            a.complete(1)
            let empty: List<Future<integer>> = []
            let ordered = group.get()
            return ordered[0], ordered[1], ordered[2], first.get(), Future.all(empty).get().len(),
                Future.allOf([a, b]).get()[1]
            """);
        Assert.Equal(new long[] { 1, 2, 1, 2, 0, 1 }, values.Select(v => v.I));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResultResumesSuspendedTasksAndHonorsDeadlineOwnership(bool check)
    {
        using var engine = new CameoEngine(new CameoRuntimeOptions { TypeCheck = check });
        var values = engine.RunString("""
            let source: Future<string> = Future.new()
            fn wait() -> string {
                return source.result(timeout: 0, cancelOnTimeout: true).issue().kind
            }
            let reason = Future.supplyAsync(wait).get()
            let other: Future<string> = Future.new()
            let expired = other.result(timeout: 0)
            other.complete("late")
            fn delayed() -> boolean { return Future.delay(0.001, false).result().value() }
            return reason, source.result().issue().kind, expired.issue().kind, other.result().value(),
                Future.supplyAsync(delayed).get()
            """);
        Assert.Equal("timeout", values[0].ToText());
        Assert.Equal("cancelled", values[1].ToText());
        Assert.Equal("timeout", values[2].ToText());
        Assert.Equal("late", values[3].ToText());
        Assert.False(values[4].IsTruthy);
        Assert.True(values[4].IsBoolean);
    }

    [Theory]
    [InlineData("return Future.ready(1).result(timeout: -1)")]
    [InlineData("return Future.all([42])")]
    [InlineData("return Future.ready(1).result(nil, true)")]
    public void InvalidArgumentsAreProgramErrors(string source)
    {
        using var engine = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false });
        Assert.IsType<RuntimeFailed>(engine.TryRunString(source).Value);
    }
}
