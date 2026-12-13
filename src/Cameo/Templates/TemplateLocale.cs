using System.Globalization;

namespace Cameo.Templates;

/// <summary>Explicit presentation locale. No process or thread culture is modified.</summary>
internal sealed class TemplateLocale
{
    private readonly CultureInfo culture;
    private readonly bool french;

    internal TemplateLocale(string name)
    {
        if (name is not ("invariant" or "en-US" or "de-DE" or "fr-FR"))
            throw ConfigSchema.Invalid("Expected invariant, en-US, de-DE or fr-FR");
        french = name == "fr-FR";
        try { culture = name == "invariant" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { throw ConfigSchema.Invalid("Locale unavailable on this host"); }
    }

    // Decimal count is a single validated digit in the format suffix.
    internal string Number(double number, long places) =>
        number.ToString("N" + places.ToString(CultureInfo.InvariantCulture), culture);

    // Integer cardinal one vs other, including the French zero case.
    internal bool One(long count) => count is 1 or -1 || (count == 0 && french);
}
