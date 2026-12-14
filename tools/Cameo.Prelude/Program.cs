using Cameo.Runtime.Types;

if (args is not [var destination]) throw new ArgumentException("Expected output path");
using var image = new MemoryStream();
using var output = new BinaryWriter(image);
output.Write(0);
try
{
    WriteProfile(false);
    int offset = checked((int)image.Position);
    WriteProfile(true);
    image.Position = 0;
    output.Write(offset);
    File.WriteAllBytes(destination, image.ToArray());
    return 0;
}
catch (InvalidDataException ex)
{
    Console.Error.WriteLine($"Invalid standard declarations: {ex.Message}");
    return 1;
}

void WriteProfile(bool taggedResults)
{
    var checker = new TypeChecker(null, taggedResults);
    if (checker.PreludeErrors.Count != 0)
        throw new InvalidDataException(string.Join(Environment.NewLine, checker.PreludeErrors));
    new PreludeWriter(output, checker).WriteGlobals(checker.BuildGlobals);
}

// Only declaration types are supported. Fail the build on new shapes instead
// of silently erasing their semantics. Keep field order paired with PreludeImage.
internal sealed class PreludeWriter(BinaryWriter output, TypeChecker checker)
{
    private readonly Dictionary<TType, int> types = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> names = new(StringComparer.Ordinal);

    // IDs are assigned on first encounter. Writing each body separately
    // allows a checker to follow just the references it actually needs.
    private readonly List<TType> pending = [];
    private readonly List<string> strings = [];

    internal void WriteGlobals(Scope globals)
    {
        foreach (var primitive in PreludeImage.Primitives) types.Add(primitive, types.Count + 1);
        long start = output.BaseStream.Position;
        output.Write(0);
        var globalsIndex = new List<(int Name, int Offset)>();
        foreach (var v in globals.Vars.Values)
        {
            if (v.IsMacro || v.IsForward || v.Declared != null || v.DeclNode != null || v.LooseUnion ||
                v.IsDistinct || (v.AliasNode != null && v.TypeDef == null))
                throw new InvalidDataException($"Unsupported prelude global {v.Name}");
            globalsIndex.Add((NameId(v.Name), Offset()));
            Type(v.Type);
            Type(v.TypeDef);
            Name(v.Attrib);
            output.Write(v.IsGlobal);
            Count(v.Line);
            Count(v.Col);
            OptionalTypes(v.AliasParams);
        }
        var offsets = new List<int>();
        // Writing a body can enqueue more types, including recursive references.
        for (int i = 0; i < pending.Count; i++)
        {
            offsets.Add(Offset());
            WriteBody(pending[i]);
        }
        int index = Offset();
        Count(strings.Count);
        foreach (string name in strings) output.Write(name);
        Count(globalsIndex.Count);
        foreach (var entry in globalsIndex) { Count(entry.Name); Count(entry.Offset); }
        Count(offsets.Count);
        foreach (int offset in offsets) Count(offset);
        long end = output.BaseStream.Position;
        output.BaseStream.Position = start;
        output.Write(index);
        output.BaseStream.Position = end;

        int Offset() => checked((int)(output.BaseStream.Position - start));
    }

    private void Count(int count) => output.Write7BitEncodedInt(count);

    private int NameId(string name)
    {
        if (names.TryGetValue(name, out int id)) return id;
        strings.Add(name);
        names.Add(name, strings.Count);
        return strings.Count;
    }

    private void Name(string? name) => Count(name == null ? 0 : NameId(name));

    private void Fields(Dictionary<string, TType> fields)
    {
        Count(fields.Count);
        foreach (var (name, type) in fields) { Name(name); Type(type); }
    }

    private void Types<T>(List<T> items) where T : TType
    {
        Count(items.Count);
        foreach (var item in items) Type(item);
    }

    private void OptionalTypes<T>(List<T>? items) where T : TType
    {
        output.Write(items != null);
        if (items != null) Types(items);
    }

