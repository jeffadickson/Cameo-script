using Cameo;
using RegForge.Core.Model;
using RegForge.Core.Validation;
using RegForge.Core.Generators.Software;
using System.Text.Json;

namespace Cameo.RegForge;

/// <summary>Typed register input. All offsets and strides are byte counts.</summary>
public sealed record Register(string Name, ulong Offset, string Access, ulong Reset, int Count, ulong Stride, string Component);

/// <summary>32-bit register bank on a 12-bit byte-addressed bus.</summary>
public sealed record Bank(string Name, ulong ClockHz, Register[] Registers);

/// <summary>Optional adapter. The main language and its tools have no RegForge dependency.</summary>
public static class Adapter
{
    private static readonly StructuralTemplate<Register, RegisterDef> Factory = new((r, i) =>
    {
        var reg = new RegisterDef { Name = i.Name, Offset = i.Offset };
        var (access, hw) = r.Access switch
        {
            "rw" => (FieldAccess.Rw, HwAccess.Read),
            "ro" => (FieldAccess.Ro, HwAccess.Write),
            "w1c" => (FieldAccess.W1c, HwAccess.Set),
            _ => throw new InvalidDataException("Unknown access")
        };
        reg.Fields.Add(new FieldDef { Name = "value_bits", Msb = 31, DeclaredHigh = 31,
            Access = access, HwAccess = hw, ResetValue = r.Reset });
        return reg;
    });

    /// <summary>Validate authored data, expand instances and run native elaboration exactly once.</summary>
    public static RegisterBlock Load(string path, Action<global::RegForge.Core.Model.Diagnostic>? report = null)
    {
        var schema = Path.Combine(AppContext.BaseDirectory, "block.schema.json");
        var bank = CameoConfig.Load(schema, path).Bind<Bank>();
        if (!System.Text.RegularExpressions.Regex.IsMatch(bank.Name, @"\A[A-Za-z_][A-Za-z0-9_]*\z"))
            throw new InvalidDataException("Invalid block name");
        var block = new RegisterBlock { Name = bank.Name, BusClockHz = bank.ClockHz, AutoHealth = false };
        foreach (var r in bank.Registers)
        {
            if (r.Component != "register")
            {
                block.Registers.AddRange(Components.Expand(r));
                if (block.Registers.Count > 1024) throw new InvalidDataException("Bank exceeds 1024 words");
                continue;
            }
            if (block.Registers.Count + r.Count > 1024) throw new InvalidDataException("Bank exceeds 1024 words");
            block.Registers.AddRange(Factory.Expand(r, r.Name, r.Offset, r.Count, r.Stride));
        }
        var results = DesignRuleChecker.ElaborateAndValidate(block);
        foreach (var diagnostic in results) report?.Invoke(diagnostic);
        if (results.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new InvalidDataException(string.Join("\n", results.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return block;
    }

    // Project the elaborated bank rather than the author's compact declarations.
    // The template sees exactly the register names and byte offsets accepted by DRC.
    private static string Report(RegisterBlock block, string path)
    {
        string schema = Path.Combine(AppContext.BaseDirectory, "register-map.schema.json");
        var spec = ConfigSource.Parse(File.ReadAllText(schema), schema);
        var values = new
        {
            name = block.Name, clockHz = block.BusClockHz,
            registers = block.Registers.Select(reg => new
            {
                name = reg.Name, offset = reg.Offset, width = reg.Width, kind = reg.Kind.ToString()
            })
        };
        var data = CameoConfig.Resolve(spec.Root, ConfigSource.Parse(JsonSerializer.Serialize(values)));
        return Templates.TemplateDocument.Load(path, schema).Render(data);
    }

    /// <summary>Emit RegForge's register map or a templated report after validation succeeds.</summary>
    public static int Main(string[] args)
    {
        if (args is not ([_] or [_, "--template", _]))
        {
            Console.Error.WriteLine("Expected BANK [--template FILE]");
            return 2;
        }
        try
        {
            var block = Load(args[0], d => { if (d.Severity != DiagnosticSeverity.Error) Console.Error.WriteLine(d); });
            Console.Write(args.Length == 1 ? RegMapJsonGenerator.Generate(block) : Report(block, args[2]));
            return 0;
        }
        catch (Exception ex) when (ex is ConfigException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
