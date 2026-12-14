namespace Cameo.Runtime.Types;

// Private build artifact. The reader and generator are compiled from the same
// sources. IDs are local to one profile and preserve recursive type identity.
internal enum PreludeKind : byte
{
    Variable, Function, Overloads, Record, Instance, Array, Map, Union, Tuple, Literal, Enum, Quantity
}

internal sealed class PreludeImage
{
    internal static readonly PrimType[] Primitives =
    [
        PrimType.Any, PrimType.Nil, PrimType.Boolean, PrimType.Integer,
        PrimType.Number, PrimType.String, PrimType.Thread, PrimType.Unknown
    ];

    // One immutable index per profile. No stream cursor or mutable semantic
    // type is shared across checkers, even for simultaneous first lookups.
    private sealed class Profile
    {
        internal readonly byte[] Bodies;
        internal readonly string?[] Names;
        internal readonly Dictionary<string, int> Globals = new(StringComparer.Ordinal);
        internal readonly int[] Offsets;

        internal Profile(bool tagged)
        {
            using var stream = typeof(PreludeImage).Assembly.GetManifestResourceStream("Cameo.Runtime.prelude.bin")
                ?? throw new InvalidDataException("Missing standard declarations");
            using var reader = new BinaryReader(stream);
            int taggedOffset = reader.ReadInt32();
            if (tagged) stream.Position = taggedOffset;
            int index = reader.ReadInt32();
            Bodies = reader.ReadBytes(index - sizeof(int));
            Names = new string?[reader.Read7BitEncodedInt() + 1];
            for (int i = 1; i < Names.Length; i++) Names[i] = reader.ReadString();
            int count = reader.Read7BitEncodedInt();
            Globals.EnsureCapacity(count);
            for (int i = 0; i < count; i++)
                Globals.Add(Names[reader.Read7BitEncodedInt()]!, reader.Read7BitEncodedInt() - sizeof(int));
            Offsets = new int[reader.Read7BitEncodedInt() + Primitives.Length + 1];
            for (int i = Primitives.Length + 1; i < Offsets.Length; i++)
                Offsets[i] = reader.Read7BitEncodedInt() - sizeof(int);
        }
    }

    private static readonly Lazy<Profile> Legacy = new(() => new(false));
    private static readonly Lazy<Profile> CameoProfile = new(() => new(true));
    private readonly Profile profile;
    private readonly BinaryReader input;
    private readonly TType?[] types;

    internal PreludeImage(bool tagged)
    {
        profile = (tagged ? CameoProfile : Legacy).Value;
        input = new BinaryReader(new MemoryStream(profile.Bodies, writable: false));
        types = new TType?[profile.Offsets.Length];
        Primitives.CopyTo(types, 1);
    }

    internal static Dictionary<string, int>.KeyCollection GlobalNames(bool tagged) =>
        (tagged ? CameoProfile : Legacy).Value.Globals.Keys;
    private int Count() => input.Read7BitEncodedInt();
    private string? Name() => profile.Names[Count()];

    internal VarInfo ReadGlobal(string name)
    {
        input.BaseStream.Position = profile.Globals[name];
        return new VarInfo
        {
            Name = name, Type = ReadType(), TypeDef = ReadType(), Attrib = Name(),
            IsGlobal = input.ReadBoolean(), Line = Count(), Col = Count(),
            AliasParams = OptionalTypes<TypeVar>()
        };
    }

    private void Fields(Dictionary<string, TType> target)
    {
        int count = Count();
        target.EnsureCapacity(count);
        for (int i = 0; i < count; i++) target.Add(Name()!, ReadType()!);
    }

    private List<T> ReadTypes<T>(List<T> target) where T : TType
    {
        int count = Count();
        target.Capacity = count;
        for (int i = 0; i < count; i++) target.Add((T)ReadType()!);
        return target;
    }

    private List<T>? OptionalTypes<T>() where T : TType =>
        input.ReadBoolean() ? ReadTypes<T>([]) : null;

