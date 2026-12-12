using Cameo.Runtime;
using Cameo.Runtime.Syntax;

namespace Cameo;

/// <summary>Offline validation of a module and its declared package dependencies.</summary>
public static class LibraryCheck
{
    /// <summary>Check source and exact dependency identities without executing top-level code.
    /// Set requireManifest for distributable libraries. Unpackaged source remains supported.</summary>
    public static IReadOnlyList<Diagnostic> Validate(string project, string name, bool requireManifest = false)
    {
        return ValidateSource(project, name, LibraryApi.Find(project, name), requireManifest);
    }

    // Installation checks a staged file against the actual project's dependencies.
    internal static IReadOnlyList<Diagnostic> ValidateSource(string project, string name, string path, bool requireManifest)
    {
        if (File.Exists(path + ".json") || requireManifest)
            CheckPins(name, path, null, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        if (LibraryApi.Read(path).Length == 0)
            throw new InvalidDataException($"Library '{name}' needs an explicit export");
        using var engine = CameoEngine.CreateHermetic(modulePaths: LibraryPaths.ForDirectory(project));
        engine.Runtime.StrictCheck = true;
        return engine.Check(File.ReadAllText(path), path);

        void CheckPins(string module, string file, string? required, HashSet<string> active,
            Dictionary<string, string> checkedVersions)
        {
            if (!active.Add(module)) throw new InvalidDataException($"Dependency cycle at '{module}'");
            if (active.Count > 64) throw new InvalidDataException("Library dependency depth exceeds 64");
            if (!checkedVersions.TryGetValue(module, out string? version))
            {
                var metadata = LibraryManifest.Read(file, module);
                version = metadata.Version;
                var chunk = Parser.ParseCameo(File.ReadAllText(file), file);
                var imports = chunk.Body.Stats.OfType<CameoImportStat>().Select(i => i.Module)
                    .Where(n => n is not ("units" or "SharpUnits" or "sharpunits" or "safenum"))
                    .ToHashSet(StringComparer.Ordinal);
                if (!imports.SetEquals(metadata.Dependencies.Keys))
                    throw new InvalidDataException($"Declared dependencies of '{module}' must match its top-level imports");
                foreach (var (dependency, pin) in metadata.Dependencies)
                    CheckPins(dependency, LibraryApi.Find(project, dependency), pin, active, checkedVersions);
                checkedVersions.Add(module, version);
            }
            if (required != null && version != required)
                throw new InvalidDataException($"'{module}' requires {required}, found {version}");
            active.Remove(module);
        }
    }
}

public static partial class CameoCommands
{
    private static CameoCommandResult CheckLibrary(CameoLibCheckCommand request)
    {
        var errors = LibraryCheck.Validate(request.Project, request.Module);
        return errors.Count == 0 ? new(0, [], $"Checked {request.Module}\n") :
            new(1, errors.Select(ConvertDiagnostic).ToArray());
    }
}
