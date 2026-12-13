using System.Globalization;
using System.Text.RegularExpressions;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>Shared validation for interpolation and dynamic format strings.
/// Precision is decimal places. SI inputs are in the base unit.</summary>
internal static partial class NumberPresentation
{
    [GeneratedRegex(@"\A(?:,|([0-9]{0,2})(?:\.([0-9]{1,2}))?(f|e|%|eng|si))\z")]
    private static partial Regex Pattern();

    internal static bool Valid(string spec) => spec.Length <= 8 && Pattern().IsMatch(spec);

    internal static int Format(ref CallContext c)
    {
        string spec = c.CheckString(0);
        if (!Valid(spec)) throw c.ArgError(0, "invalid numeric format");
        if (spec == ",") return c.Return(c.CheckInt(1).ToString("N0", CultureInfo.InvariantCulture));
        return c.Return(LuaText.Encode(RenderNumber(spec, c.CheckNumber(1))));
    }

    // Both interpolation and typed template filters pass a validated, non-grouping spec.
    internal static string RenderNumber(string spec, double x)
    {
        var match = Pattern().Match(spec);
        int width = match.Groups[1].Length == 0 ? 0 : int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        string style = match.Groups[3].Value;
        int places = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)
            : style is "f" or "e" ? 6 : 2;
        string Render(double value, char kind) =>
            StringLib.FormatFloat(value, kind, places, false, false, false, false, false, 0);
        string result;
        if (style == "%") result = Render(x * 100, 'f') + "%";
        else if (style is "f" or "e") result = Render(x, style[0]);
        else if (!double.IsFinite(x)) result = Render(x, 'f');
        else
        {
            // Normalize by factors of 1000 to handle subnormal inputs without
            // computing an unrepresentable 10^-324 divisor.
            int exponent = 0;
            while (Math.Abs(x) >= 1000) { x /= 1000; exponent += 3; }
            while (x != 0 && Math.Abs(x) < 1) { x *= 1000; exponent -= 3; }
            string mantissa = Render(x, 'f');
            if (mantissa.TrimStart('-').StartsWith("1000", StringComparison.Ordinal))
            {
                exponent += 3;
                mantissa = Render(Math.CopySign(1, x), 'f');
            }
            const string prefixes = "qryzafpnµm kMGTPEZYRQ";
            if (style == "si" && exponent is >= -30 and <= 30)
                result = mantissa + (exponent == 0 ? "" : " " + prefixes[10 + exponent / 3]);
            else result = mantissa + "e" + exponent.ToString("+00;-00;+00", CultureInfo.InvariantCulture);
        }
        return result.PadLeft(width);
    }
}
