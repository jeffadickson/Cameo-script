using System.Globalization;
using System.Text;
using Cameo.Runtime;
using Cameo.Runtime.Interop;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;

namespace Cameo.Templates;

/// <summary>An exact decimal number in the VM. Money is computed with these, never with binary floats.</summary>
public sealed class DecimalValue(decimal number, Table meta) : IUserdata, IExactNumber, IFreezable, IValueTransferable
{
    /// <summary>The number.</summary>
    public decimal Number { get; } = number;
    /// <inheritdoc/>
    public Table? Metatable { get; set; } = meta;
    /// <inheritdoc/>
    public string TypeName => "Decimal";
    /// <inheritdoc/>
    public bool IsFrozen => true;
    /// <inheritdoc/>
    public void Freeze(HashSet<object> visited) { }
    /// <inheritdoc/>
    public Value TransferTo(LuaState target, Func<Value, Value> copyChild) => TypstLibrary.Wrap(target, Number);
    /// <inheritdoc/>
    public override string ToString() => Number.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Decimals and locale formatting for typeset documents: the global <c>dec</c>
/// and the <c>fmt</c> module.</summary>
public static class TypstLibrary
{
    /// <summary>Type declarations of the library for the static checker.</summary>
    public const string Declarations = """
        global record Decimal is ExactNumber
            userdata
            round: function(Decimal, ? integer): Decimal
            abs: function(Decimal): Decimal
            to_number: function(Decimal): number
            metamethod __add: function(Decimal, Decimal | number): Decimal
            metamethod __sub: function(Decimal, Decimal | number): Decimal
            metamethod __mul: function(Decimal, Decimal | number): Decimal
            metamethod __div: function(Decimal, Decimal | number): Decimal
            metamethod __unm: function(Decimal): Decimal
            metamethod __lt: function(Decimal, Decimal): boolean
            metamethod __le: function(Decimal, Decimal): boolean
            metamethod __eq: function(Decimal, Decimal): boolean
            metamethod __tostring: function(Decimal): string
        end
        global dec: function(number | string | Decimal): Decimal
        global record fmt
            dec: function(number | string | Decimal): Decimal
            round: function(Decimal | number, ? integer): Decimal
            sum: function(List<Decimal>): Decimal
            running: function(List<Decimal>): List<Decimal>
            money: function(Decimal | number, string, ? string): string
            amount: function(Decimal | number, string, ? string): string
            number: function(Decimal | number, ? integer, ? string): string
            percent: function(Decimal | number, ? integer, ? string): string
            date: function(string, ? string, ? string): string
            addDays: function(string, integer): string
        end
        """;

    internal static Value Wrap(LuaState L, decimal d) => Value.FromUserdata(new DecimalValue(d, L.MetaFor("Decimal")));

    /// <summary>Opens the library on an engine and declares it to the checker. <paramref name="locale"/> is the default locale.</summary>
    public static void Enable(ScriptEngine engine, Func<string>? locale = null)
    {
        engine.State.RegisterExtension(L => Open(L, locale));
        engine.DeclareGlobal(Declarations, "typst");
    }

    /// <summary>A number of the VM as a decimal. Floats convert by their shortest text, so 19.99 is exactly 19.99.</summary>
    public static bool TryDecimal(Value v, out decimal d)
    {
        d = 0;
        if (v.O is DecimalValue x) { d = x.Number; return true; }
        if (v.Kind == ValueKind.Integer) { d = v.I; return true; }
        string text;
        if (v.Kind == ValueKind.Float) text = v.N.ToString("R", CultureInfo.InvariantCulture);
        else if (v.IsString) text = LuaText.Decode(v.AsString).Trim();
        else return false;
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d);
    }

    private static decimal Number(ref CallContext c, int i) =>
        TryDecimal(c[i], out var d) ? d : throw c.ArgError(i, c[i].IsString || c[i].IsNumber
            ? $"'{c[i]}' is not a decimal number of at most 28 digits" : $"number or Decimal expected, got {LuaState.TypeNameOf(c[i])}");

    private static int Places(ref CallContext c, int i, int standard) =>
        c.OptInt(i, standard) is >= 0 and <= 12 and var n ? (int)n : throw c.ArgError(i, "decimal places must be between 0 and 12");

    private static decimal Round(decimal d, int places) => Math.Round(d, places, MidpointRounding.AwayFromZero);

