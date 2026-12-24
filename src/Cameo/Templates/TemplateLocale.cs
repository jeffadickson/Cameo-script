using System.Globalization;

namespace Cameo.Templates;

/// <summary>Explicit presentation locale. No process or thread culture is modified.</summary>
internal sealed class TemplateLocale
{
    private readonly CultureInfo? culture;
    private readonly string locale;

    internal TemplateLocale(string name, bool numbers = true)
    {
        if (name is not ("invariant" or "en-US" or "de-DE" or "fr-FR" or "es-ES" or "it-IT" or "pl-PL" or "ru-RU" or "ja-JP" or "ar-EG"))
            throw ConfigSchema.Invalid("Unsupported template locale");
        locale = name;
        if (!numbers) return;
        try { culture = name == "invariant" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { throw ConfigSchema.Invalid("Locale unavailable on this host"); }
    }

    // Decimal count is a single validated digit in the format suffix.
    internal string Number(double number, long places) =>
        number.ToString("N" + places.ToString(CultureInfo.InvariantCulture), culture);

    // CLDR cardinal rules for integers only. Take the remainder first so even
    // long.MinValue has a well-defined absolute suffix without overflow.
    internal string Category(long count)
    {
        long last = Math.Abs(count % 10), pair = Math.Abs(count % 100);
        bool unit = count is 1 or -1;
        return locale switch
        {
            "ja-JP" => "other",
            "ar-EG" => count switch
            {
                0 => "zero",
                1 or -1 => "one",
                2 or -2 => "two",
                _ => pair switch { >= 3 and <= 10 => "few", >= 11 => "many", _ => "other" }
            },
            "ru-RU" when last == 1 && pair != 11 => "one",
            "pl-PL" when unit => "one",
            "pl-PL" or "ru-RU" => last is >= 2 and <= 4 && pair is not (>= 12 and <= 14) ? "few" : "many",
            "fr-FR" when count == 0 => "one",
            "fr-FR" or "it-IT" or "es-ES" when count != 0 && count % 1_000_000 == 0 => "many",
            _ => unit ? "one" : "other"
        };
    }
}
