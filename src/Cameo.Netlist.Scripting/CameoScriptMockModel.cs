using System.Globalization;
using System.Text;
using Cameo;
using Cameo.Cosim;
using Cameo.Runtime;
using Cameo.Runtime.Interop;
using Cameo.Runtime.Vm;

namespace Cameo.Netlist.Scripting;

/// <summary>
/// Registration extensions connecting <see cref="CameoScriptMockModel"/> into
/// <see cref="MockModelRegistry"/> so declarative <c>kind="cameo.mock.script"</c>
/// blocks execute identically across Spice V2, VeloSim, and SharpTestBench.
/// </summary>
public static class CameoCosimRegistryExtensions
{
    public static MockModelRegistry RegisterCameoScriptMocks(this MockModelRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register("cameo.mock.script", CameoScriptMockModel.FromBlock);
        return registry;
    }

    public static MockModelRegistry CreateDefaultWithCameoScripts() =>
        MockModelRegistry.CreateDefault().RegisterCameoScriptMocks();
}

/// <summary>
/// Hermetic Cameo-scripted behavioral co-simulation mock (<c>kind="cameo.mock.script"</c>).
/// Lets engineers specify custom peripherals (watchdogs, PWM controllers, custom bus slaves,
/// protocol fault injectors) in concise .cameo code with deterministic binary checkpoint/rollback
/// via <see cref="SnapshotState"/> / <see cref="RestoreState"/>.
/// Executes strictly on discrete digital evaluation steps — never inside the C++20 Spice Newton hot loop.
/// </summary>
public sealed class CameoScriptMockModel : ICosimModel, IDisposable
{
    private readonly string _scriptSource;
    private readonly FlagshipAnalogIoProfile _analogIo;
    private readonly long _maxStepsPerEval;
    private readonly bool _typeCheck;
    private readonly SortedDictionary<string, long> _registers = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, double> _doubleRegisters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _parameters;
    private double _currentAmps;
    private long _evalCount;

    private CameoEngine? _engine;
    private ScriptMockContext? _context;
    private Value _onEvalFn = Value.Nil;
    private bool _hasOnEvalFn;

    public CameoScriptMockModel(
        string instanceName,
        string scriptSource,
        string protocol = "custom",
        IReadOnlyList<FlagshipPortDef>? ports = null,
        IReadOnlyDictionary<string, double>? parameters = null,
        FlagshipAnalogIoProfile? analogIo = null,
        long maxStepsPerEval = 250_000,
        bool typeCheck = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptSource);
        InstanceName = instanceName.Trim();
        _scriptSource = scriptSource;
        Protocol = string.IsNullOrWhiteSpace(protocol) ? "custom" : protocol.Trim();
        Ports = ports?.ToList() ?? [];
        _parameters = parameters is not null
            ? new Dictionary<string, double>(parameters, StringComparer.Ordinal)
            : new Dictionary<string, double>(StringComparer.Ordinal);
        _analogIo = analogIo ?? new FlagshipAnalogIoProfile();
        _maxStepsPerEval = Math.Max(1_000, maxStepsPerEval);
        _typeCheck = typeCheck;
        _currentAmps = _analogIo.IStandbyAmps;

