using RegForge.Core.Model;

namespace Cameo.RegForge;

/// <summary>Reusable register layouts. External signals and peripheral behavior belong to the host design.</summary>
internal static class Components
{
    private sealed record Word(string Suffix, FieldAccess Access, HwAccess Hardware,
        RegisterKind Kind = RegisterKind.Standard);

    private static readonly Word Status = new("", FieldAccess.Ro, HwAccess.Write);
    private static readonly Word Control = new("", FieldAccess.Rw, HwAccess.Read);
    private static readonly Word Counter = Status with { Kind = RegisterKind.Counter };

    // Multiword layouts use consecutive 32-bit words within each instance.
    private static Word[] Layout(string name) => name switch
    {
        "counter" => [Counter],
        "interrupt" => [new("_pending", FieldAccess.W1c, HwAccess.Set), Control with { Suffix = "_enable" }],
        "fifo" => [Status with { Suffix = "_data", Kind = RegisterKind.FifoRx }, Status with { Suffix = "_level" }],
        "gpio" => [Status with { Suffix = "_in" }, Control with { Suffix = "_out" }, Control with { Suffix = "_direction" }],
        "timer" => [Control with { Suffix = "_period" }, Control with { Suffix = "_enable" }, Counter with { Suffix = "_ticks" }],
        "telemetry" => [Status],
        "version" => [new("", FieldAccess.Ro, HwAccess.None)],
        "scratch" => [Control],
        "statistics" => [Counter with { Suffix = "_total" }, Counter with { Suffix = "_errors" }],
        _ => throw new InvalidDataException("Unknown register component")
    };

    internal static IEnumerable<RegisterDef> Expand(Register r)
    {
        var layout = Layout(r.Component);
        if (r.Access != "rw" || r.Reset != 0 && r.Component is not ("version" or "scratch"))
            throw new InvalidDataException($"Unsupported access or reset on {r.Name}");
        if (r.Count > 1 && r.Stride < (ulong)layout.Length * 4)
            throw new InvalidDataException($"Instance stride overlaps {r.Name}");
        var instances = new StructuralTemplate<Register, Instance>((_, i) => i);
        foreach (var instance in instances.Expand(r, r.Name, r.Offset, r.Count, r.Stride))
        for (int i = 0; i < layout.Length; i++)
        {
            var word = layout[i];
            var reg = new RegisterDef { Name = instance.Name + word.Suffix, Offset = instance.Offset + (ulong)i * 4,
                Kind = word.Kind, Description = r.Component };
            reg.Fields.Add(new FieldDef { Name = "value_bits", Msb = 31, DeclaredHigh = 31,
                Access = word.Access, HwAccess = word.Hardware, ResetValue = r.Reset });
            yield return reg;
        }
    }
}
