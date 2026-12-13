using System.Collections.Immutable;
using System.Globalization;

namespace Cameo;

/// <summary>Identity and byte address passed to a typed component factory.</summary>
public readonly record struct Instance(string Name, int Index, ulong Offset);

/// <summary>Expand a pure component factory without generating or reparsing source text.</summary>
public sealed class StructuralTemplate<TOptions,TNode>(Func<TOptions,Instance,TNode> build)
{
    /// <summary>Check the full address range before constructing any instances. Stride is in bytes.</summary>
    public ImmutableArray<TNode> Expand(TOptions options, string name, ulong offset, int count = 1, ulong stride = 0)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128 || char.IsAsciiDigit(name[0]) ||
            name.Any(c => c != '_' && !char.IsAsciiLetterOrDigit(c)))
            throw ConfigSchema.Invalid("Expected a component identifier");
        if (count is < 1 or > 65536 || (count > 1 && (stride == 0 || stride > (ulong.MaxValue - offset) / (ulong)(count - 1))))
            throw ConfigSchema.Invalid($"Invalid count, stride or address overflow for {name}");
        var result = ImmutableArray.CreateBuilder<TNode>(count);
        for (int i = 0; i < count; i++)
        {
            var id = count == 1 ? name : name + "_" + i.ToString(CultureInfo.InvariantCulture);
            result.Add(build(options, new(id, i, offset + stride * (ulong)i)));
        }
        return result.MoveToImmutable();
    }
}
