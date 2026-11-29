using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cameo.Cosim.Models;
using Cameo.Netlist;

namespace Cameo.Cosim;

/// <summary>
/// Monotonic discrete simulation timestamp with picosecond resolution shared across
/// Spice V2 (analog transient), VeloSim (RTL), and SharpTestBench (Verilator/VPI).
/// </summary>
public readonly record struct CosimTime(long Picoseconds) : IComparable<CosimTime>
{
    public static CosimTime Zero => new(0);
    public static CosimTime FromNanoseconds(double ns) => new((long)Math.Round(ns * 1_000.0));
    public static CosimTime FromMicroseconds(double us) => new((long)Math.Round(us * 1_000_000.0));
    public static CosimTime FromSeconds(double s) => new((long)Math.Round(s * 1_000_000_000_000.0));

    public double Nanoseconds => Picoseconds * 1e-3;
    public double Microseconds => Picoseconds * 1e-6;
    public double Seconds => Picoseconds * 1e-12;

    public int CompareTo(CosimTime other) => Picoseconds.CompareTo(other.Picoseconds);
    public static CosimTime operator +(CosimTime a, CosimTime b) => new(a.Picoseconds + b.Picoseconds);
    public static long operator -(CosimTime a, CosimTime b) => a.Picoseconds - b.Picoseconds;
    public override string ToString() => $"{Nanoseconds.ToString("G6", CultureInfo.InvariantCulture)}ns";
}

/// <summary>
/// Zero-allocation 4-state logic vector (up to 64 bits) carrying value bits and an
/// unknown/high-Z mask for consistent cross-target digital signal exchange.
/// </summary>
public readonly record struct CosimVector(ulong Value, int Width = 1, ulong UnknownMask = 0)
{
    public static CosimVector Zero(int width = 1) => new(0UL, Math.Clamp(width, 1, 64), 0UL);
    public static CosimVector One(int width = 1) => new(1UL, Math.Clamp(width, 1, 64), 0UL);
    public static CosimVector FromBool(bool bit) => new(bit ? 1UL : 0UL, 1, 0UL);
    public static CosimVector FromUInt(ulong value, int width)
    {
        int w = Math.Clamp(width, 1, 64);
        ulong mask = w == 64 ? ulong.MaxValue : ((1UL << w) - 1UL);
        return new(value & mask, w, 0UL);
    }
    public static CosimVector Unknown(int width = 1)
    {
        int w = Math.Clamp(width, 1, 64);
        ulong mask = w == 64 ? ulong.MaxValue : ((1UL << w) - 1UL);
        return new(0UL, w, mask);
    }

    public bool IsKnown => UnknownMask == 0UL;
    public bool IsHigh => IsKnown && (Value & 1UL) != 0UL;
    public bool IsLow => IsKnown && (Value & 1UL) == 0UL;
}

/// <summary>
/// Instantaneous analog electrical load presented by a behavioral mock model to an
/// analog/mixed-signal simulator (Spice V2 PDN rail current &amp; pin I/O impedance).
/// Pure digital targets (VeloSim / SharpTestBench) may ignore this or log power events.
/// </summary>
public readonly record struct CosimAnalogLoad(
    double SupplyCurrentAmps,
    double OutputImpedanceOhms = 50.0,
    double PinCapacitanceFarads = 2e-12);

/// <summary>
/// Context passed when resetting a behavioral cosim model.
/// </summary>
public sealed record CosimResetContext(
    CosimTime StartTime,
    ulong DeterministicSeed = 1);

/// <summary>
/// Standardized event categories emitted by behavioral mocks and simulation coordinators
/// to in-process listeners (e.g., SharpTestBench scoreboards) and external out-of-process tools.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CosimEventCategory
{
    BusTransaction,
    MemoryAccess,
    DramBank,
    SignalChange,
    PowerState,
    ProtocolViolation,
    Assertion,
    Custom
}

