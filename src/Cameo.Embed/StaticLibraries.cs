using Cameo.Runtime;
using Cameo.Runtime.Vm;
using Cameo.Runtime.Syntax;

namespace Cameo.Embed;

/// <summary>Link function-only source modules before validation and bytecode lowering.
/// No import table or filesystem operation reaches the freestanding VM.</summary>
internal static class StaticLibraries
{
    internal static void Link(Chunk entry, string project, ISourceLanguage language)
    {
        var output = new List<Stat>();
        var bound = new HashSet<string>(StringComparer.Ordinal);
        bool pastImports = false;
        foreach (Stat statement in entry.Body.Stats)
        {
            if (statement is not CameoImportStat import) { pastImports = true; output.Add(statement); continue; }
            void Reject(string message) => throw new CameoCompileException(
                [new Diagnostic(entry.FileName, import.Line, import.Col, message)]);
            if (pastImports) Reject("Static imports must precede all entry declarations");
            if (import.Named == null || import.Named.Any(i => i.ExportName != i.LocalName.Name) ||
                import.Module.Split('.').Any(s => s.Length == 0 || s.Any(c => !char.IsLetterOrDigit(c) && c != '_')))
                Reject("Embed requires named imports without aliases from a dotted module");
            string relative = import.Module.Replace('.', Path.DirectorySeparatorChar);
            string? file = LibraryPaths.ForDirectory(project)
                .SelectMany(dir => new[] { Path.Combine(dir, relative + ".cameo"), Path.Combine(dir, relative, "init.cameo") })
                .FirstOrDefault(File.Exists);
            if (file == null) Reject($"Missing static library '{import.Module}'");
            string source = File.ReadAllText(file!);
            Chunk module = Parser.ParseCameo(source, file!);
            // Accept only an exact match. Flattening a private helper or a partial
            // selection would accidentally introduce bindings into the caller.
            var names = import.Named!.Select(i => i.ExportName).ToHashSet(StringComparer.Ordinal);
            if (module.CameoExports == null || !names.SetEquals(module.CameoExports.Select(x => x.Name)) ||
                names.Count != import.Named!.Count || module.Body.Stats.Count != names.Count + 1 ||
                module.Body.Stats[^1] is not ReturnStat ||
                module.Body.Stats.Take(names.Count).Any(s => s is not LocalFunctionStat fn ||
                    !names.Contains(fn.Name.Name) || !bound.Add(fn.Name.Name)))
                Reject($"Select all exports of a function-only static library exactly once: '{import.Module}'");
            // Check independently too, so a missing name cannot capture a
            // function that happened to be linked from a previous module.
            using var isolated = new ScriptEngine(new CameoRuntimeOptions
            {
                Libraries = Cameo.Runtime.Stdlib.CameoLibraries.Hermetic,
                FilePolicy = FilePolicy.DenyAll,
            }, language);
            var errors = isolated.Check(source, file!);
            if (errors.Count != 0) throw new CameoCompileException(errors);
            output.AddRange(module.Body.Stats.Take(names.Count));
        }
        entry.Body.Stats = output;
    }
}
