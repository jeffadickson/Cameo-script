using Cameo.Runtime;

namespace Cameo;

/// <summary>Discovers source modules in the same order as file execution.</summary>
public static class LibraryCatalog
{
    /// <summary>Resolve a dotted source name, preferring a file to a directory initializer.</summary>
    public static string? Resolve(string project, string name)
    {
        if (!IsName(name)) return null;
        string relative = name.Replace('.', Path.DirectorySeparatorChar);
        foreach (string dir in LibraryPaths.ForDirectory(project))
        {
            string path = Path.Combine(dir, relative);
            if (File.Exists(path + ".cameo")) return path + ".cameo";
            string init = Path.Combine(path, "init.cameo");
            if (File.Exists(init)) return init;
        }
        return null;
    }

    /// <summary>Each namespace component must be an identifier, never a file path.</summary>
    public static bool IsName(string name) => name.Split('.').All(part =>
        part.Length > 0 && (char.IsAsciiLetter(part[0]) || part[0] == '_') &&
        part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));

    /// <summary>Index project files and library trees without traversing linked directories.</summary>
    public static SortedDictionary<string, string> List(string project)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string dir in LibraryPaths.ForDirectory(project))
        {
            if (!Directory.Exists(dir)) continue;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = dir != Path.GetFullPath(project),
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden,
                MaxRecursionDepth = 32,
            };
            foreach (string file in Directory.EnumerateFiles(dir, "*.cameo", options))
            {
                string relative = Path.GetRelativePath(dir, file);
                string name = relative[..^6].Replace(Path.DirectorySeparatorChar, '.');
                if (name.EndsWith(".init", StringComparison.Ordinal)) name = name[..^5];
                if (IsName(name) && Resolve(project, name) is string resolved)
                    result[name] = resolved;
            }
        }
        return result;
    }
}