/// <summary>
/// Immutable, JSON-serializable telemetry/verification event emitted across the cosim listener bus.
/// </summary>
public sealed record CosimEvent(
    long TimestampPs,
    string SourceInstance,
    CosimEventCategory Category,
    string Kind,
    string Message,
    ulong? Address = null,
    ulong? Data = null,
    long? LatencyPs = null,
    double? CurrentAmps = null,
    IReadOnlyDictionary<string, string>? Fields = null);

/// <summary>
/// Optional predicate filter attached to an <see cref="ICosimListener"/> to subscribe
/// only to matching sources, categories, or event kinds.
/// </summary>
public sealed record CosimEventFilter(
    string? SourceInstance = null,
    CosimEventCategory? Category = null,
    string? Kind = null)
{
    public bool Matches(CosimEvent ev) =>
        (string.IsNullOrEmpty(SourceInstance) || string.Equals(ev.SourceInstance, SourceInstance, StringComparison.OrdinalIgnoreCase)) &&
        (!Category.HasValue || ev.Category == Category.Value) &&
        (string.IsNullOrEmpty(Kind) || string.Equals(ev.Kind, Kind, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Sink passed into behavioral models to emit structured cosim events.
/// </summary>
public interface ICosimEventSink
{
    void Emit(CosimEvent ev);
}

/// <summary>
/// Listener/observer interface implemented by scoreboards, coverage monitors,
/// FST/VCD taps, NDJSON loggers, or external socket/IPC bridges.
/// </summary>
public interface ICosimListener
{
    string ListenerId { get; }
    CosimEventFilter? Filter { get; }
    void OnEvent(CosimEvent ev);
}

/// <summary>
/// Target-agnostic behavioral co-simulation model contract (DRAM, SPI Flash, I2C Sensor,
/// AXI4 Memory, Cameo-scripted mock, etc.). Implementations MUST be deterministic and
/// support full binary checkpoint/rollback via <see cref="SnapshotState"/> / <see cref="RestoreState"/>.
/// </summary>
public interface ICosimModel
{
    string InstanceName { get; }
    string KindId { get; }
    string Protocol { get; }
    IReadOnlyList<FlagshipPortDef> Ports { get; }

    void Reset(CosimResetContext context);

    void Evaluate(
        CosimTime time,
        IReadOnlyDictionary<string, CosimVector> inputs,
        IDictionary<string, CosimVector> outputs,
        ICosimEventSink events);

    CosimAnalogLoad GetAnalogLoad();

    byte[] SnapshotState();
    void RestoreState(ReadOnlySpan<byte> state);
}

// ==================== BUILT-IN LISTENERS & EXTERNAL TRANSPORT ====================

public sealed class DelegateCosimListener(
    string listenerId,
    Action<CosimEvent> callback,
    CosimEventFilter? filter = null) : ICosimListener
{
    public string ListenerId { get; } = listenerId;
    public CosimEventFilter? Filter { get; } = filter;
    public void OnEvent(CosimEvent ev) => callback(ev);
}

public sealed class InMemoryCosimEventLog(
    string listenerId = "memory-log",
    CosimEventFilter? filter = null) : ICosimListener
{
    private readonly List<CosimEvent> _events = [];
    public string ListenerId { get; } = listenerId;
    public CosimEventFilter? Filter { get; } = filter;
    public IReadOnlyList<CosimEvent> Events => _events;

    public void OnEvent(CosimEvent ev) => _events.Add(ev);
    public void Clear() => _events.Clear();
}

/// <summary>
/// Writes one deterministic JSON object per line (NDJSON / JSONL) to any TextWriter
/// (file, stdout, named pipe, or network stream) for consumption by external tools.
/// </summary>
public sealed class NdjsonStreamCosimListener : ICosimListener
{
    internal static readonly JsonSerializerOptions NdjsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly TextWriter _writer;
    private readonly bool _autoFlush;

    public NdjsonStreamCosimListener(string listenerId, TextWriter writer, CosimEventFilter? filter = null, bool autoFlush = true)
    {
        ListenerId = listenerId;
        _writer = writer;
        Filter = filter;
        _autoFlush = autoFlush;
    }

    public string ListenerId { get; }
    public CosimEventFilter? Filter { get; }

    public void OnEvent(CosimEvent ev)
    {
        _writer.WriteLine(JsonSerializer.Serialize(ev, NdjsonOpts));
        if (_autoFlush) _writer.Flush();
    }
}

/// <summary>
/// Out-of-process loopback TCP NDJSON event broadcast server implementing <see cref="ICosimListener"/>.
/// External tools (Python, Rust, C#, Go, dashboards, or SharpTestBench companion processes)
/// connect via TCP and receive live newline-delimited JSON <see cref="CosimEvent"/> frames.
/// </summary>
public sealed class TcpCosimEventServer : ICosimListener, IAsyncDisposable, IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, StreamWriter> _clients = new();
    private int _nextClientId;
    private Task? _acceptLoop;

    public TcpCosimEventServer(string listenerId = "tcp-ndjson-server", int port = 0, CosimEventFilter? filter = null)
    {
        ListenerId = listenerId;
        Filter = filter;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public string ListenerId { get; }
    public CosimEventFilter? Filter { get; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int ConnectedClientCount => _clients.Count;

    public void Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public void OnEvent(CosimEvent ev)
    {
        if (_clients.IsEmpty) return;
        var line = JsonSerializer.Serialize(ev, NdjsonStreamCosimListener.NdjsonOpts);
        foreach (var (id, writer) in _clients)
        {
            try
            {
                lock (writer)
                {
                    writer.WriteLine(line);
                    writer.Flush();
                }
            }
            catch
            {
                if (_clients.TryRemove(id, out var dead))
                {
                    try { dead.Dispose(); } catch { }
                }
            }
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                client.NoDelay = true;
                var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: false) { AutoFlush = true };
                int id = Interlocked.Increment(ref _nextClientId);
                _clients[id] = writer;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        foreach (var kv in _clients)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _clients.Clear();
        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
    }
}

// ==================== MOCK FACTORY REGISTRY & COSIM HUB ====================

/// <summary>
/// Extensible factory registry mapping declarative <see cref="FlagshipMockBlock.KindId"/>
/// identifiers (e.g., <c>cameo.dram.sdram</c>, <c>cameo.flash.spi</c>, <c>cameo.i2c.sensor</c>,
/// <c>cameo.axi4.ram</c>) to runnable <see cref="ICosimModel"/> instances.
/// </summary>
public sealed class MockModelRegistry
{
    private readonly Dictionary<string, Func<FlagshipMockBlock, ICosimModel>> _factories = new(StringComparer.OrdinalIgnoreCase);

    public static MockModelRegistry CreateDefault()
    {
        var reg = new MockModelRegistry();
        reg.Register("cameo.dram.sdram", DramMockModel.FromBlock);
        reg.Register("cameo.dram.ddr", DramMockModel.FromBlock);
        reg.Register("cameo.flash.spi", SpiFlashMockModel.FromBlock);
        reg.Register("cameo.i2c.sensor", I2cSensorMockModel.FromBlock);
        reg.Register("cameo.axi4.ram", Axi4MemorySlaveMock.FromBlock);
        return reg;
    }

    public void Register(string kindId, Func<FlagshipMockBlock, ICosimModel> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kindId);
        ArgumentNullException.ThrowIfNull(factory);
        _factories[kindId.Trim()] = factory;
    }

    public bool CanCreate(string kindId) => _factories.ContainsKey(kindId);

    public ICosimModel Create(FlagshipMockBlock block)
    {
        if (!_factories.TryGetValue(block.KindId, out var factory))
        {
            throw new NotSupportedException($"No cosim mock factory registered for kind '{block.KindId}' (instance '{block.Name}').");
        }
        return factory(block);
    }
}

/// <summary>
/// Central target-agnostic co-simulation coordinator managing behavioral mock models,
/// filtered in-process &amp; external listeners, atomic snapshot/rollback, and dynamic
/// analog supply-rail aggregation across Spice V2, VeloSim, and SharpTestBench.
/// </summary>
public sealed class CosimHub : ICosimEventSink
{
    private readonly Dictionary<string, ICosimModel> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ICosimListener> _listeners = [];
    private readonly MockModelRegistry _registry;

    public CosimHub(MockModelRegistry? registry = null)
    {
        _registry = registry ?? MockModelRegistry.CreateDefault();
    }

    public MockModelRegistry Registry => _registry;
    public CosimTime CurrentTime { get; private set; } = CosimTime.Zero;
    public IReadOnlyDictionary<string, ICosimModel> Models => _models;
    public IReadOnlyList<ICosimListener> Listeners => _listeners;

    public void AddModel(ICosimModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        _models[model.InstanceName] = model;
    }

    public T GetModel<T>(string instanceName) where T : class, ICosimModel
    {
        if (!_models.TryGetValue(instanceName, out var model))
            throw new KeyNotFoundException($"Cosim model '{instanceName}' is not registered in CosimHub.");
        if (model is not T typed)
            throw new InvalidCastException($"Cosim model '{instanceName}' is '{model.GetType().Name}', expected '{typeof(T).Name}'.");
        return typed;
    }

    /// <summary>
    /// Instantiates and registers every <see cref="FlagshipMockBlock"/> declared in a
    /// <see cref="FlagshipNetlistDocument"/> using <see cref="Registry"/>.
    /// </summary>
    public IReadOnlyList<ICosimModel> InstantiateFromNetlist(FlagshipNetlistDocument document)
    {
        var created = new List<ICosimModel>();
        if (document.Mocks is null) return created;
        foreach (var block in document.Mocks)
        {
            var model = _registry.Create(block);
            AddModel(model);
            created.Add(model);
        }
        return created;
    }

    public void AddListener(ICosimListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _listeners.Add(listener);
    }

    public bool RemoveListener(string listenerId) =>
        _listeners.RemoveAll(l => string.Equals(l.ListenerId, listenerId, StringComparison.Ordinal)) > 0;

    private sealed record SpeculativeFrame(
        long Token,
        CosimTime SavedTime,
        Dictionary<string, long> DeltaTokens,
        Dictionary<string, byte[]> FullSnapshots,
        int EventWatermark);

    private readonly Stack<SpeculativeFrame> _speculativeFrames = new();
    private readonly List<CosimEvent> _speculativeEvents = [];
    private long _nextSpecToken = 1;

    public bool IsSpeculative => _speculativeFrames.Count > 0;

    public long BeginSpeculativeStep()
    {
        long token = _nextSpecToken++;
        var deltas = new Dictionary<string, long>(StringComparer.Ordinal);
        var fulls = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, model) in _models)
        {
            if (model is IDeltaSnapshotModel dm)
                deltas[name] = dm.CaptureCheckpoint();
            else
                fulls[name] = model.SnapshotState();
        }
        _speculativeFrames.Push(new SpeculativeFrame(token, CurrentTime, deltas, fulls, _speculativeEvents.Count));
        return token;
    }

    public void CommitSpeculativeStep(long token)
    {
        if (_speculativeFrames.Count == 0 || _speculativeFrames.Peek().Token != token)
            throw new InvalidOperationException($"Speculative step token mismatch ({token}).");
        var frame = _speculativeFrames.Pop();
        foreach (var (name, dt) in frame.DeltaTokens)
            if (_models.TryGetValue(name, out var m) && m is IDeltaSnapshotModel dm)
                dm.CommitCheckpoint(dt);

        if (_speculativeFrames.Count == 0 && _speculativeEvents.Count > 0)
        {
            var toFlush = _speculativeEvents.ToList();
            _speculativeEvents.Clear();
            foreach (var ev in toFlush)
                DispatchEvent(ev);
        }
    }

    public void RollbackSpeculativeStep(long token)
    {
        if (_speculativeFrames.Count == 0 || _speculativeFrames.Peek().Token != token)
            throw new InvalidOperationException($"Speculative step token mismatch ({token}).");
        var frame = _speculativeFrames.Pop();
        CurrentTime = frame.SavedTime;
        foreach (var (name, dt) in frame.DeltaTokens)
            if (_models.TryGetValue(name, out var m) && m is IDeltaSnapshotModel dm)
                dm.RollbackToCheckpoint(dt);
        foreach (var (name, snap) in frame.FullSnapshots)
            if (_models.TryGetValue(name, out var m))
                m.RestoreState(snap);
        if (_speculativeEvents.Count > frame.EventWatermark)
            _speculativeEvents.RemoveRange(frame.EventWatermark, _speculativeEvents.Count - frame.EventWatermark);
    }

    public void Emit(CosimEvent ev)
    {
        if (_speculativeFrames.Count > 0)
        {
            _speculativeEvents.Add(ev);
            return;
        }
        DispatchEvent(ev);
    }

    private void DispatchEvent(CosimEvent ev)
    {
        foreach (var listener in _listeners)
        {
            if (listener.Filter is null || listener.Filter.Matches(ev))
            {
                listener.OnEvent(ev);
            }
        }
    }

    public void ResetAll(CosimResetContext? context = null)
    {
        var ctx = context ?? new CosimResetContext(CosimTime.Zero);
        CurrentTime = ctx.StartTime;
        foreach (var model in _models.Values)
        {
            model.Reset(ctx);
        }
    }

    public IReadOnlyDictionary<string, CosimVector> StepModel(
        string instanceName,
        CosimTime time,
        IReadOnlyDictionary<string, CosimVector> inputs)
    {
        if (time.Picoseconds < CurrentTime.Picoseconds)
            throw new ArgumentOutOfRangeException(nameof(time), $"Cosim time cannot move backwards without RestoreAll ({time} < {CurrentTime}).");
        CurrentTime = time;
        var model = _models[instanceName];
        var outputs = new Dictionary<string, CosimVector>(StringComparer.Ordinal);
        model.Evaluate(time, inputs, outputs, this);
        return outputs;
    }

    /// <summary>
    /// Aggregates instantaneous supply current draw across all registered behavioral mocks
    /// for analog PDN transient co-simulation (e.g., Spice V2 decoupling-cap rail droop).
    /// </summary>
    public double GetTotalSupplyCurrentAmps() =>
        _models.Values.Sum(m => m.GetAnalogLoad().SupplyCurrentAmps);

    /// <summary>
    /// Captures an atomic deterministic checkpoint of simulation time and every registered
    /// model's internal state for Spice transient step rollback or VeloSim replay.
    /// </summary>
    public Dictionary<string, byte[]> SnapshotAll()
    {
        var snap = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["__time__"] = BitConverter.GetBytes(CurrentTime.Picoseconds)
        };
        foreach (var (name, model) in _models)
        {
            snap[name] = model.SnapshotState();
        }
        return snap;
    }

    /// <summary>
    /// Restores simulation time and every registered model's internal state from a prior checkpoint.
    /// </summary>
    public void RestoreAll(IReadOnlyDictionary<string, byte[]> snapshot)
    {
        if (snapshot.TryGetValue("__time__", out var tb) && tb.Length == 8)
        {
            CurrentTime = new CosimTime(BitConverter.ToInt64(tb, 0));
        }
        foreach (var (name, model) in _models)
        {
            if (snapshot.TryGetValue(name, out var data))
            {
                model.RestoreState(data);
            }
        }
    }
}
