using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>How serious a message of a script is.</summary>
public enum ScriptLogLevel
{
    /// <summary>Every step, for finding a fault.</summary>
    Trace,
    /// <summary>Details for whoever works on the script.</summary>
    Debug,
    /// <summary>What the script did.</summary>
    Info,
    /// <summary>Something to look at; the script goes on.</summary>
    Warn,
    /// <summary>Something failed.</summary>
    Error
}

/// <summary>One message of a script, for the log of the program that runs it.</summary>
/// <param name="Level">How serious it is.</param>
/// <param name="Message">What happened, without the values.</param>
/// <param name="Fields">The values by name: <c>bool</c>, <c>long</c>, <c>double</c> or <c>string</c>, sorted by name.</param>
/// <param name="File">The source file that said it, or null.</param>
/// <param name="Line">Its line, counted from 1, or 0.</param>
public sealed record ScriptLogEntry(ScriptLogLevel Level, string Message,
    IReadOnlyList<KeyValuePair<string, object>> Fields, string? File, int Line);

/// <summary>
/// The module <c>log</c>: <c>import { log } from "log"</c>, then <c>log.info("rows read", { count = 3 })</c>.
/// Messages go to <see cref="LuaState.LogSink"/>, which the host sets. Without one they go nowhere. A script
/// cannot read the log or choose where it goes, so the module is there in every profile, also the hermetic one.
/// </summary>
public static class LogLib
{
    /// <summary>The name that programs import.</summary>
    internal const string ModuleName = "log";

    /// <summary>Makes the module. A source file of the same name comes first, so it is made only when none is found.</summary>
    internal static Value Module(LuaState L)
    {
        Table functions = Table.Library(5), module = Table.Library(1);
        foreach (ScriptLogLevel level in Enum.GetValues<ScriptLogLevel>())
            L.Register(functions, level.ToString().ToLowerInvariant(), (ref CallContext c) => Say(ref c, level));
        module.SetStr(ModuleName, functions);
        return Value.FromTable(module);
    }

    private static int Say(ref CallContext c, ScriptLogLevel level)
    {
        // Wrong arguments are an error with and without a log. Otherwise they would show up only in production.
        string message = c.CheckText(0);
        Table? given = c.IsNoneOrNil(1) ? null : c[1].O as Table ?? throw c.TypeError(1, "table of fields");
        if (c.L.LogSink is not { } sink) return c.Return();
        var fields = new List<KeyValuePair<string, object>>();
        if (given != null)
        {
            foreach (var (key, value) in given.Pairs())
                if (key.IsString && !value.IsNil) fields.Add(new(LuaText.Decode(key.AsString), Plain(c.L, value)));
            fields.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        }
        var at = c.L.GetCallerLocation(1);
        sink(new ScriptLogEntry(level, message, fields, at?.File, at?.Line ?? 0));
        return c.Return();
    }

    // Numbers stay numbers, so that a log can be searched for `count > 3`. Everything else is what tostring gives.
    private static object Plain(LuaState L, Value v) => v.Kind switch
    {
        ValueKind.Integer => v.I,
        ValueKind.Float => v.N,
        ValueKind.Boolean => v.AsBool,
        _ => LuaText.Decode(v.IsString ? v.AsString : L.ToStringMeta(v))
    };
}
