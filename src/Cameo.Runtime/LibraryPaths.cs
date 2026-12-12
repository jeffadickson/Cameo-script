namespace Cameo.Runtime;

/// <summary>Ordered, project-local search roots shared by tools and execution.</summary>
public static class LibraryPaths
{
    /// <summary>The entry directory wins over source libraries and installed packages.</summary>
    public static string[] ForDirectory(string directory)
    {
        string root = Path.GetFullPath(directory);
        return [root, Path.Combine(root, "lib"), Path.Combine(root, ".cameo", "lib")];
    }
}
