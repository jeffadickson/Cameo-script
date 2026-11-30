using Cameo.Runtime.Syntax;
using Cameo.Runtime.Types;

namespace Cameo;

/// <summary>Domain-specific diagnostic produced by a host LSP provider (1-based line and columns).</summary>
public sealed record LspHostDiagnostic(
    int Line,
    int StartCol,
    int EndCol,
    int Severity,
    string Code,
    string Source,
    string Message);

/// <summary>Domain-specific completion item contributed by a host LSP provider.</summary>
public sealed record LspHostCompletion(
    string Label,
    int Kind,
    string? Detail = null,
    string? Documentation = null);

/// <summary>Domain-specific definition location contributed by a host LSP provider (1-based line and columns).</summary>
public sealed record LspHostLocation(
    string Uri,
    int Line,
    int StartCol,
    int EndCol);

/// <summary>
/// Pluggable host extension point for <see cref="CameoLspServer"/> allowing domain toolchains
/// (e.g. hardware/PCB DSLs) to expose typed globals before static analysis and contribute
/// custom diagnostics, completions, hover markdown, and cross-file definitions.
/// </summary>
public interface ICameoLspHostProvider
{
    void ConfigureEngine(CameoEngine engine, string documentUri, string filePath);

    IReadOnlyList<LspHostDiagnostic> GetDiagnostics(
        string documentUri,
        string filePath,
        string text,
        Chunk? ast,
        CheckResult check) => [];

    IReadOnlyList<LspHostCompletion> GetCompletions(
        string documentUri,
        string filePath,
        string text,
        int line,
        int character) => [];

    string? ResolveHover(
        string documentUri,
        string filePath,
        string text,
        int line,
        int character) => null;

    LspHostLocation? ResolveDefinition(
        string documentUri,
        string filePath,
        string text,
        int line,
        int character) => null;
}
