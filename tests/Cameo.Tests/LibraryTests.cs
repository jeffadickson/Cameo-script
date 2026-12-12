using Cameo.Runtime;
using CsCheck;
using Xunit;

namespace Cameo.Tests;

/// <summary>Isolated module roots exercise the public engine just like a host.</summary>
public sealed class LibraryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("cameo-lib-").FullName;
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData("lib/wave.cameo", 2)]
    [InlineData("wave.cameo", 1)]
    [InlineData(".cameo/lib/wave.cameo", 3)]
    public void FileRootsHaveStablePrecedence(string relative, int expected)
    {
        Source(".cameo/lib/wave.cameo", "export let hz = 3");
        if (expected < 3) Source("lib/wave.cameo", "export let hz = 2");
        Source(relative, $"export let hz = {expected}");
        string entry = Source("main.cameo", "use wave\nreturn wave.hz");
        using var engine = CameoEngine.CreateHermetic();
        Assert.Empty(engine.CheckFile(entry));
        Assert.Equal(expected, engine.RunFile(entry)[0].I);
    }

    [Fact]
    public void NamespaceInitializersAndCatalogMatchExecution()
    {
        string init = Source("lib/eng/wave/init.cameo", "export let hz = 42");
        Assert.Equal(init, LibraryCatalog.List(root)["eng.wave"]);
        Assert.Null(LibraryCatalog.Resolve(root, "../eng.wave"));
        string file = Source("lib/eng/wave.cameo", "export let hz = 43");
        Assert.Equal(file, LibraryCatalog.List(root)["eng.wave"]);
        using var engine = CameoEngine.CreateHermetic();
        Assert.Equal(43, engine.RunFile(Source("main.cameo", "use eng.wave\nreturn wave.hz"))[0].I);
        var result = CameoCommands.Execute(new CameoLibListCommand(root), TextWriter.Null, TextWriter.Null);
        Assert.Contains("eng.wave\t" + file, result.Text);
        Assert.NotNull(CameoCommands.Parse(["lib", "list", ".", "extra"]).Error);
    }

    [Fact]
    public void ExportInspectionNeverRunsInitializers()
    {
        string file = Source("lib/api.cameo", """
            // export let fake = 2
            let hidden = 1
            export type Frequency = number
            export fn sample() -> number { return hidden }
            error("must not execute")
            """);
        var exports = LibraryApi.Read(file);
        Assert.Equal(["Frequency", "sample"], exports.Select(x => x.Name));
        Assert.False(exports[0].HasRuntimeValue);
        Assert.Equal(4, exports[1].Line);
        Assert.True(exports[1].HasRuntimeValue);
        Assert.NotNull(CameoCommands.Parse(["lib", "exports", "../api"]).Error);
    }

    [Fact]
    public void DependenciesAreCheckedTransitivelyAndCyclesAreRejected()
    {
        Source("lib/baseRate.cameo", "export let hz = 42");
        Source("lib/eng/rate.cameo", "use baseRate\nexport let hz = baseRate.hz");
        string entry = Source("main.cameo", "use eng.rate\nreturn rate.hz");
        using var engine = CameoEngine.CreateHermetic();
        Assert.Equal(42, engine.RunFile(entry)[0].I);
        Source("lib/baseRate.cameo", "use eng.rate\nexport let hz = rate.hz");
        using var cycle = CameoEngine.CreateHermetic();
        Assert.Contains(cycle.CheckFile(entry), d => d.Message.Contains("cyclic import"));
    }

    [Fact]
    public void StaticLinkingProducesAnImageWithoutRuntimeImports()
    {
        Source("lib/gain.cameo", "export fn twice(x: integer) -> integer { return x * 2 }");
        string entry = Source("main.cameo", "use gain { twice }\nexport fn sample(x: integer) -> integer { return twice(x) }");
        var image = Embed.EmbedCompiler.CompileFile(entry);
        Assert.True(image.Success, string.Join("\n", image.Diagnostics));
        Source("lib/gain.cameo", "export let twice = 2");
        Assert.False(Embed.EmbedCompiler.CompileFile(entry).Success);
        Source("lib/gain.cameo", "export fn twice(x: integer) -> integer { return helper(x) }");
        Source("lib/other.cameo", "export fn helper(x: integer) -> integer { return x }");
        Source("main.cameo", "use other { helper }\nuse gain { twice }\nexport fn sample(x: integer) -> integer { return twice(x) }");
        Assert.False(Embed.EmbedCompiler.CompileFile(entry).Success);
    }

    [Fact]
    public void GeneratedVersionPinsRoundTripAndTruncatedMetadataFails()
    {
        Gen.Int[0, 65535].Sample(n =>
        {
            string version = $"1.{n}.0";
            string text = Manifest.Replace("1.2.0", version);
            Assert.Equal(version, LibraryManifest.Parse(LibraryManifest.Parse(text).ToJson()).Version);
            Assert.Throws<InvalidDataException>(() => LibraryManifest.Parse(text[..(n % text.Length)]));
            Assert.False(LibraryCatalog.IsName($"eng.{n}.gain"));
        }, iter: 128, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    private const string Manifest = """
        {"name":"gain","version":"1.2.0","description":"Apply gain","dependencies":{}}
        """;

    [Fact]
    public void ManifestRequiresExactPinsAndMatchingIdentity()
    {
        var data = LibraryManifest.Parse(Manifest, "gain");
        Assert.Equal("1.2.0", LibraryManifest.Parse(data.ToJson()).Version);
        Assert.Throws<InvalidDataException>(() => LibraryManifest.Parse(Manifest, "other"));
        foreach (string json in new[] { "null", "{}", "{", Manifest.Replace("1.2.0", "1.*"),
            Manifest.Replace("{}", "{\"gain\":\"1.0.0\"}"), Manifest.Replace("{}", "{\"foo\":null}"),
            Manifest.Replace("gain\"", "../gain\""), Manifest.Replace("\"version\"", "\"unknown\"") })
            Assert.Throws<InvalidDataException>(() => LibraryManifest.Parse(json));
    }

    [Fact]
    public void NamespaceSegmentsMustEachBeCompleteIdentifiers()
    {
        Assert.True(LibraryCatalog.IsName("_eng.wave_form2"));
        foreach (string invalid in new[] { "eng.2bad", "eng..wave", "eng.wave!", ".wave", "eng." })
            Assert.False(LibraryCatalog.IsName(invalid), invalid);
    }

    [Fact]
    public void CatalogOmitsHiddenOrLinkedSourceFiles()
    {
        string real = Source("lib/normal.cameo", "export let hz = 42");
        if (OperatingSystem.IsWindows())
        {
            string hidden = Source("lib/extra.cameo", "export let hz = 43");
            File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        }
        else File.CreateSymbolicLink(Path.Combine(root, "lib", "extra.cameo"), real);
        var catalog = LibraryCatalog.List(root);
        Assert.Contains("normal", catalog.Keys);
        Assert.DoesNotContain("extra", catalog.Keys);
    }

    [Fact]
    public void CheckValidatesSourceAndExactTransitivePinsWithoutRunning()
    {
        Source("lib/gain.cameo", "export let hz = 42");
        Source("lib/gain.cameo.json", Manifest);
        Source("lib/wave.cameo", "use gain\nexport let hz = gain.hz");
        string wave = Manifest.Replace("gain", "wave").Replace("{}", "{\"gain\":\"1.2.0\"}");
        Source("lib/wave.cameo.json", wave);
        Assert.Empty(LibraryCheck.Validate(root, "wave"));
        Source("lib/gain.cameo.json", Manifest.Replace("1.2.0", "2.0.0"));
        Assert.Throws<InvalidDataException>(() => LibraryCheck.Validate(root, "wave"));
        Source("lib/gain.cameo.json", Manifest);
        Source("lib/gain.cameo", "export let hz: integer = \"oops\"");
        Assert.NotEmpty(LibraryCheck.Validate(root, "wave"));
        Source("lib/gain.cameo", "let privateOnly = 1");
        Assert.Throws<InvalidDataException>(() => LibraryCheck.Validate(root, "gain"));
    }

    [Fact]
    public void MarkdownIncludesDocumentedSignaturesButNoBodies()
    {
        Source("lib/api.cameo", """
            let hidden = 3
            // Convert a count.
            export fn scale(x: integer) -> integer { return x * hidden }
            """);
        string md = LibraryDocs.Markdown(root, "api");
        Assert.Contains("Convert a count.", md);
        Assert.Contains("export fn scale(x: integer) -> integer", md);
        Assert.DoesNotContain("hidden", md);
        Assert.Equal(md, LibraryDocs.Markdown(root, "api"));
    }

    [Fact]
    public void OfflineCliRequiresDependenciesBeforePublishing()
    {
        Source("lib/gain.cameo", "export let hz = 42");
        Source("lib/gain.cameo.json", Manifest);
        Source("lib/wave.cameo", "use gain\nexport let hz = gain.hz");
        Source("lib/wave.cameo.json", Manifest.Replace("gain", "wave").Replace("{}", "{\"gain\":\"1.2.0\"}"));
        string dest = Directory.CreateDirectory(Path.Combine(root, "consumer")).FullName;
        string wave = Path.Combine(root, "wave.cameopkg");
        string gain = Path.Combine(root, "gain.cameopkg");
        static int Run(params string[] args)
        {
            var parsed = CameoCommands.Parse(args);
            Assert.Null(parsed.Error);
            return CameoCommands.Execute(parsed.Command, TextWriter.Null, TextWriter.Null).ExitCode;
        }
        Assert.Equal(0, Run("lib", "pack", "wave", wave, root));
        Assert.NotEqual(0, Run("lib", "install", wave, dest));
        Assert.Null(LibraryCatalog.Resolve(dest, "wave"));
        Assert.Equal(0, Run("lib", "pack", "gain", gain, root));
        Assert.Equal(0, Run("lib", "install", gain, dest));
        Assert.Equal(0, Run("lib", "install", wave, dest));
        Assert.Equal(0, Run("lib", "check", "wave", dest));
        Assert.NotNull(CameoCommands.Parse(["lib", "pack", "wave"]).Error);
        Assert.NotNull(CameoCommands.Parse(["lib", "install"]).Error);
    }

    [Fact]
    public void PackageInstallsOfflineAndNeverReplacesAnExistingModule()
    {
        Source("lib/eng/gain.cameo", "export let hz = 42");
        Source("lib/eng/gain.cameo.json", Manifest.Replace("gain", "eng.gain"));
        string first = LibraryPackage.Pack(root, "eng.gain", Path.Combine(root, "gain.cameopkg"));
        string second = LibraryPackage.Pack(root, "eng.gain", Path.Combine(root, "copy.cameopkg"));
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
        Assert.Throws<IOException>(() => LibraryPackage.Pack(root, "eng.gain", first));
        string entry = Source("user/main.cameo", "use eng.gain\nreturn gain.hz");
        string project = Path.GetDirectoryName(entry)!;
        string destination = LibraryPackage.Install(project, first);
        Assert.Throws<IOException>(() => LibraryPackage.Install(project, first));
        Assert.Equal(Path.Combine(destination, "init.cameo"), LibraryCatalog.Resolve(project, "eng.gain"));
        using var engine = CameoEngine.CreateHermetic();
        Assert.Equal(42, engine.RunFile(entry)[0].I);
    }

    [Fact]
    public void InvalidPackageLeavesNoPublishedModule()
    {
        string package = Path.Combine(root, "bad.cameopkg");
        using (var zip = System.IO.Compression.ZipFile.Open(package, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("library.json").Open())) writer.Write(Manifest);
            using (var writer = new StreamWriter(zip.CreateEntry("source.cameo").Open())) writer.Write("export let x: integer = \"wrong\"");
        }
        Assert.Throws<InvalidDataException>(() => LibraryPackage.Install(root, package));
        Assert.Null(LibraryCatalog.Resolve(root, "gain"));
        Assert.Throws<InvalidDataException>(() => LibraryPackage.Install(root, Source("broken.cameopkg", "broken")));
    }

    private string Source(string relative, string source)
    {
        string path = Path.GetFullPath(relative, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
        return path;
    }

    [Fact]
    public void UseSharesImportSemantics()
    {
        Source("eng/wave.cameo", "export let hz = 42");
        using var engine = CameoEngine.CreateHermetic(modulePaths: [root]);
        var result = engine.RunString("""
            use eng.wave
            use eng.wave as wf
            use eng.wave { hz as rate }
            let use = 1
            return wave.hz + wf.hz + rate + use
            """);
        Assert.Equal(127, result[0].I);
    }

    [Theory]
    [InlineData("use eng.wave {}")]
    [InlineData("use eng.wave as")]
    [InlineData("use eng..wave")]
    [InlineData("use eng.wave { missing }")]
    public void BadUseIsDiagnosed(string source)
    {
        Source("eng/wave.cameo", "export let hz = 42");
        using var engine = CameoEngine.CreateHermetic(modulePaths: [root]);
        Assert.NotEmpty(engine.Check(source));
    }
}
