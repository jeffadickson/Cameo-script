using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cameo;

/// <summary>Exact, offline package metadata next to a Cameo source file.</summary>
public sealed record LibraryManifest(string Name, string Version, string Description,
    SortedDictionary<string, string> Dependencies)
{
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true,
    };

    /// <summary>Read the adjacent manifest and verify its logical name and pins.</summary>
    public static LibraryManifest Read(string source, string expected) =>
        Parse(File.ReadAllText(source + ".json"), expected);

    /// <summary>Decode a manifest without creating files or evaluating module code.</summary>
    public static LibraryManifest Parse(string json, string? expected = null)
    {
        LibraryManifest? data;
        try { data = JsonSerializer.Deserialize<LibraryManifest>(json, Format); }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid Cameo manifest: {ex.Message}", ex); }
        static bool Pinned(string? version) => version != null &&
            System.Version.TryParse(version, out var v) && v.Build >= 0 && v.Revision < 0 && v.ToString() == version;
        if (data == null || !LibraryCatalog.IsName(data.Name) || expected != null && data.Name != expected ||
            !Pinned(data.Version) || string.IsNullOrWhiteSpace(data.Description) ||
            data.Dependencies.Any(p => !LibraryCatalog.IsName(p.Key) || p.Key == data.Name || !Pinned(p.Value)))
            throw new InvalidDataException($"Invalid library name, description or exact version for '{expected ?? data?.Name}'");
        return data with { Dependencies = new(data.Dependencies, StringComparer.Ordinal) };
    }

    /// <summary>Canonical JSON with dependency names in ordinal order.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Format);
}
