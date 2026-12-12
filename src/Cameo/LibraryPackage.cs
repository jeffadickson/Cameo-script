using System.IO.Compression;
using System.Text;
using Cameo.Runtime;

namespace Cameo;

/// <summary>Offline, single-source packages. All dependencies must already be present.</summary>
public static class LibraryPackage
{
    private const int MaxSource = 8 * 1024 * 1024;
    private const int MaxMetadata = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Write a checked package next to its final destination and publish without replacement.</summary>
    public static string Pack(string project, string name, string destination)
    {
        string path = LibraryApi.Find(project, name);
        Check(project, name, path);
        string output = Path.GetFullPath(destination);
        string pending = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var archive = ZipFile.Open(pending, ZipArchiveMode.Create))
            {
                Write(archive, "library.json", LibraryManifest.Read(path, name).ToJson(), MaxMetadata);
                Write(archive, "source.cameo", File.ReadAllText(path), MaxSource);
            }
            File.Move(pending, output);
            return output;
        }
        finally { File.Delete(pending); }
    }

    private static void Write(ZipArchive archive, string name, string text, int limit)
    {
        byte[] bytes = Utf8.GetBytes(text);
        if (bytes.Length > limit) throw new InvalidDataException($"{name} exceeds {limit} bytes");
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    // Read only fixed entries. Neither archive paths nor declared uncompressed
    // sizes control destination names or unbounded allocation.
    private static string Read(ZipArchive archive, string name, int limit)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"Missing {name}");
        if (entry.Length > limit) throw new InvalidDataException($"Oversized {name}");
        using var stream = entry.Open();
        byte[] bytes = new byte[(int)entry.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException($"Incorrect length for {name}");
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException e) { throw new InvalidDataException($"Invalid UTF-8 in {name}", e); }
    }

    private static void Check(string project, string name, string file)
    {
        var errors = LibraryCheck.ValidateSource(project, name, file, true);
        if (errors.Count > 0) throw new InvalidDataException(errors[0].ToString());
    }

    /// <summary>Validate before publishing a new module directory. Never replace an existing module.</summary>
    public static string Install(string project, string package)
    {
        if (!Directory.Exists(project)) throw new DirectoryNotFoundException(project);
        if (new FileInfo(package).Length > MaxSource + 2 * MaxMetadata)
            throw new InvalidDataException("Package exceeds size limit");
        using var archive = ZipFile.OpenRead(package);
        if (archive.Entries.Count != 2) throw new InvalidDataException("Expected exactly two package entries");
        var metadata = LibraryManifest.Parse(Read(archive, "library.json", MaxMetadata));
        string source = Read(archive, "source.cameo", MaxSource);
        if (LibraryCatalog.Resolve(project, metadata.Name) != null)
            throw new IOException($"Module '{metadata.Name}' already exists");

        string[] parts = metadata.Name.Split('.');
        string parent = Path.GetFullPath(project);
        foreach (string part in new[] { ".cameo", "lib" }.Concat(parts.SkipLast(1)))
        {
            parent = Path.Combine(parent, part);
            if ((Directory.CreateDirectory(parent).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Cannot install through a linked directory: {parent}");
        }
        string target = Path.Combine(parent, parts[^1]);
        string staging = Path.Combine(parent, ".stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            string file = Path.Combine(staging, "init.cameo");
            File.WriteAllText(file, source, Utf8);
            File.WriteAllText(file + ".json", metadata.ToJson(), Utf8);
            Check(project, metadata.Name, file);
            Directory.Move(staging, target);
            return target;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }
}
