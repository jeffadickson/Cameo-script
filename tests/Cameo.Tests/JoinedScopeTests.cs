using Xunit;

namespace Cameo.Tests;

public class JoinedScopeTests
{
    [Fact]
    public void CollectsIgnoredFailuresInSpawnOrderAndAllowsSiblingsToFinish()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            var finished = false
            let gate: Future<boolean> = Future.new()
            let result = TaskScope.joinAll((scope: TaskScope) -> integer => {
                let _ = scope.spawn(() -> integer => {
                    let _ = gate.get()
                    error("first spawned")
                    return 1
                })
                let _ = scope.spawn(() -> integer => {
                    gate.complete(true)
                    error("second spawned")
                    return 2
                })
                let _ = scope.spawn(() -> integer => { finished = true return 3 })
                return 42
            })
            let issues: List<FutureError> = result.issue()
            return issues.len(), issues[0].message, issues[1].message, finished
            """);
        Assert.Equal(2, values[0].I);
        Assert.Contains("first spawned", values[1].ToText());
        Assert.Contains("second spawned", values[2].ToText());
        Assert.True(values[3].IsTruthy);
    }

    [Fact]
    public void SuccessBodyFailureAndCancelledParentHaveDistinctResults()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            let good = TaskScope.joinAll((s: TaskScope) -> integer => {
                return s.spawn(() -> integer => 42).get()
            })
            let bad = TaskScope.joinAll((s: TaskScope) -> integer => {
                let _ = s.spawn(() -> integer => { error("child") return 7 })
                error("body")
                return 1
            })
            let parent, cancel = Context.withCancel()
            cancel()
            var ran = false
            let stopped = TaskScope.joinAll(parent, (s: TaskScope) -> integer => { ran = true return 1 })
            return good.value(), bad.issue()[0].message, bad.issue()[1].message, stopped.issue()[0].kind, ran
            """);
        Assert.Equal(42, values[0].I);
        Assert.Contains("body", values[1].ToText());
        Assert.Contains("child", values[2].ToText());
        Assert.Equal("cancelled", values[3].ToText());
        Assert.False(values[4].IsTruthy);
    }

    [Fact]
    public void SettlingAnExposedHandleCannotConcealALateFailure()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            let gate: Future<boolean> = Future.new()
            let started: Future<boolean> = Future.new()
            let outcome = TaskScope.joinAll((s: TaskScope) -> integer => {
                let child = s.spawn(() -> integer => {
                    started.complete(true)
                    let _ = gate.get()
                    error("after suspension")
                    return 1
                })
                let _ = started.get()
                child.complete(99)
                gate.complete(true)
                return 1
            })
            return outcome.issue()[0].message
            """);
        Assert.Contains("after suspension", values[0].ToText());
    }

    [Fact]
    public void PreDispatchCancellationAndNestedSpawnsStayInScope()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            var ran = false
            let result = TaskScope.joinAll((s: TaskScope) -> integer => {
                let skipped = s.spawn(() -> integer => { ran = true return 1 })
                skipped.cancel()
                let _ = s.spawn(() -> integer => {
                    let _ = s.spawn(() -> integer => { error("nested") return 1 })
                    return 1
                })
                return 0
            })
            return ran, result.issue()[0].kind, result.issue()[1].message
            """);
        Assert.False(values[0].IsTruthy);
        Assert.Equal("cancelled", values[1].ToText());
        Assert.Contains("nested", values[2].ToText());
    }

    [Fact]
    public void StalledJoinReportsDeadlockInsteadOfSuccess()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            let outcome = TaskScope.joinAll((s: TaskScope) -> integer => {
                let pending: Future<integer> = Future.new()
                let _ = s.spawn(() -> integer => pending.get())
                return 1
            })
            return outcome.issue()[0].kind
            """);
        Assert.Equal("deadlock", values[0].ToText());
    }
}
