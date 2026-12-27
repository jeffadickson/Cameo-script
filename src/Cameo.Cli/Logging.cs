using System.Globalization;
using System.Text;
using Cameo.Runtime.Stdlib;
using LogForge.StaticLogger;

namespace Cameo.Cli;

/// <summary>Sends what scripts say with the module <c>log</c> through LogForge.</summary>
internal static class Logging
{
    /// <summary>Opens the log that the options ask for. Returns what is wrong with them, or null.</summary>
    public static CameoDiagnostic? Start(CameoLogOptions options, out Action<ScriptLogEntry>? sink)
    {
        sink = null;
        if (options.File is { } file)
        {
            // LogForge writes in the background, where nobody would see that the file cannot be written.
            try { File.Open(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite).Dispose(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return new("CAMEOCLI003", "The log cannot be written: " + e.Message, file);
            }
        }
        Log.Configure(c =>
        {
            c.Application = "cameo";
            c.MinimumLevel = Level(options.Level);
            c.FilePath = options.File;
            c.HttpEndpoint = options.To;
        });
        Log.InstallProcessExitFlush();
        if (options.Print || (options.File == null && options.To == null)) Log.AddSink(Print);
        sink = Say;
        return null;
    }

    private static StaticLogLevel Level(ScriptLogLevel level) => level switch
    {
        ScriptLogLevel.Trace => StaticLogLevel.Trace,
        ScriptLogLevel.Debug => StaticLogLevel.Debug,
        ScriptLogLevel.Warn => StaticLogLevel.Warn,
        ScriptLogLevel.Error => StaticLogLevel.Error,
        _ => StaticLogLevel.Info
    };

    private static void Say(ScriptLogEntry entry)
    {
        var fields = new List<LogField>();
        if (entry.File is { } file) { fields.Add(("file", file)); fields.Add(("line", entry.Line)); }
        foreach (var (name, value) in entry.Fields)
            fields.Add(value switch { bool b => (name, b), long n => (name, n), double d => (name, d), _ => (name, value.ToString()) });
        ReadOnlySpan<LogField> all = fields.ToArray();
        switch (entry.Level)
        {
            case ScriptLogLevel.Trace: Log.Trace(entry.Message, all); break;
            case ScriptLogLevel.Debug: Log.Debug(entry.Message, all); break;
            case ScriptLogLevel.Warn: Log.Warn(entry.Message, all); break;
            case ScriptLogLevel.Error: Log.Error(entry.Message, all); break;
            default: Log.Info(entry.Message, all); break;
        }
    }

    // 09:46:53.852 warn  stock.cameo:7: no price  item=ink
    private static void Print(StaticLogRecord record)
    {
        var text = new StringBuilder(record.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ').Append(record.Level.ToString().ToLowerInvariant().PadRight(5)).Append(' ');
        if (record.Properties.TryGetValue("file", out object? file) && record.Properties.TryGetValue("line", out object? line))
            text.Append(file).Append(':').Append(line).Append(": ");
        text.Append(record.Message);
        foreach (var (name, value) in record.Properties)
            if (name is not ("file" or "line")) text.Append("  ").Append(name).Append('=').Append(value is bool yes ? (yes ? "true" : "false") : Convert.ToString(value, CultureInfo.InvariantCulture));
        Console.Error.WriteLine(text);
    }
}