        InitializeEngine();
    }

    public static CameoScriptMockModel FromBlock(FlagshipMockBlock block)
    {
        if (string.IsNullOrWhiteSpace(block.ScriptSource))
        {
            throw new ArgumentException($"Mock '{block.Name}' of kind '{block.KindId}' requires a non-empty script source.");
        }
        return new CameoScriptMockModel(
            instanceName: block.Name,
            scriptSource: block.ScriptSource,
            protocol: block.Protocol,
            ports: block.Ports,
            parameters: block.Parameters,
            analogIo: block.AnalogIo);
    }

    public string InstanceName { get; }
    public string KindId => "cameo.mock.script";
    public string Protocol { get; }
    public IReadOnlyList<FlagshipPortDef> Ports { get; }
    public long EvaluationCount => _evalCount;

    public long GetRegister(string name, long defaultValue = 0) =>
        _registers.TryGetValue(name, out var v) ? v : defaultValue;

    public void Reset(CosimResetContext context)
    {
        _registers.Clear();
        _doubleRegisters.Clear();
        _currentAmps = _analogIo.IStandbyAmps;
        _evalCount = 0;
        InitializeEngine();
    }

    public void Evaluate(
        CosimTime time,
        IReadOnlyDictionary<string, CosimVector> inputs,
        IDictionary<string, CosimVector> outputs,
        ICosimEventSink events)
    {
        if (_engine is null || _context is null)
        {
            InitializeEngine();
        }

        _evalCount++;
        _context!.BeginStep(time, inputs, outputs, events);
        try
        {
            if (_hasOnEvalFn)
            {
                _engine!.State.Call(_onEvalFn, [Value.FromFloat(time.Nanoseconds)]);
            }
            else
            {
                var run = _engine!.TryRunString(_scriptSource, $"{InstanceName}.cameo");
                ThrowIfRunFailed(run);
            }
        }
        finally
        {
            _context.EndStep();
        }
    }

    public CosimAnalogLoad GetAnalogLoad() =>
        new(_currentAmps, _analogIo.ROutOhms, _analogIo.CPinFarads);

    public byte[] SnapshotState()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0x434D_534Bu); // "CMSK"
        bw.Write(_evalCount);
        bw.Write(_currentAmps);
        bw.Write(_registers.Count);
        foreach (var (k, v) in _registers)
        {
            bw.Write(k);
            bw.Write(v);
        }
        bw.Write(_doubleRegisters.Count);
        foreach (var (k, v) in _doubleRegisters)
        {
            bw.Write(k);
            bw.Write(v);
        }
        bw.Flush();
        return ms.ToArray();
    }

    public void RestoreState(ReadOnlySpan<byte> state)
    {
        using var ms = new MemoryStream(state.ToArray(), writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        if (br.ReadUInt32() != 0x434D_534Bu)
            throw new InvalidDataException($"Invalid CameoScriptMockModel snapshot header for '{InstanceName}'.");
        _evalCount = br.ReadInt64();
        _currentAmps = br.ReadDouble();
        _registers.Clear();
        int regCount = br.ReadInt32();
        for (int i = 0; i < regCount; i++)
        {
            string k = br.ReadString();
            long v = br.ReadInt64();
            _registers[k] = v;
        }
        _doubleRegisters.Clear();
        int dblCount = br.ReadInt32();
        for (int i = 0; i < dblCount; i++)
        {
            string k = br.ReadString();
            double v = br.ReadDouble();
            _doubleRegisters[k] = v;
        }
    }

    public void Dispose()
    {
        _engine?.Dispose();
        _engine = null;
        _context = null;
        _onEvalFn = Value.Nil;
        _hasOnEvalFn = false;
    }

    private void InitializeEngine()
    {
        _engine?.Dispose();
        _engine = CameoEngine.CreateHermetic(maxSteps: _maxStepsPerEval, typeCheck: _typeCheck);
        _context = new ScriptMockContext(this);
        _engine.Expose("mock", _context);

        foreach (var (k, v) in _parameters.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            _engine.DefineValue(k, v);
        }

        // In Cameo, top-level `fn on_eval(...)` declares a chunk-local function.
        // If present without an explicit top-level return, return `on_eval` so the host
        // can invoke the compiled closure directly on each discrete Evaluate step.
        string loadSource = _scriptSource;
        if (loadSource.Contains("fn on_eval", StringComparison.Ordinal) &&
            !loadSource.TrimEnd().EndsWith("return on_eval", StringComparison.Ordinal))
        {
            loadSource = loadSource + "\nreturn on_eval\n";
        }

        var loadRun = _engine.TryRunString(loadSource, $"{InstanceName}.cameo");
        ThrowIfRunFailed(loadRun);

        Value candidate = Value.Nil;
        if (loadRun.Value is RunCompleted done && done.Values.Length > 0 && done.Values[0].Kind == ValueKind.Function)
        {
            candidate = done.Values[0];
        }
        else
        {
            candidate = _engine.State.Globals.Get(Value.FromText("on_eval"));
        }

        if (candidate.Kind == ValueKind.Function)
        {
            _onEvalFn = candidate;
            _hasOnEvalFn = true;
        }
        else
        {
            _onEvalFn = Value.Nil;
            _hasOnEvalFn = false;
        }
    }

    private void ThrowIfRunFailed(RunResult run)
    {
        switch (run.Value)
        {
            case RunCompleted:
                return;
            case RunExited re when re.Code == 0:
                return;
            case CompileFailed cf:
                throw new InvalidOperationException(
                    $"Cameo mock '{InstanceName}' compile error: " +
                    string.Join("; ", cf.Diagnostics.Select(d => d.ToString())));
            case RuntimeFailed rf:
                throw new InvalidOperationException($"Cameo mock '{InstanceName}' runtime error: {rf.Message}");
            case RunAborted ra:
                throw new InvalidOperationException($"Cameo mock '{InstanceName}' aborted: {ra.Reason}");
            case RunExited re:
                throw new InvalidOperationException($"Cameo mock '{InstanceName}' exited with code {re.Code}");
        }
    }

    /// <summary>
    /// Host object exposed as the global <c>mock</c> handle inside a Cameo-scripted behavioral mock.
    /// </summary>
    public sealed class ScriptMockContext
    {
        private readonly CameoScriptMockModel _owner;
        private CosimTime _time;
        private IReadOnlyDictionary<string, CosimVector>? _inputs;
        private IDictionary<string, CosimVector>? _outputs;
        private ICosimEventSink? _events;

        internal ScriptMockContext(CameoScriptMockModel owner) => _owner = owner;

        internal void BeginStep(
            CosimTime time,
            IReadOnlyDictionary<string, CosimVector> inputs,
            IDictionary<string, CosimVector> outputs,
            ICosimEventSink events)
        {
            _time = time;
            _inputs = inputs;
            _outputs = outputs;
            _events = events;
        }

        internal void EndStep()
        {
            _inputs = null;
            _outputs = null;
            _events = null;
        }

        [Expose("time_ns")]
        public double TimeNs() => _time.Nanoseconds;

        [Expose("get_in")]
        public double GetInput(string portName, double defaultValue = 0.0)
        {
            if (_inputs is not null && _inputs.TryGetValue(portName, out var vec) && vec.IsKnown)
            {
                return (double)vec.Value;
            }
            return defaultValue;
        }

        [Expose("set_out")]
        public void SetOutput(string portName, double value, int width = 32)
        {
            if (_outputs is null) return;
            ulong u = value <= 0.0 ? 0UL : (ulong)Math.Round(value);
            _outputs[portName] = CosimVector.FromUInt(u, width);
        }

        [Expose("get_reg")]
        public double GetReg(string name, double defaultValue = 0.0) =>
            _owner._registers.TryGetValue(name, out var v) ? (double)v : defaultValue;

        [Expose("set_reg")]
        public void SetReg(string name, double value) =>
            _owner._registers[name] = (long)Math.Round(value);

        [Expose("get_num")]
        public double GetNum(string name, double defaultValue = 0.0) =>
            _owner._doubleRegisters.TryGetValue(name, out var v) ? v : defaultValue;

        [Expose("set_num")]
        public void SetNum(string name, double value) =>
            _owner._doubleRegisters[name] = value;

        [Expose("set_current_amps")]
        public void SetCurrentAmps(double amps)
        {
            if (double.IsFinite(amps) && amps >= 0.0)
            {
                _owner._currentAmps = amps;
            }
        }

        [Expose("emit")]
        public void Emit(string kind, string message, double address = -1.0, double data = -1.0)
        {
            _events?.Emit(new CosimEvent(
                _time.Picoseconds,
                _owner.InstanceName,
                CosimEventCategory.Custom,
                kind,
                message,
                Address: address >= 0.0 ? (ulong)Math.Round(address) : null,
                Data: data >= 0.0 ? (ulong)Math.Round(data) : null,
                CurrentAmps: _owner._currentAmps));
        }
    }
}
