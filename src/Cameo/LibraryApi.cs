using Cameo.Runtime.Syntax;

namespace Cameo;

/// <summary>Location of an explicit export. Types without a value are retained.</summary>
public sealed record LibraryExport(string Name, int Line, int Column, bool HasRuntimeValue);

/// <summary>Read public module declarations without running initializers.</summary>
public static class LibraryApi
{
    /// <summary>Return the public surface in declaration order, including type-only exports.</summary>
    public static LibraryExport[] Read(string path)
    {
        Chunk chunk = Parser.ParseCameo(File.ReadAllText(path), path);
        return (chunk.CameoExports ?? []).Select(item =>
            new LibraryExport(item.Name, item.Line, item.Col, item.HasRuntimeValue)).ToArray();
    }

    /// <summary>Look up a module in the project or report a missing source file.</summary>
    public static string Find(string project, string module) =>
        LibraryCatalog.Resolve(project, module) ?? throw new FileNotFoundException($"Module '{module}' not found in {project}");
}
