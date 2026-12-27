using Cameo;
using Cameo.Runtime.Stdlib;
using Xunit;

namespace Cameo.Tests;

/// <summary>The module <c>log</c>, from the script to the sink of the host.</summary>
public sealed class LogTests
{
    private static List<ScriptLogEntry> Run(string source, bool hermetic = false)
    {
        var said = new List<ScriptLogEntry>();
        using CameoEngine engine = hermetic ? CameoEngine.CreateHermetic() : new CameoEngine();
        engine.State.LogSink = entry => { lock (said) said.Add(entry); };
        engine.RunString(source, "stock.cameo");
        return said;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_message_has_its_level_its_fields_and_its_line(bool hermetic)
    {
        ScriptLogEntry entry = Assert.Single(Run("import { log } from \"log\"\n\nlog.warn(\"kein Preis für Tinte\", { item = \"Tinte ü\", count = 3, share = 0.5, urgent = true, gone = nil })", hermetic));
        Assert.Equal(ScriptLogLevel.Warn, entry.Level);
        Assert.Equal("kein Preis für Tinte", entry.Message);
        Assert.Equal(("stock.cameo", 3), (entry.File, entry.Line));
        Assert.Equal([new("count", 3L), new("item", "Tinte ü"), new("share", 0.5), new("urgent", true)], entry.Fields);
    }

    [Fact]
    public void Every_level_arrives_in_order() =>
        Assert.Equal(Enum.GetValues<ScriptLogLevel>(), Run("""
            import { log } from "log"
            log.trace("a") log.debug("b") log.info("c") log.warn("d") log.error("e")
            """).Select(e => e.Level));

    [Fact]
    public void A_value_that_is_neither_number_nor_text_is_written_as_tostring_does()
    {
        ScriptLogEntry entry = Assert.Single(Run("""
            import { log } from "log"
            record Point { x: integer }
            log.info("moved", { to = Point { x = 3 } })
            """, hermetic: true));
        Assert.Equal("Point { x = 3 }", Assert.Single(entry.Fields).Value);
    }

    [Fact]
    public void Without_a_log_the_script_runs_and_wrong_arguments_are_still_errors()
    {
        using var engine = new CameoEngine();
        engine.RunString("import { log } from \"log\" log.info(\"nobody listens\", { n = 1 })");
        Assert.Contains("table of fields", Assert.ThrowsAny<Exception>(() => engine.RunString("let l = require(\"log\") as any\nl.log.info(\"x\", 5)")).Message);
    }

    [Theory]
    [InlineData("log.shout(\"x\")")]
    [InlineData("log.info(3)")]
    [InlineData("log.info(\"x\", \"y\")")]
    public void The_checker_knows_the_module(string call)
    {
        using var engine = new CameoEngine();
        Assert.NotEmpty(engine.Check("import { log } from \"log\"\n" + call));
    }

    [Fact]
    public void Log_without_the_import_is_the_logarithm()
    {
        using var engine = new CameoEngine();
        Assert.Equal(0.0, engine.RunString("return log(1.0)")[0].AsDouble);
    }

    [Fact]
    public void A_file_of_that_name_comes_first()
    {
        string folder = Directory.CreateTempSubdirectory("cameo-log").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "log.cameo"), "export fn hello() -> string { return \"mine\" }");
            File.WriteAllText(Path.Combine(folder, "main.cameo"), "import { hello } from \"log\"\nreturn hello()");
            using var engine = new CameoEngine();
            Assert.Equal("mine", engine.RunFile(Path.Combine(folder, "main.cameo"))[0].AsString);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Parallel_workers_use_the_same_log() =>
        Assert.Equal(20, Run("""
            fn work(i: integer) -> integer {
                let l = require("log") as any
                l.log.info("worked", { i = i })
                return i
            }
            let done = parallel.map([i for i in 1..=20], work)
            """).Count);

    [Fact]
    public void The_options_are_parsed_for_run_and_eval()
    {
        var run = Assert.IsType<CameoRunCommand>(CameoCommands.Parse(["run", "--log", "--log-file", "a.log", "--log-to", "http://localhost:5177", "--log-level", "Debug", "a.cameo"]).Command);
        Assert.Equal(new CameoLogOptions(true, "a.log", "http://localhost:5177", ScriptLogLevel.Debug), run.Log);
        Assert.Null(Assert.IsType<CameoRunCommand>(CameoCommands.Parse(["a.cameo", "--log"]).Command).Log);
        Assert.Equal(new CameoLogOptions(File: "a.log"), Assert.IsType<CameoEvalCommand>(CameoCommands.Parse(["--log-file", "a.log", "-e", "print(1)"]).Command).Log);
        foreach (string[] bad in new[] { new[] { "--log-level", "loud" }, ["--log-to", "ftp://x"], ["--log-to", "x"], ["--log-file", " "], ["--log-file"] })
            Assert.NotNull(CameoCommands.Parse(["run", .. bad, .. bad.Length > 1 ? new[] { "a.cameo" } : []]).Error);
    }
}
