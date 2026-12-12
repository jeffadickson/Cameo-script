using Cameo.Runtime;
using Cameo.Runtime.Debugging;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using Xunit;
using Xunit.Abstractions;

namespace Cameo.Tests;

/// <summary>Measure executable source lines from the VM line tables, independently of Coverlet.</summary>
public sealed class ReportTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("report")]
    [InlineData("presentation")]
    [InlineData("cookbook")]
    [InlineData("30-async-reports")]
    public void ReportExamplesExerciseExecutableLines(string name)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Cameo.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var examples = Path.Combine(root.FullName, "examples");
        bool scheduled = name == "30-async-reports";
        var module = Path.Combine(examples, scheduled || name == "cookbook" ? "" : "lib", name + ".cameo");
        var lines = new HashSet<int>();
        var hit = new HashSet<int>();
        void Collect(Proto p)
        {
            for (int pc = 0; pc < p.Code.Length; pc++)
                if (p.LineOf(pc) > 0) lines.Add(p.LineOf(pc));
            foreach (var child in p.Protos) Collect(child);
        }

        // Only the async batch needs the cooperative scheduler.
        string[] scripts = scheduled ? [name + ".cameo"]
            : ["29-report-generation.cameo", "report-tests.cameo", "presentation-tests.cameo", "cookbook.cameo"];
        var libraries = scheduled ? CameoLibraries.Sandboxed : CameoLibraries.Hermetic;
        foreach (string file in scripts)
        {
            using var engine = new CameoEngine(new CameoRuntimeOptions { Libraries = libraries, ModulePaths = [examples] });
            engine.State.Stdout = TextWriter.Null;
            if (lines.Count == 0) Collect(engine.Runtime.CompileFile(module));
            var debugger = Debugger.Attach(engine.State);
            debugger.SetBreakpoints(module, lines);
            debugger.Stopped += _ =>
            {
                try { hit.Add(debugger.StackTrace()[0].Line); }
                finally { debugger.Continue(); }
            };
            engine.Runtime.RunFile(Path.Combine(examples, file));
        }

        Assert.NotEmpty(hit);
        output.WriteLine($"{name}.cameo executable lines {hit.Count}/{lines.Count}. Misses {string.Join(",", lines.Except(hit).Order())}");
    }
}