    private static List<decimal> Numbers(ref CallContext c, int i)
    {
        if (c[i].O is not LuaList list) throw c.TypeError(i, "List of Decimal");
        var result = new List<decimal>(list.Count);
        for (int k = 0; k < list.Count; k++)
            result.Add(TryDecimal(list.Items[k], out var d) ? d : throw c.ArgError(i, $"element {k + 1} is not a number"));
        return result;
    }

    internal static void Open(LuaState L, Func<string>? locale)
    {
        var meta = L.MetaFor("Decimal");
        void Operator(string name, Func<decimal, decimal, decimal> apply) => L.Register(meta, name, (ref CallContext c) =>
        {
            try { return c.Return(Wrap(c.L, apply(Number(ref c, 0), Number(ref c, 1)))); }
            catch (DivideByZeroException) { throw new LuaException("division of a Decimal by zero"); }
            catch (OverflowException) { throw new LuaException("Decimal result has more than 28 digits"); }
        });
        Operator("__add", static (a, b) => a + b);
        Operator("__sub", static (a, b) => a - b);
        Operator("__mul", static (a, b) => a * b);
        Operator("__div", static (a, b) => a / b);
        // A field of type Decimal in csv.decodeAs and json.decodeAs.
        L.Register(meta, "__read", static (ref CallContext c) => c.Return(TryDecimal(c[0], out var d) ? Wrap(c.L, d) : Value.Nil));
        L.Register(meta, "__unm", static (ref CallContext c) => c.Return(Wrap(c.L, -Number(ref c, 0))));
        L.Register(meta, "__lt", static (ref CallContext c) => c.Return(Number(ref c, 0) < Number(ref c, 1)));
        L.Register(meta, "__le", static (ref CallContext c) => c.Return(Number(ref c, 0) <= Number(ref c, 1)));
        L.Register(meta, "__eq", static (ref CallContext c) => c.Return(Number(ref c, 0) == Number(ref c, 1)));
        L.Register(meta, "__tostring", static (ref CallContext c) => c.ReturnText(c[0].O!.ToString()));
        var methods = new Table();
        L.RegisterInstance<DecimalValue>(methods, "round", static (ref CallContext c) => c.Return(Wrap(c.L, Round(Number(ref c, 0), Places(ref c, 1, 0)))));
        L.RegisterInstance<DecimalValue>(methods, "abs", static (ref CallContext c) => c.Return(Wrap(c.L, Math.Abs(Number(ref c, 0)))));
        L.RegisterInstance<DecimalValue>(methods, "to_number", static (ref CallContext c) => c.Return(Value.FromFloat((double)Number(ref c, 0))));
        meta.SetStr("__index", methods);

        var fmt = new Table();
        L.Register(fmt, "dec", static (ref CallContext c) => c.Return(Wrap(c.L, Number(ref c, 0))));
        L.Register(fmt, "round", static (ref CallContext c) => c.Return(Wrap(c.L, Round(Number(ref c, 0), Places(ref c, 1, 0)))));
        L.Register(fmt, "sum", static (ref CallContext c) => c.Return(Wrap(c.L, Numbers(ref c, 0).Sum())));
        L.Register(fmt, "running", static (ref CallContext c) =>
        {
            decimal total = 0;
            var result = new LuaList(c.L, 0);
            foreach (decimal d in Numbers(ref c, 0)) result.Items.Add(Wrap(c.L, total += d));
            return c.Return(Value.FromUserdata(result));
        });

        TypstLocale Locale(ref CallContext c, int i)
        {
            string name = c.IsNoneOrNil(i) ? locale?.Invoke() ?? "en-US" : c.CheckText(i);
            return TypstLocale.Find(name) ?? throw new LuaException($"unknown locale '{name}' (known: {string.Join(", ", TypstLocale.Names)})");
        }
        static string Currency(ref CallContext c) => c.CheckText(1) is { Length: 3 } code && code.All(char.IsAsciiLetterUpper)
            ? code : throw c.ArgError(1, "currency must be a three-letter code such as EUR");
        L.Register(fmt, "money", (ref CallContext c) => c.ReturnText(Locale(ref c, 2).Money(Number(ref c, 0), Currency(ref c))));
        L.Register(fmt, "amount", (ref CallContext c) =>
            c.ReturnText(Locale(ref c, 2).Number(Number(ref c, 0), TypstLocale.Digits(Currency(ref c)))));
        L.Register(fmt, "number", (ref CallContext c) =>
        {
            decimal d = Number(ref c, 0);
            int places = c.IsNoneOrNil(1) ? d.Scale : Places(ref c, 1, 0);
            return c.ReturnText(Locale(ref c, 2).Number(d, places));
        });
        L.Register(fmt, "percent", (ref CallContext c) =>
        {
            decimal d = Number(ref c, 0);
            if (c.IsNoneOrNil(1)) d /= 1.0000000000000000000000000000m;
            return c.ReturnText(Locale(ref c, 2).Percent(d, c.IsNoneOrNil(1) ? d.Scale : Places(ref c, 1, 0)));
        });
        L.Register(fmt, "date", (ref CallContext c) =>
        {
            var day = Date(ref c);
            string style = c.IsNoneOrNil(1) ? "long" : c.CheckText(1);
            return c.ReturnText(Locale(ref c, 2).Date(day, style)
                ?? throw c.ArgError(1, "date style must be short, medium, long, month or iso"));
        });
        L.Register(fmt, "addDays", static (ref CallContext c) =>
        {
            var day = Date(ref c);
            long days = c.CheckInt(1);
            if (days is < -400_000 or > 400_000 || day.DayNumber + days is < 0 or > 3_652_058) throw c.ArgError(1, "the date is out of range");
            return c.ReturnText(day.AddDays((int)days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        });
        L.Globals.SetStr("fmt", fmt);
        L.Globals.SetStr("dec", fmt.GetStr("dec"));
    }

    private static DateOnly Date(ref CallContext c)
    {
        string text = c.CheckText(0);
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day
            : throw c.ArgError(0, $"'{(text.Length > 40 ? text[..40] : text)}' is not a date of the form 2026-12-31");
    }

    /// <summary>Characters that mean nothing in any Typst syntax. All others are written as <c>\u{…}</c> escapes.</summary>
    private static bool Inert(char c) => char.IsAsciiLetterOrDigit(c) || c == ' ' || c is '.' or ',' or '-' or ':' or '%' or '+' || c > 127 && char.IsLetterOrDigit(c);

    /// <summary>The content of a string literal. It stays harmless in any context.</summary>
    public static void Escape(StringBuilder to, string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (Inert(c)) { to.Append(c); continue; }
            int code = c;
            if (char.IsSurrogate(c)) code = char.IsSurrogatePair(text, i) ? char.ConvertToUtf32(c, text[++i]) : 0xFFFD;
            else if (c == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') continue; code = '\n'; }
            to.Append("\\u{").Append(code.ToString("x", CultureInfo.InvariantCulture)).Append('}');
        }
    }

    /// <summary>A Typst string literal.</summary>
    public static string Literal(string text)
    {
        var to = new StringBuilder("\"");
        Escape(to, text);
        return to.Append('"').ToString();
    }

    /// <summary>Writes a value for one place in Typst source. Returns a message when the value does not fit there.</summary>
    /// <param name="to">Receives Typst source.</param>
    /// <param name="v">The value.</param>
    /// <param name="slot">The place.</param>
    /// <param name="unit">Whether a unit such as <c>cm</c> or <c>%</c> follows directly.</param>
    public static string? Write(StringBuilder to, Value v, TypstSlot slot, bool unit = false)
    {
        switch (slot)
        {
            case TypstSlot.Comment: return null;
            case TypstSlot.Code: return Code(to, v, unit, 0);
            case TypstSlot.String:
                if (Text(v) is not { } inner) return Unprintable(v);
                Escape(to, inner);
                return null;
            case TypstSlot.Math when v.IsNumber && double.IsFinite(v.IsNumber && v.TryToDouble(out double n) ? n : 0):
                to.Append("#(");
                Code(to, v, false, 0);
                to.Append(");");
                return null;
            default:
                if (Text(v) is not { } text) return Unprintable(v);
                if (text.Length == 0) return null;
                to.Append('#').Append(Literal(text)).Append(';');
                return null;
        }
    }

    private static string Unprintable(Value v) => v.IsNil
        ? "The value is missing (nil). Give the field a default in the schema, or print it inside {{if}}"
        : $"A {Kind(v)} has no text of its own. Print one of its fields, loop over it, or pass it to Typst code such as #let x = {{{{…}}}}";

    private static string Kind(Value v) => v.O switch { LuaList => "list", LuaDict => "dictionary", Table => "record", _ => LuaState.TypeNameOf(v) };

    private static string? Text(Value v) => v.O is DecimalValue ? v.O.ToString()
        : v.IsString ? LuaText.Decode(v.AsString)
        : v.IsNumber || v.Kind == ValueKind.Boolean ? v.ToString() : v.O is IHostQuantity ? v.O.ToString() : null;

    private static string? Code(StringBuilder to, Value v, bool unit, int depth)
    {
        if (depth > 64) return "The value is nested more than 64 levels deep";
        if (unit)
        {
            if (!TryDecimal(v, out var n) || v.IsString) return "A number is needed here, because a unit follows directly";
            to.Append(n.ToString(CultureInfo.InvariantCulture));
            return null;
        }
        if (v.IsNil) to.Append("none");
        else if (v.Kind == ValueKind.Boolean) to.Append(v.IsTruthy ? "true" : "false");
        else if (v.Kind == ValueKind.Integer) to.Append(v.I < 0 ? v.I == long.MinValue ? "int(\"-9223372036854775808\")" : $"({v.I})" : v.I.ToString(CultureInfo.InvariantCulture));
        else if (v.Kind == ValueKind.Float)
        {
            if (double.IsNaN(v.N)) to.Append("float.nan");
            else if (double.IsInfinity(v.N)) to.Append(v.N < 0 ? "(-float.inf)" : "float.inf");
            else
            {
                string s = v.N.ToString("R", CultureInfo.InvariantCulture).Replace("E+", "e").Replace("E", "e");
                if (!s.Contains('.') && !s.Contains('e')) s += ".0";
                to.Append(v.N < 0 ? "(" + s + ")" : s);
            }
        }
        else if (v.IsString) to.Append(Literal(LuaText.Decode(v.AsString)));
        else if (v.O is DecimalValue d) to.Append("decimal(\"").Append(d).Append("\")");
        else if (v.O is LuaList list)
        {
            to.Append('(');
            for (int i = 0; i < list.Count; i++)
            {
                if (Code(to, list.Items[i], false, depth + 1) is { } bad) return bad;
                to.Append(", ");
            }
            to.Append(')');
        }
        else if (Fields(v) is { } fields)
        {
            to.Append(fields.Count == 0 ? "(:" : "(");
            foreach (var (key, value) in fields)
            {
                to.Append(Literal(key)).Append(": ");
                if (Code(to, value, false, depth + 1) is { } bad) return bad;
                to.Append(", ");
            }
            to.Append(')');
        }
        else if (Text(v) is { } text) to.Append(Literal(text));
        else return $"A {LuaState.TypeNameOf(v)} cannot be passed to Typst";
        return null;
    }

    /// <summary>The named fields of a record, table or dictionary in a stable order, or null.</summary>
    public static List<(string Key, Value Value)>? Fields(Value v)
    {
        IEnumerable<KeyValuePair<Value, Value>>? pairs = v.O switch { Table t => t.Pairs(), LuaDict m => m.Entries, _ => null };
        if (pairs == null) return null;
        var result = new List<(string, Value)>();
        foreach (var (key, value) in pairs)
            if (key.IsString || key.IsNumber) result.Add((LuaText.Decode(key.ToString()), value));
        if (v.O is Table) result.Sort(static (a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return result;
    }
}

/// <summary>Number, money and date conventions of a locale. The tables are built in, so output is the same on every machine.</summary>
public sealed class TypstLocale
{
    private const string Nbsp = "\u00A0", Thin = "\u202F";
    private readonly string group, point, money, percent, shortDate, mediumDate, longDate;
    private readonly int minGroup;
    private readonly string[] months, abbreviations;

    /// <summary>The name, for instance <c>de-DE</c>.</summary>
    public string Name { get; }

    private TypstLocale(string name, string group, string point, string money, string percent, string shortDate, string mediumDate, string longDate,
        string months, string? abbreviations = null, int minGroup = 1)
    {
        (Name, this.group, this.point, this.money, this.percent) = (name, group, point, money, percent);
        (this.shortDate, this.mediumDate, this.longDate, this.minGroup) = (shortDate, mediumDate, longDate, minGroup);
        this.months = months.Split(' ');
        this.abbreviations = abbreviations?.Split(' ') ?? [.. this.months.Select(m => m[..Math.Min(3, m.Length)])];
    }

    private const string En = "January February March April May June July August September October November December",
        De = "Januar Februar März April Mai Juni Juli August September Oktober November Dezember", DeShort = "Jan. Feb. März Apr. Mai Juni Juli Aug. Sept. Okt. Nov. Dez.",
        Fr = "janvier février mars avril mai juin juillet août septembre octobre novembre décembre", FrShort = "janv. févr. mars avr. mai juin juil. août sept. oct. nov. déc.",
        Pt = "janeiro fevereiro março abril maio junho julho agosto setembro outubro novembro dezembro",
        Nl = "januari februari maart april mei juni juli augustus september oktober november december", NlShort = "jan feb mrt apr mei jun jul aug sep okt nov dec";

    // Patterns: s symbol, n number; d dd day, m mm month number, a abbreviated and M full month name, y year.
    private static readonly Dictionary<string, TypstLocale> all = new TypstLocale[]
    {
        new("en-US", ",", ".", "sn", "n%", "m/d/y", "a d, y", "M d, y", En),
        new("en-GB", ",", ".", "sn", "n%", "dd/mm/y", "d a y", "d M y", En),
        new("en-CA", ",", ".", "sn", "n%", "y-mm-dd", "a d, y", "M d, y", En),
        new("en-AU", ",", ".", "sn", "n%", "dd/mm/y", "d a y", "d M y", En),
        new("en-IN", ",", ".", "sn", "n%", "dd/mm/y", "d a y", "d M y", En),
        new("de-DE", ".", ",", "n s", "n %", "dd.mm.y", "d. a y", "d. M y", De, DeShort),
        new("de-AT", Nbsp, ",", "s n", "n %", "dd.mm.y", "d. a y", "d. M y", De.Replace("Januar", "Jänner"), DeShort.Replace("Jan.", "Jän.")),
        new("de-CH", "’", ".", "s n", "n%", "dd.mm.y", "d. a y", "d. M y", De, DeShort),
        new("fr-FR", Thin, ",", "n s", "n %", "dd/mm/y", "d a y", "d M y", Fr, FrShort),
        new("fr-CH", Thin, ",", "n s", "n %", "dd.mm.y", "d a y", "d M y", Fr, FrShort),
        new("es-ES", ".", ",", "n s", "n %", "d/m/y", "d a y", "d de M de y",
            "enero febrero marzo abril mayo junio julio agosto septiembre octubre noviembre diciembre", null, 2),
        new("it-IT", ".", ",", "n s", "n%", "dd/mm/y", "d a y", "d M y",
            "gennaio febbraio marzo aprile maggio giugno luglio agosto settembre ottobre novembre dicembre", "gen feb mar apr mag giu lug ago set ott nov dic"),
        new("nl-NL", ".", ",", "s n", "n%", "dd-mm-y", "d a y", "d M y", Nl, NlShort),
        new("pt-PT", Nbsp, ",", "n s", "n%", "dd/mm/y", "d/mm/y", "d de M de y", Pt, null, 2),
        new("pt-BR", ".", ",", "s n", "n%", "dd/mm/y", "d de a. de y", "d de M de y", Pt),
        new("pl-PL", Nbsp, ",", "n s", "n%", "d.mm.y", "d a y", "d M y",
            "stycznia lutego marca kwietnia maja czerwca lipca sierpnia września października listopada grudnia", "sty lut mar kwi maj cze lip sie wrz paź lis gru", 2),
        new("cs-CZ", Nbsp, ",", "n s", "n %", "dd.mm.y", "d. m. y", "d. M y",
            "ledna února března dubna května června července srpna září října listopadu prosince"),
        new("sv-SE", Nbsp, ",", "n s", "n %", "y-mm-dd", "d a y", "d M y",
            "januari februari mars april maj juni juli augusti september oktober november december", "jan. feb. mars apr. maj juni juli aug. sep. okt. nov. dec."),
        new("da-DK", ".", ",", "n s", "n %", "dd.mm.y", "d. a y", "d. M y",
            "januar februar marts april maj juni juli august september oktober november december", "jan. feb. mar. apr. maj jun. jul. aug. sep. okt. nov. dec."),
        new("nb-NO", Nbsp, ",", "n s", "n %", "dd.mm.y", "d. a y", "d. M y",
            "januar februar mars april mai juni juli august september oktober november desember", "jan. feb. mars apr. mai juni juli aug. sep. okt. nov. des."),
        new("fi-FI", Nbsp, ",", "n s", "n %", "d.m.y", "d.m.y", "d. M y",
            "tammikuuta helmikuuta maaliskuuta huhtikuuta toukokuuta kesäkuuta heinäkuuta elokuuta syyskuuta lokakuuta marraskuuta joulukuuta"),
        new("ja-JP", ",", ".", "sn", "n%", "y/mm/dd", "y/mm/dd", "y年m月d日", En),
    }.ToDictionary(l => l.Name);

    /// <summary>All known locale names.</summary>
    public static IEnumerable<string> Names => all.Keys;

    /// <summary>Finds a locale by its name, or null.</summary>
    public static TypstLocale? Find(string name) => all.GetValueOrDefault(name.Replace('_', '-'));

    /// <summary>The usual number of decimals of a currency.</summary>
    public static int Digits(string currency) => currency switch
    {
        "JPY" or "KRW" or "VND" or "CLP" or "ISK" or "XAF" or "XOF" => 0,
        "KWD" or "BHD" or "OMR" or "JOD" or "TND" => 3,
        _ => 2
    };

    private string Symbol(string currency) => (currency, Name) switch
    {
        ("USD", "en-CA" or "en-AU") => "US$",
        ("USD", _) => "$",
        ("CAD", "en-CA") or ("AUD", "en-AU") => "$",
        ("CAD", _) => "CA$",
        ("AUD", _) => "A$",
        ("EUR", _) => "€",
        ("GBP", _) => "£",
        ("JPY", _) => "¥",
        ("BRL", _) => "R$",
        ("INR", "en-IN") => "₹",
        ("SEK", "sv-SE") or ("DKK", "da-DK") or ("NOK", "nb-NO") => "kr",
        ("PLN", "pl-PL") => "zł",
        ("CZK", "cs-CZ") => "Kč",
        _ => currency
    };

    /// <summary>A grouped number with a fixed count of decimals. Halves round away from zero.</summary>
    public string Number(decimal d, int places)
    {
        d = Math.Round(d, places, MidpointRounding.AwayFromZero);
        string plain = Math.Abs(d).ToString("F" + places, CultureInfo.InvariantCulture);
        int whole = places == 0 ? plain.Length : plain.Length - places - 1;
        var to = new StringBuilder();
        if (d < 0) to.Append('\u2212');
        bool grouped = whole >= 3 + minGroup;
        for (int i = 0; i < whole; i++)
        {
            int left = whole - i;
            if (grouped && i > 0 && (Name == "en-IN" ? left == 3 || left > 3 && left % 2 == 1 : left % 3 == 0)) to.Append(group);
            to.Append(plain[i]);
        }
        if (places > 0) to.Append(point).Append(plain, whole + 1, places);
        return to.ToString();
    }

    /// <summary>An amount with its currency symbol.</summary>
    public string Money(decimal d, string currency)
    {
        string number = Number(d, Digits(currency)), symbol = Symbol(currency), sign = "";
        if (number[0] == '\u2212' && money[0] == 's') { sign = "\u2212"; number = number[1..]; }
        // A code made of letters needs a space even where a symbol does not.
        string pattern = money == "sn" && char.IsLetter(symbol[^1]) ? "s n" : money;
        return sign + pattern.Replace(" ", Nbsp).Replace("n", "\u0001").Replace("s", symbol).Replace("\u0001", number);
    }

    /// <summary>A percentage. The value 19 gives 19 %.</summary>
    public string Percent(decimal d, int places) => percent.Replace(" ", Nbsp).Replace("n", Number(d, places));

    /// <summary>A date in the style short, medium, long, month or iso, or null for another style.</summary>
    public string? Date(DateOnly day, string style)
    {
        string? pattern = style switch
        {
            "short" => shortDate, "medium" => mediumDate, "long" => longDate, "iso" => "y-mm-dd",
            "month" => Name == "ja-JP" ? "y年m月" : longDate.Contains(" de ") ? "M de y" : "M y", _ => null
        };
        if (pattern == null) return null;
        var to = new StringBuilder();
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            bool two = i + 1 < pattern.Length && pattern[i + 1] == c;
            // "de" in Spanish and Portuguese patterns is a word, not a day.
            if (c == 'd' && i + 1 < pattern.Length && pattern[i + 1] == 'e') { to.Append("de"); i++; continue; }
            switch (c)
            {
                case 'd': to.Append(day.Day.ToString(two ? "00" : "0", CultureInfo.InvariantCulture)); if (two) i++; break;
                case 'm': to.Append(day.Month.ToString(two ? "00" : "0", CultureInfo.InvariantCulture)); if (two) i++; break;
                case 'a': to.Append(abbreviations[day.Month - 1]); break;
                case 'M': to.Append(months[day.Month - 1]); break;
                case 'y': to.Append(day.Year.ToString("0000", CultureInfo.InvariantCulture)); break;
                default: to.Append(c); break;
            }
        }
        return to.ToString();
    }
}
