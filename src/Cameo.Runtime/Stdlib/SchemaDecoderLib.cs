using System.Globalization;
using System.Text;
using System.Text.Json;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// Schema-driven typed decoding for <c>json.decodeAs&lt;T&gt;(text)</c> and
/// <c>csv.decodeAs&lt;T&gt;(text)</c>, returning <c>Result&lt;T, DecodeError&gt;</c>
/// with exact field-path diagnostics (e.g. <c>$.boards[1].baud</c>, <c>row 2.hours</c>).
/// </summary>
internal static class SchemaDecoderLib
{
    internal static int DecodeJsonAs(ref CallContext c)
    {
        string text = c.CheckText(0);
        string schemaJson = c.CheckString(1);
        LuaState L = c.L;

        using JsonDocument schemaDoc = JsonDocument.Parse(schemaJson);
        JsonDocument? dataDoc = null;
        try
        {
            dataDoc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (TryDecodeJsonElement(L, dataDoc.RootElement, schemaDoc.RootElement, new StringBuilder("$"), out Value val, out Table? err))
                return c.Return(ResultLib.CreateValue(L, true, val));
            return c.Return(Fail(L, (err!)));
        }
        catch (JsonException jex)
        {
            return c.Return(Fail(L, (MakeError("syntax", "$", jex.Message))));
        }
        finally
        {
            dataDoc?.Dispose();
        }
    }

    internal static int DecodeCsvAs(ref CallContext c)
    {
        string text = c.CheckText(0);
        string schemaJson = c.CheckString(1);
        LuaState L = c.L;

        using JsonDocument schemaDoc = JsonDocument.Parse(schemaJson);
        JsonElement rowSchema = schemaDoc.RootElement;
        if (rowSchema.GetProperty("k").GetString() != "rec")
        {
            return c.Return(Fail(L, (
                MakeError("type_mismatch", "$", "csv.decodeAs<T> requires a record row type T"))));
        }

        List<List<string>> rows = ParseCsvRows(text, out int openQuote, out HashSet<(int Row, int Column)> quotedEmpty);
        if (openQuote >= 0)
            return c.Return(Fail(L, (
                MakeError("syntax", openQuote == 0 ? "header" : $"row {openQuote}", "a quoted value starts here and is never closed"))));
        if (rows.Count == 0)
            return c.Return(ResultLib.CreateValue(L, true, Value.FromUserdata(new LuaList(L))));

        List<string> headers = rows[0];
        var headerIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < headers.Count; i++)
            headerIndex[headers[i].Trim()] = i;

        var list = new LuaList(L);
        Table? first = null;
        bool isReadonly = rowSchema.TryGetProperty("ro", out JsonElement roEl) && roEl.GetBoolean();
        Table? meta = MetaOf(L, rowSchema);
        JsonElement fieldsEl = rowSchema.GetProperty("fields");

        for (int r = 1; r < rows.Count; r++)
        {
            if (L.PollStep()) L.CheckAbortOrStep();
            List<string> cells = rows[r];
            if (cells.Count == 1 && cells[0].Length == 0) continue; // skip trailing blank line

            // Spreadsheets write empty cells past the last column. A filled one means a comma that was not quoted.
            bool tooMany = false;
            for (int x = headers.Count; x < cells.Count && !tooMany; x++) tooMany = cells[x].Length != 0;
            if (tooMany)
            {
                Collect(L, ref first, MakeError("syntax", $"row {r}",
                    $"has {cells.Count} values for {headers.Count} columns; put a value that contains a comma in quotes"));
                continue;
            }

            var rec = new Table();
            foreach (JsonElement f in fieldsEl.EnumerateArray())
            {
                string fname = f.GetProperty("n").GetString()!;
                bool opt = f.TryGetProperty("opt", out JsonElement optEl) && optEl.GetBoolean();
                JsonElement ftype = f.GetProperty("t");
                string path = $"row {r}.{fname}";

                if (!headerIndex.TryGetValue(fname, out int colIdx) && (colIdx = -1) < 0 || colIdx >= cells.Count || cells[colIdx].Length == 0)
                {
                    if (opt || IsOptionalSchema(ftype))
                    {
                        rec.SetStr(LuaText.Encode(fname), Value.Nil);
                        continue;
                    }
                    if (colIdx >= 0 && colIdx < cells.Count && quotedEmpty.Contains((r, colIdx)) && ftype.GetProperty("k").GetString() == "str")
                    {
                        rec.SetStr(LuaText.Encode(fname), Value.FromText(""));
                        continue;
                    }
                    bool noColumn = !headerIndex.ContainsKey(fname);
                    if (noColumn && r > 1) continue; // Said for the first row.
                    Collect(L, ref first, MakeError("missing_field", noColumn ? "header" : path,
                        noColumn ? $"there is no column '{fname}'; the file has {string.Join(", ", headers.Select(h => $"'{h.Trim()}'"))}"
                            : $"the cell is empty; add a value{(ftype.GetProperty("k").GetString() == "str" ? ", write \"\" for an empty text," : "")} or let the field be nil: {fname}?: ..."));
                    continue;
                }

                string cell = cells[colIdx];
                if (TryDecodeCsvCell(L, cell, ftype, path, out Value parsed, out Table? err)) rec.SetStr(LuaText.Encode(fname), parsed);
                else Collect(L, ref first, err!);
            }
            rec.Metatable = meta;
            if (isReadonly) CollectionsLib.FreezeValue(Value.FromTable(rec), new HashSet<object>(ReferenceEqualityComparer.Instance));
            list.Items.Add(Value.FromTable(rec));
        }