    private TType? ReadType()
    {
        int id = Count();
        if (id == 0 || types[id] != null) return types[id];
        long resume = input.BaseStream.Position;
        input.BaseStream.Position = profile.Offsets[id];
        TType value = ReadBody(id);
        input.BaseStream.Position = resume;
        return value;
    }

    // Publish each shell before its children. A method receiver, for instance,
    // may point back to the record that owns that method.
    private TType ReadBody(int id)
    {
        T Register<T>(T value) where T : TType
        {
            types[id] = value;
            return value;
        }

        switch ((PreludeKind)input.ReadByte())
        {
            case PreludeKind.Variable:
                var v = Register(new TypeVar(Name()!));
                v.Constraint = ReadType();
                return v;
            case PreludeKind.Function:
                var f = Register(new FuncType());
                f.TypeParams = OptionalTypes<TypeVar>();
                ReadTypes(f.Params);
                int optional = Count();
                f.Optional.Capacity = optional;
                for (int i = 0; i < optional; i++) f.Optional.Add(input.ReadBoolean());
                if (input.ReadBoolean())
                {
                    int count = Count();
                    f.ParamNames = new(count);
                    for (int i = 0; i < count; i++) f.ParamNames.Add(Name());
                }
                f.VarArg = ReadType();
                ReadTypes(f.Returns);
                f.RetVarArg = input.ReadBoolean();
                f.IsBare = input.ReadBoolean();
                f.IsMethod = input.ReadBoolean();
                f.SelfNamed = input.ReadBoolean();
                f.LaxArity = input.ReadBoolean();
                return f;
            case PreludeKind.Overloads:
                var p = Register(new PolyType());
                ReadTypes(p.Overloads);
                return p;
            case PreludeKind.Record:
                var r = Register(new RecordType { Name = Name()!, File = Name()!, WhereSource = Name() });
                r.IsInterface = input.ReadBoolean();
                r.IsUserdata = input.ReadBoolean();
                r.IsAnonymous = input.ReadBoolean();
                r.TypeParams = OptionalTypes<TypeVar>();
                Fields(r.Fields);
                int size = Count();
                r.FieldOrder.Capacity = size;
                for (int i = 0; i < size; i++) r.FieldOrder.Add(Name()!);
                Fields(r.MetaFields);
                Fields(r.Nested);
                r.ArrayElem = ReadType();
                r.TupleElems = OptionalTypes<TType>();
                ReadTypes(r.Interfaces);
                return r;
            case PreludeKind.Quantity:
                // Loading the definition may already have materialized this
                // immutable quantity through one of the definition's fields.
                var def = (RecordType)ReadType()!;
                return types[id] ??= new QuantityType(def, new PhysicalDimension(
                    input.ReadInt32(), input.ReadInt32(), input.ReadInt32(), input.ReadInt32(),
                    input.ReadInt32(), input.ReadInt32(), input.ReadInt32()));
            case PreludeKind.Instance:
                var inst = Register(new InstType(null!, []));
                inst.Def = (RecordType)ReadType()!;
                ReadTypes(inst.Args);
                return inst;
            case PreludeKind.Array:
                var array = Register(new ArrayType(null!));
                array.Elem = ReadType()!;
                return array;
            case PreludeKind.Map:
                var map = Register(new MapType(null!, null!));
                map.Key = ReadType()!;
                map.Value = ReadType()!;
                return map;
            case PreludeKind.Union:
                var union = Register(new UnionType([]));
                ReadTypes(union.Members);
                return union;
            case PreludeKind.Tuple:
                var tuple = Register(new TupleType([]));
                ReadTypes(tuple.Elems);
                return tuple;
            case PreludeKind.Literal:
                return Register(new StringLitType(Name()!));
            case PreludeKind.Enum:
                var e = Register(new EnumType { Name = Name()! });
                int values = Count();
                for (int i = 0; i < values; i++)
                {
                    string value = Name()!;
                    e.Order.Add(value);
                    e.Values.Add(value);
                }
                return e;
            default:
                throw new InvalidDataException("Invalid prelude type");
        }
    }
}
