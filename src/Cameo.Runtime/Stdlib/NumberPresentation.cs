using System.Globalization;
using System.Text.RegularExpressions;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>Shared validation for interpolation and dynamic format strings.
/// Precision is decimal places. SI inputs are in the base unit.</summary>
internal static partial class NumberPresentation
{
    [GeneratedRegex(@"\A\+?(?:,|,(?:\.[0-9]{1,2})?[f%]|(0?[0-9]{0,2})(?:(?:\.([0-9]{1,2}))?(f|e|%|eng|si)|([dxXb])))\z")]
    private static partial Regex Pattern();

    internal static bool Valid(string spec) => spec.Length <= 9 && Pattern().IsMatch(spec);

    /// <summary>A leading + shows the sign of every number: +3, -2, +0. It takes the place of a filling blank or zero.</summary>
    private static string Signed(string text)
    {
        int at = 0;
        while (at < text.Length && text[at] == ' ') at++;
        if (at < text.Length && text[at] == '-') return text;
        return at > 0 ? text[..(at - 1)] + "+" + text[at..] : "+" + text;
    }

    internal static int Format(ref CallContext c)
    {
        string spec = c.CheckString(0);
        if (!Valid(spec)) throw c.ArgError(0, "invalid numeric format");
        if (spec[0] != '+') return c.Return(Text(ref c, spec));
        string plain = spec[1..], text = Text(ref c, plain);
        bool filled = plain[0] == '0' && int.TryParse(plain.AsSpan(0, Math.Min(2, plain.Length)), out int width) && text.Length == width && text[0] == '0' && width > 1;
        return c.Return(Signed(filled ? text[1..] : text));
    }

    private static string Text(ref CallContext c, string spec)
    {
        if (Exact(c[1]) is { } money)
        {
            // Exact decimals never pass through a binary float. A half is rounded away from zero, as on an invoice.
            if (spec == ",") return money == decimal.Truncate(money) ? money.ToString("N0", CultureInfo.InvariantCulture) : throw c.ArgError(1, "this format needs a whole number");
            if (spec[^1] is 'f' or '%' && Math.Abs(money) < 1e26m) return RenderDecimal(spec, money);
            if (spec[^1] is not ('d' or 'x' or 'X' or 'b')) return LuaText.Encode(RenderNumber(spec, (double)money));
            return money == decimal.Truncate(money) && Math.Abs(money) <= long.MaxValue ? RenderInteger(spec, (long)money) : throw c.ArgError(1, "this format needs a whole number");
        }
        if (spec == ",") return c.CheckInt(1).ToString("N0", CultureInfo.InvariantCulture);
        if (spec[^1] is 'd' or 'x' or 'X' or 'b') return RenderInteger(spec, c.CheckInt(1));
        return LuaText.Encode(RenderNumber(spec, c.CheckNumber(1)));
    }

    /// <summary>The value of a host decimal: System.Decimal, or a type such as Decimal64 that writes itself as a plain number.</summary>
    private static decimal? Exact(Value v) => v.Kind != ValueKind.Userdata ? null : v.O switch
    {
        decimal d => d,
        IExactNumber f when decimal.TryParse(f.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d) => d,
        _ => null,
    };

    /// <summary>Puts commas between the thousands of a number that is written out: -1234567.89% becomes -1,234,567.89%.</summary>
    private static string Group(string number)
    {
        int start = number.StartsWith('-') ? 1 : 0, end = start;
        while (end < number.Length && char.IsAsciiDigit(number[end])) end++;
        var text = new System.Text.StringBuilder(number);
        for (int at = end - 3; at > start; at -= 3) text.Insert(at, ',');
        return text.ToString();
    }

    private static string RenderDecimal(string spec, decimal x)
    {
        if (spec[0] == ',') return Group(RenderDecimal(spec[1..], x));
        var match = Pattern().Match(spec);
        int width = match.Groups[1].Length == 0 ? 0 : int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        bool percent = spec[^1] == '%';
        int places = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : percent ? 2 : 6;
        if (percent) x *= 100;
        string text = x.ToString("F" + places, CultureInfo.InvariantCulture);
        return Pad(percent ? text + "%" : text, width, match.Groups[1].Value);
    }

    // Both interpolation and typed template filters pass a validated, non-grouping spec.
    internal static string RenderNumber(string spec, double x)
    {
        if (spec[0] == '+') return Signed(RenderNumber(spec[1..], x));
        if (spec[0] == ',' && spec.Length > 1) return Group(RenderNumber(spec[1..], x));
        var match = Pattern().Match(spec);
        int width = match.Groups[1].Length == 0 ? 0 : int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        if (match.Groups[4].Success)
            return x == Math.Truncate(x) && Math.Abs(x) < 9.2e18 ? RenderInteger(spec, (long)x) : throw new FormatException($"'{spec}' is for whole numbers");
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
        return Pad(result, width, match.Groups[1].Value);
    }

    // Decimal, hexadecimal and binary digits: 02X, 08b, 3d. A sign stays in front of the digits.
    internal static string RenderInteger(string spec, long n)
    {
        string width = spec[..^1];
        ulong size = n < 0 ? unchecked((ulong)-n) : (ulong)n;
        string digits = spec[^1] switch
        {
            'x' => size.ToString("x", CultureInfo.InvariantCulture),
            'X' => size.ToString("X", CultureInfo.InvariantCulture),
            'b' => size.ToString("b", CultureInfo.InvariantCulture),
            _ => size.ToString(CultureInfo.InvariantCulture),
        };
        return Pad(n < 0 ? "-" + digits : digits, width == "" ? 0 : int.Parse(width, CultureInfo.InvariantCulture), width);
    }

    // A width that starts with 0 fills with zeros, after the sign. Any other fills with spaces.
    private static string Pad(string text, int width, string spec)
    {
        if (spec.Length < 2 || spec[0] != '0' || text.Length >= width) return text.PadLeft(width);
        return text[0] == '-' ? "-" + text[1..].PadLeft(width - 1, '0') : text.PadLeft(width, '0');
    }
}