        return c.Return(first == null ? ResultLib.CreateValue(L, true, Value.FromUserdata(list)) : Fail(L, (first)));
    }

    /// <summary>A failed result. Every fault has the list <c>others</c>, so that scripts need not ask whether it is there.</summary>
    private static Value Fail(LuaState L, Table first)
    {
        if (first.GetStr("others").O is not LuaList all) first.SetStr("others", Value.FromUserdata(all = new LuaList(L)));
        foreach (Value v in all.Items) if (v.O is Table t && t.GetStr("others").IsNil) t.SetStr("others", Value.FromUserdata(new LuaList(L)));
        return ResultLib.CreateValue(L, false, Value.FromTable(first));
    }

    /// <summary>Keeps the first fault as the error and lists the later ones in its field <c>others</c>.</summary>
    private static void Collect(LuaState L, ref Table? first, Table err)
    {
        if (first == null) { first = err; return; }
        if (first.GetStr("others").O is not LuaList all) first.SetStr("others", Value.FromUserdata(all = new LuaList(L)));
        if (all.Items.Count >= MaxOthers) return;
        all.Items.Add(Value.FromTable(err));
        if (err.GetStr("others").O is not LuaList more) return;
        err.SetStr("others", Value.FromUserdata(new LuaList(L)));
        foreach (Value v in more.Items) if (all.Items.Count < MaxOthers) all.Items.Add(v);
    }
    private const int MaxOthers = 49;

    /// <summary>What gives a decoded record its methods, computed properties and operators, as a written one has.</summary>
    private static Table? MetaOf(LuaState L, JsonElement schema) =>
        schema.TryGetProperty("id", out JsonElement id) && L.CameoRecordMetas is { } metas && metas.TryGetValue(id.GetString()!, out Table? meta) ? meta : null;

    private static bool IsOptionalSchema(JsonElement schema) =>
        schema.TryGetProperty("k", out JsonElement k) && k.GetString() is "opt" or "any" or "nil";

    // One path buffer per decode. Successful children restore their parent's length.
    // Only an error materializes the complete field path. Retain one poll per node.
    private static bool TryDecodeJsonElement(LuaState L, JsonElement el, JsonElement schema, StringBuilder path,
        out Value val, out Table? err, string? knownKind = null)
    {
        if (L.PollStep()) L.CheckAbortOrStep();
        string kind = knownKind ?? schema.GetProperty("k").GetString()!;
        err = null;
        val = Value.Nil;

        switch (kind)
        {
            case "any":
                val = JsonToPlainValue(L, el);
                return true;
            case "nil":
                if (el.ValueKind == JsonValueKind.Null) { val = Value.Nil; return true; }
                err = MakeError("type_mismatch", path, $"expected null, got {KindLabel(el.ValueKind)}");
                return false;
            case "opt":
                if (el.ValueKind == JsonValueKind.Null) { val = Value.Nil; return true; }
                return TryDecodeJsonElement(L, el, schema.GetProperty("t"), path, out val, out err);
            case "bool":
                if (el.ValueKind == JsonValueKind.True) { val = Value.True; return true; }
                if (el.ValueKind == JsonValueKind.False) { val = Value.False; return true; }
                err = MakeError("type_mismatch", path, $"expected boolean, got {KindLabel(el.ValueKind)}");
                return false;
            case "int":
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long iv))
                {
                    val = Value.FromInt(iv);
                    return true;
                }
                err = MakeError("type_mismatch", path, $"expected integer, got {KindLabel(el.ValueKind)}");
                return false;
            case "num":
                if (el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetInt64(out long niv)) { val = Value.FromInt(niv); return true; }
                    if (el.TryGetDouble(out double dv)) { val = Value.FromFloat(dv); return true; }
                }
                err = MakeError("type_mismatch", path, $"expected number, got {KindLabel(el.ValueKind)}");
                return false;
            case "exact":
                if (el.ValueKind is JsonValueKind.Number or JsonValueKind.String
                    && TryReadExact(L, el.ValueKind == JsonValueKind.Number ? el.GetRawText() : el.GetString()!, schema, out val)) return true;
                err = MakeError("type_mismatch", path, el.ValueKind == JsonValueKind.String
                    ? $"expected a decimal number, got '{el.GetString()}'" : $"expected a decimal number, got {KindLabel(el.ValueKind)}");
                return false;
            case "str":
                if (el.ValueKind == JsonValueKind.String)
                {
                    val = Value.FromText(el.GetString()!);
                    return true;
                }
                err = MakeError("type_mismatch", path, $"expected string, got {KindLabel(el.ValueKind)}");
                return false;
            case "enum":
                if (el.ValueKind != JsonValueKind.String)
                {
                    err = MakeError("type_mismatch", path, $"expected enum string, got {KindLabel(el.ValueKind)}");
                    return false;
                }
                {
                    string sv = el.GetString()!;
                    foreach (JsonElement allowed in schema.GetProperty("vals").EnumerateArray())
                    {
                        if (allowed.GetString() == sv)
                        {
                            val = Value.FromText(sv);
                            return true;
                        }
                    }
                    err = MakeError("invalid_enum", path, $"invalid enum value '{sv}'");
                    return false;
                }
            case "ienum":
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long iev))
                {
                    foreach (JsonProperty p in schema.GetProperty("vals").EnumerateObject())
                    {
                        if (p.Value.GetInt64() == iev) { val = Value.FromInt(iev); return true; }
                    }
                    err = MakeError("invalid_enum", path, $"invalid integer enum value {iev}");
                    return false;
                }
                if (el.ValueKind == JsonValueKind.String)
                {
                    string name = el.GetString()!;
                    if (schema.GetProperty("vals").TryGetProperty(name, out JsonElement mapped))
                    {
                        val = Value.FromInt(mapped.GetInt64());
                        return true;
                    }
                    err = MakeError("invalid_enum", path, $"invalid enum member '{name}'");
                    return false;
                }
                err = MakeError("type_mismatch", path, $"expected integer enum value, got {KindLabel(el.ValueKind)}");
                return false;
            case "list":
                if (el.ValueKind != JsonValueKind.Array)
                {
                    err = MakeError("type_mismatch", path, $"expected array, got {KindLabel(el.ValueKind)}");
                    return false;
                }
                {
                    JsonElement elemSchema = schema.GetProperty("elem");
                    // Limit eager reservation on very large inputs that may fail at the first item.
                    var list = new LuaList(L, Math.Min(4096, el.GetArrayLength()));
                    string? itemKind = null;
                    int parent = path.Length;
                    int idx = 0;
                    foreach (JsonElement item in el.EnumerateArray())
                    {
                        itemKind ??= elemSchema.GetProperty("k").GetString();
                        path.Append('[').Append(idx).Append(']');
                        if (TryDecodeJsonElement(L, item, elemSchema, path, out Value iv2, out Table? bad, itemKind)) list.Items.Add(iv2);
                        else Collect(L, ref err, bad!);
                        path.Length = parent;
                        idx++;
                    }
                    if (err != null) return false;
                    val = Value.FromUserdata(list);
                    return true;
                }
            case "dict":
                if (el.ValueKind != JsonValueKind.Object)
                {
                    err = MakeError("type_mismatch", path, $"expected object, got {KindLabel(el.ValueKind)}");
                    return false;
                }
                {
                    JsonElement valSchema = schema.GetProperty("val");
                    var dict = new LuaDict(L);
                    foreach (JsonProperty prop in el.EnumerateObject())
                    {
                        int parent = path.Length;
                        string key = prop.Name;
                        path.Append('.').Append(key);
                        if (TryDecodeJsonElement(L, prop.Value, valSchema, path, out Value dv2, out Table? bad)) dict.Entries[Value.FromText(key)] = dv2;
                        else Collect(L, ref err, bad!);
                        path.Length = parent;
                    }
                    if (err != null) return false;
                    val = Value.FromUserdata(dict);
                    return true;
                }
            case "rec":
                if (el.ValueKind != JsonValueKind.Object)
                {
                    err = MakeError("type_mismatch", path, $"expected object, got {KindLabel(el.ValueKind)}");
                    return false;
                }
                {
                    var rec = new Table();
                    bool ro = schema.TryGetProperty("ro", out JsonElement roEl) && roEl.GetBoolean();
                    foreach (JsonElement f in schema.GetProperty("fields").EnumerateArray())
                    {
                        string fname = f.GetProperty("n").GetString()!;
                        bool opt = f.TryGetProperty("opt", out JsonElement optEl) && optEl.GetBoolean();
                        JsonElement ftype = f.GetProperty("t");
                        int parent = path.Length;

                        if (!el.TryGetProperty(fname, out JsonElement propVal))
                        {
                            if (opt || IsOptionalSchema(ftype))
                            {
                                rec.SetStr(LuaText.Encode(fname), Value.Nil);
                                continue;
                            }
                            Collect(L, ref err, MakeError("missing_field", path.Append('.').Append(fname), $"missing required field '{fname}'"));
                            path.Length = parent;
                            continue;
                        }
                        path.Append('.').Append(fname);
                        if (TryDecodeJsonElement(L, propVal, ftype, path, out Value fv, out Table? bad)) rec.SetStr(LuaText.Encode(fname), fv);
                        else Collect(L, ref err, bad!);
                        path.Length = parent;
                    }
                    if (err != null) return false;
                    rec.Metatable = MetaOf(L, schema);
                    if (ro) CollectionsLib.FreezeValue(Value.FromTable(rec), new HashSet<object>(ReferenceEqualityComparer.Instance));
                    val = Value.FromTable(rec);
                    return true;
                }
            default:
                val = JsonToPlainValue(L, el);
                return true;
        }
    }

    /// <summary>Exact numbers are made by their library from the digits as written, so 0.1 stays 0.1 and 10.10 keeps its places.</summary>
    private static bool TryReadExact(LuaState L, string digits, JsonElement schema, out Value val)
    {
        Value read = L.MetaFor(schema.GetProperty("name").GetString()!).GetStr("__read");
        val = read.IsNil ? Value.Nil : L.Call(read, Value.FromText(digits))[0];
        return !val.IsNil;
    }

    private static bool TryDecodeCsvCell(LuaState L, string cell, JsonElement schema, string path, out Value val, out Table? err)
    {
        err = null;
        val = Value.Nil;
        string kind = schema.GetProperty("k").GetString()!;
        switch (kind)
        {
            case "opt":
                if (cell.Length == 0) { val = Value.Nil; return true; }
                return TryDecodeCsvCell(L, cell, schema.GetProperty("t"), path, out val, out err);
            case "exact":
                if (TryReadExact(L, cell, schema, out val)) return true;
                err = MakeError("type_mismatch", path, $"expected a decimal number, got '{cell}'");
                return false;
            case "str":
            case "any":
                val = Value.FromText(cell);
                return true;
            case "int":
                if (long.TryParse(cell.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv))
                {
                    val = Value.FromInt(iv);
                    return true;
                }
                err = MakeError("type_mismatch", path, $"expected integer, got '{cell}'");
                return false;
            case "num":
                if (long.TryParse(cell.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long niv))
                {
                    val = Value.FromInt(niv);
                    return true;
                }
                if (double.TryParse(cell.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
                {
                    val = Value.FromFloat(dv);
                    return true;
                }
                err = MakeError("type_mismatch", path, $"expected number, got '{cell}'");
                return false;
            case "bool":
                string b = cell.Trim().ToLowerInvariant();
                if (b is "true" or "1" or "yes") { val = Value.True; return true; }
                if (b is "false" or "0" or "no") { val = Value.False; return true; }
                err = MakeError("type_mismatch", path, $"expected boolean, got '{cell}'");
                return false;
            case "enum":
                foreach (JsonElement allowed in schema.GetProperty("vals").EnumerateArray())
                {
                    if (allowed.GetString() == cell)
                    {
                        val = Value.FromText(cell);
                        return true;
                    }
                }
                err = MakeError("invalid_enum", path, $"invalid enum value '{cell}'");
                return false;
            case "ienum":
                if (long.TryParse(cell.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long iev))
                {
                    foreach (JsonProperty p in schema.GetProperty("vals").EnumerateObject())
                        if (p.Value.GetInt64() == iev) { val = Value.FromInt(iev); return true; }
                }
                if (schema.GetProperty("vals").TryGetProperty(cell.Trim(), out JsonElement mapped))
                {
                    val = Value.FromInt(mapped.GetInt64());
                    return true;
                }
                err = MakeError("invalid_enum", path, $"invalid integer enum value '{cell}'");
                return false;
            default:
                err = MakeError("type_mismatch", path, $"unsupported CSV field schema '{kind}'");
                return false;
        }
    }

    private static Value JsonToPlainValue(LuaState L, JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => Value.Nil,
        JsonValueKind.True => Value.True,
        JsonValueKind.False => Value.False,
        JsonValueKind.Number => el.TryGetInt64(out long iv) ? Value.FromInt(iv) : Value.FromFloat(el.GetDouble()),
        JsonValueKind.String => Value.FromText(el.GetString()!),
        JsonValueKind.Array => DecodePlainList(L, el),
        JsonValueKind.Object => DecodePlainDict(L, el),
        _ => Value.Nil,
    };

    private static Value DecodePlainList(LuaState L, JsonElement el)
    {
        var list = new LuaList(L);
        foreach (JsonElement item in el.EnumerateArray())
            list.Items.Add(JsonToPlainValue(L, item));
        return Value.FromUserdata(list);
    }

    private static Value DecodePlainDict(LuaState L, JsonElement el)
    {
        var dict = new LuaDict(L);
        foreach (JsonProperty prop in el.EnumerateObject())
            dict.Entries[Value.FromText(prop.Name)] = JsonToPlainValue(L, prop.Value);
        return Value.FromUserdata(dict);
    }

    // openQuote: the row (0 is the header) whose quoted value never ends, or -1. quotedEmpty: the cells written as "".
    /// <summary>
    /// What separates the cells: a comma, or, when the header has none, a semicolon or a tab.
    /// Spreadsheets write semicolons in countries where the comma is the decimal sign.
    /// </summary>
    private static char SeparatorOf(string text)
    {
        bool quoted = false, semicolon = false, tab = false;
        foreach (char c in text)
        {
            if (c == '"') quoted = !quoted;
            else if (quoted) continue;
            else if (c is '\r' or '\n') break;
            else if (c == ',') return ',';
            else if (c == ';') semicolon = true;
            else if (c == '\t') tab = true;
        }
        return semicolon ? ';' : tab ? '\t' : ',';
    }

    private static List<List<string>> ParseCsvRows(string text, out int openQuote, out HashSet<(int Row, int Column)> quotedEmpty)
    {
        quotedEmpty = [];
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;
        int i = 0;
        char separator = SeparatorOf(text);
        while (i < text.Length)
        {
            char ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i += 2; }
                    else { inQuotes = false; if (cell.Length == 0) quotedEmpty.Add((rows.Count, row.Count)); i++; }
                }
                else { cell.Append(ch); i++; }
            }
            else
            {
                if (ch == '"' && cell.Length == 0) { inQuotes = true; i++; }
                else if (ch == separator) { row.Add(cell.ToString()); cell.Clear(); i++; }
                else if (ch == '\r' || ch == '\n')
                {
                    row.Add(cell.ToString()); cell.Clear();
                    rows.Add(row); row = new List<string>();
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i += 2;
                    else i++;
                }
                else { cell.Append(ch); i++; }
            }
        }
        openQuote = inQuotes ? rows.Count : -1;
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }
        return rows;
    }

    private static Table MakeError(string kind, StringBuilder path, string message) =>
        MakeError(kind, path.ToString(), message);

    private static Table MakeError(string kind, string path, string message)
    {
        var t = new Table();
        t.SetStr("kind", Value.FromText(kind));
        t.SetStr("path", Value.FromText(path));
        t.SetStr("message", Value.FromText(message));
        return t;
    }

    private static string KindLabel(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Number => "number",
        JsonValueKind.String => "string",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        _ => "undefined",
    };
}