    private void Type(TType? type)
    {
        if (type == null) { Count(0); return; }
        if (types.TryGetValue(type, out int id)) { Count(id); return; }
        types.Add(type, types.Count + 1);
        Count(types.Count);
        pending.Add(type);
    }

    private void WriteBody(TType type)
    {
        if (type is RecordType { Filled: false } record) checker.CompleteRecord(record);
        switch (type)
        {
            case TypeVar v:
                Kind(PreludeKind.Variable);
                Name(v.Name);
                Type(v.Constraint);
                break;
            case FuncType f when !f.IsMacroExp && f.Macro == null && f.MacroFile == null:
                Kind(PreludeKind.Function);
                OptionalTypes(f.TypeParams);
                Types(f.Params);
                Count(f.Optional.Count);
                foreach (bool flag in f.Optional) output.Write(flag);
                output.Write(f.ParamNames != null);
                if (f.ParamNames != null)
                {
                    Count(f.ParamNames.Count);
                    foreach (string? name in f.ParamNames) Name(name);
                }
                Type(f.VarArg);
                Types(f.Returns);
                output.Write(f.RetVarArg);
                output.Write(f.IsBare);
                output.Write(f.IsMethod);
                output.Write(f.SelfNamed);
                output.Write(f.LaxArity);
                break;
            case PolyType p:
                Kind(PreludeKind.Overloads);
                Types(p.Overloads);
                break;
            case RecordType r when r.Filled && !r.Filling && r.Visibility == null && r.ReadOnly == null &&
                r.Unimplemented == null && r.ClassDefines == null && r.ClassRange == null &&
                r.CameoMetatableVar == null && r.CameoRecordId == null && !r.IsCameoRecord && r.OptionalFields == null &&
                r.CameoMethodNames == null && !r.IsReadonly && !r.IsAlgebraicUnion && r.UnionId == null && r.UnionCases == null:
                Kind(PreludeKind.Record);
                Name(r.Name);
                Name(r.File);
                Name(r.WhereSource);
                output.Write(r.IsInterface);
                output.Write(r.IsUserdata);
                output.Write(r.IsAnonymous);
                OptionalTypes(r.TypeParams);
                Fields(r.Fields);
                Count(r.FieldOrder.Count);
                foreach (string name in r.FieldOrder) Name(name);
                Fields(r.MetaFields);
                Fields(r.Nested);
                Type(r.ArrayElem);
                OptionalTypes(r.TupleElems);
                Types(r.Interfaces);
                break;
            case QuantityType q:
                Kind(PreludeKind.Quantity);
                Type(q.Def);
                var d = q.Dimension;
                output.Write(d.Length);
                output.Write(d.Mass);
                output.Write(d.Time);
                output.Write(d.Current);
                output.Write(d.Temperature);
                output.Write(d.Amount);
                output.Write(d.Luminosity);
                break;
            case InstType inst:
                Kind(PreludeKind.Instance);
                Type(inst.Def);
                Types(inst.Args);
                break;
            case ArrayType array:
                Kind(PreludeKind.Array);
                Type(array.Elem);
                break;
            case MapType map:
                Kind(PreludeKind.Map);
                Type(map.Key);
                Type(map.Value);
                break;
            case UnionType union:
                Kind(PreludeKind.Union);
                Types(union.Members);
                break;
            case TupleType tuple:
                Kind(PreludeKind.Tuple);
                Types(tuple.Elems);
                break;
            case StringLitType literal:
                Kind(PreludeKind.Literal);
                Name(literal.Value);
                break;
            case EnumType e when !e.IsIntEnum && e.IntValues == null && e.Values.SetEquals(e.Order):
                Kind(PreludeKind.Enum);
                Name(e.Name);
                Count(e.Order.Count);
                foreach (string value in e.Order) Name(value);
                break;
            default:
                throw new InvalidDataException($"Unsupported prelude declaration {type.GetType().Name} {type}");
        }
    }

    private void Kind(PreludeKind kind) => output.Write((byte)kind);
}
