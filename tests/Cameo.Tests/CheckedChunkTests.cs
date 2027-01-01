using Cameo.Runtime;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

/// <summary>Managed host contract for CAMEO-HOST-CHECKED-001.</summary>
public class CheckedChunkTests
{
    // Count just the requested source, excluding standard declarations.
    private sealed class CountingLanguage : ISourceLanguage
    {
        public int Calls;
        public string Name => CameoLanguage.Instance.Name;
        public string SourceExtension => CameoLanguage.Instance.SourceExtension;
        public bool UsesTaggedResults => CameoLanguage.Instance.UsesTaggedResults;
        public Cameo.Runtime.Syntax.Chunk Parse(string source, string fileName)
        {
            if (fileName == "count.cameo") Calls++;
            return CameoLanguage.Instance.Parse(source, fileName);
        }
    }

    [Fact]
    public void The_host_source_is_parsed_exactly_once()
    {
        var language = new CountingLanguage();
        using var engine = new ScriptEngine(null, language);
        var prepared = engine.PrepareChecked("return 42", "count.cameo");
        Assert.NotNull(prepared.Program);
        Assert.Equal(42, Assert.Single(prepared.Program.Run()).I);
        Assert.Equal(1, language.Calls);
    }

    [Fact]
    public void Preparation_preserves_symbols_and_executes_only_the_emitted_program()
    {
        using var engine = new CameoEngine();
        int calls = 0;
        engine.Register("nextValue", (Func<int>)(() => ++calls));
        var (ast, result, program) = engine.PrepareChecked("let value = nextValue()\nreturn value + 40", "chapter.cameo");
        Assert.True(result.Ok);
        Assert.NotNull(ast);
        Assert.Equal("chapter.cameo", ast.FileName);
        Assert.NotEmpty(result.Symbols!);
        Assert.NotNull(program);
        Assert.Equal(0, calls);

        // IDEs may edit their analysis after preparation. It is never
        // consulted by Run, including on a second invocation.
        ast.Body.Stats.Clear();
        Assert.Equal(41, Assert.Single(program.Run()).I);
        Assert.Equal(42, Assert.Single(program.Run()).I);
    }

    [Theory]
    [InlineData("let x =", false)]
    [InlineData("let x: integer = true\nlet y: string = 4", true)]
    public void Failure_preserves_analysis_even_when_ordinary_type_checks_are_disabled(string source, bool parsed)
    {
        using var reference = new CameoEngine();
        var expected = reference.Analyze(source, "bad.cameo");
        using var engine = CameoEngine.CreateHermetic(typeCheck: false);
        var (ast, result, program) = engine.PrepareChecked(source, "bad.cameo");
        Assert.Equal(parsed, ast is not null);
        Assert.False(result.Ok);
        Assert.Equal(expected.Result.Errors.Select(e => e.ToString()), result.Errors.Select(e => e.ToString()));
        Assert.Null(program);
    }

    [Fact]
    public void Checked_programs_cannot_be_constructed_or_subclassed_by_hosts()
    {
        Assert.True(typeof(ScriptEngine.CheckedChunk).IsSealed);
        Assert.Empty(typeof(ScriptEngine.CheckedChunk).GetConstructors());
    }

    [Fact]
    public void Checked_run_obeys_the_engine_budget()
    {
        using var engine = CameoEngine.CreateHermetic(maxSteps: 1000);
        var prepared = engine.PrepareChecked("while true { }");
        Assert.NotNull(prepared.Program);
        Assert.Throws<LuaAbortException>(() => prepared.Program.Run());
    }
}
