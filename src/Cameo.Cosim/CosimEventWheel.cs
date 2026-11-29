namespace Cameo.Cosim;

/// <summary>
/// Deterministic picosecond discrete-event wheel supporting scheduled delayed events,
/// QSPICE-style <see cref="PeekNextEventPs"/> lookahead, and bounded zero-time delta cycles.
/// </summary>
public sealed class CosimEventWheel
{
    private readonly PriorityQueue<Action, (long TimePs, long Seq)> _queue = new();
    private long _nextSeq;
    public long CurrentTimePs { get; private set; }
    public const int MaxDeltaCycles = 64;

    public void Reset(long startTimePs = 0)
    {
        _queue.Clear();
        _nextSeq = 0;
        CurrentTimePs = startTimePs;
    }

    public void Schedule(long timePs, Action action)
    {
        if (timePs < CurrentTimePs)
            throw new ArgumentOutOfRangeException(nameof(timePs), $"Cannot schedule event in the past ({timePs}ps < {CurrentTimePs}ps).");
        _queue.Enqueue(action, (timePs, _nextSeq++));
    }

    public void ScheduleAfter(long delayPs, Action action) => Schedule(CurrentTimePs + Math.Max(0, delayPs), action);

    public long PeekNextEventPs() =>
        _queue.TryPeek(out _, out var key) ? key.TimePs : long.MaxValue;

    public int ExecuteAtCurrentTime()
    {
        int executed = 0;
        while (_queue.TryPeek(out _, out var key) && key.TimePs <= CurrentTimePs)
        {
            var act = _queue.Dequeue();
            act();
            executed++;
            if (executed > MaxDeltaCycles * 64)
                throw new InvalidOperationException($"Delta-cycle limit exceeded at {CurrentTimePs}ps (possible zero-delay combinational loop).");
        }
        return executed;
    }

    public void AdvanceTo(long targetTimePs, Action<long>? onStepSettled = null)
    {
        while (_queue.TryPeek(out _, out var key) && key.TimePs <= targetTimePs)
        {
            CurrentTimePs = key.TimePs;
            ExecuteAtCurrentTime();
            onStepSettled?.Invoke(CurrentTimePs);
        }
        if (targetTimePs > CurrentTimePs)
            CurrentTimePs = targetTimePs;
    }
}

/// <summary>
/// Hybrid Master-Analog / Lookahead-Digital Mixed-Signal Coordinator:
/// <list type="bullet">
/// <item><description><b>QSPICE-style Lookahead (<c>Trunc</c>):</b> Clamps every analog SPICE timestep onto exact scheduled digital edges via <see cref="PeekNextDigitalEventPs"/>.</description></item>
/// <item><description><b>PrimeSim-style Crossing Rollback:</b> On mid-step analog threshold crossing, rolls back speculative state via <see cref="IDeltaSnapshotModel"/> / <see cref="CosimHub.RollbackSpeculativeStep"/>, shrinks to exact crossing time, and retries cleanly.</description></item>
/// <item><description><b>Closed-Loop PDN &amp; ESD Clamp Monitoring:</b> Feeds per-rail <see cref="ICosimPowerDomainModel"/> currents into analog solver and feeds live rail voltages + ESD clamp overcurrent alerts back into digital models.</description></item>
/// </list>
/// </summary>
public sealed class MixedSignalCoordinator : IMixedSignalCoordinator
{
    private readonly CosimHub _hub;
    private readonly IAnalogSolverBackend? _analog;
    private readonly CosimEventWheel _wheel = new();
    private readonly List<SupplySensitiveBridgeSpec> _bridges = [];
    private readonly List<(string RailNet, string GroundNet, double OpMinV, double OpMaxV)> _monitoredRails = [];
    private readonly Dictionary<string, CosimStrengthVector> _digitalNets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RailHealth> _lastRailHealth = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ICosimProtocolMonitor> _monitors = [];
    private readonly List<IUnifiedWaveformSink> _waveSinks = [];
    private readonly Dictionary<string, string> _protocolTracks = new(StringComparer.OrdinalIgnoreCase);

    public CosimTime CurrentTime => new(_wheel.CurrentTimePs);
    public CosimHub Hub => _hub;
    public CosimEventWheel Wheel => _wheel;
    public IReadOnlyDictionary<string, CosimStrengthVector> DigitalNets => _digitalNets;
    public int RollbackCount { get; private set; }
    public int CommittedSteps { get; private set; }

    public MixedSignalCoordinator(CosimHub hub, IAnalogSolverBackend? analogBackend = null)
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _analog = analogBackend;
    }

    public void RegisterBridge(SupplySensitiveBridgeSpec spec) => _bridges.Add(spec);

    public void RegisterPowerRail(string railNet, string groundNet, double opMinV, double opMaxV) =>
        _monitoredRails.Add((railNet, groundNet, opMinV, opMaxV));

    public void RegisterMonitor(ICosimProtocolMonitor monitor) => _monitors.Add(monitor);

    public void AttachWaveformSink(IUnifiedWaveformSink sink) => _waveSinks.Add(sink);

    public void SetDigitalNet(string netName, CosimStrengthVector value)
    {
        _digitalNets[netName] = value;
        PushBridgesToAnalog();
    }

    public long PeekNextDigitalEventPs() => _wheel.PeekNextEventPs();

    public void ScheduleDigitalEvent(long timePs, Action action)
    {
        _wheel.Schedule(timePs, action);
        _analog?.AddBreakpoint(timePs * 1e-12);
    }

    public void StepTo(CosimTime targetTime)
    {
        if (_analog is null)
        {
            _wheel.AdvanceTo(targetTime.Picoseconds, tPs => CommitDigitalSnapshot(new CosimTime(tPs)));
            CommitDigitalSnapshot(targetTime);
            return;
        }

        const int maxRetriesPerTarget = 512;
        int iter = 0;
        var crossings = new List<AnalogCrossingEvent>();

        while (_wheel.CurrentTimePs < targetTime.Picoseconds && iter++ < maxRetriesPerTarget)
        {
            long nextDigital = _wheel.PeekNextEventPs();
            long stepLimitPs = Math.Min(targetTime.Picoseconds, nextDigital);

            // Execute any scheduled digital events sitting right at CurrentTimePs before advancing analog
            if (_wheel.PeekNextEventPs() <= _wheel.CurrentTimePs)
            {
                _wheel.ExecuteAtCurrentTime();
                PushBridgesToAnalog();
                PushRailLoadsToAnalog();
            }

            if (stepLimitPs <= _wheel.CurrentTimePs)
                stepLimitPs = Math.Min(targetTime.Picoseconds, _wheel.CurrentTimePs + 1000L); // min 1ns progress

            // Begin transactional speculative step (buffers events & captures fast delta checkpoints!)
            long cpToken = _hub.BeginSpeculativeStep();
            crossings.Clear();
            var outcome = _analog.ProposeStep(stepLimitPs * 1e-12, out double reachedSec, crossings);

            if (outcome == AnalogStepOutcome.RejectedConvergence)
            {
                _analog.RejectStep();
                _hub.RollbackSpeculativeStep(cpToken);
                RollbackCount++;
                continue;
            }

            if (outcome == AnalogStepOutcome.ThresholdCrossed && crossings.Count > 0)
            {
                long earliestCrossPs = crossings.Min(c => c.CrossingTimePs);
                if (earliestCrossPs < (long)Math.Round(reachedSec * 1e12) - 1 && earliestCrossPs > _wheel.CurrentTimePs)
                {
                    // Shrink SPICE step cleanly to exact interpolated crossing time and retry!
                    _analog.RejectStep();
                    _hub.RollbackSpeculativeStep(cpToken);
                    RollbackCount++;
                    _analog.AddBreakpoint(earliestCrossPs * 1e-12);
                    continue;
                }
            }

            // Step accepted! Commit analog & advance event wheel cleanly
            _analog.AcceptStep();
            long reachedPs = Math.Max(_wheel.CurrentTimePs, (long)Math.Round(reachedSec * 1e12));
            _wheel.AdvanceTo(reachedPs);

            // Propagate E2L crossings into digital nets
            foreach (var cr in crossings)
            {
                var bridge = _bridges.FirstOrDefault(b => string.Equals(b.Name, cr.BridgeName, StringComparison.OrdinalIgnoreCase));
                if (bridge is not null)
                    _digitalNets[bridge.DigitalNet] = CosimStrengthVector.FromDrivenBit(new DrivenBit(cr.NewLogicState, DriveStrength.Strong));
            }

            var now = new CosimTime(reachedPs);
            NotifyPowerDomainsAndClampAlerts(now);
            ObserveMonitors(now);
            _hub.CommitSpeculativeStep(cpToken);
            RecordWaveforms(now);
            CommittedSteps++;
        }
    }

    private void PushBridgesToAnalog()
    {
        if (_analog is null) return;
        foreach (var b in _bridges)
        {
            if (b.Mode is not (MixedBridgeMode.L2E or MixedBridgeMode.Bidir or MixedBridgeMode.OpenDrain)) continue;
            if (!_digitalNets.TryGetValue(b.DigitalNet, out var vec)) continue;
            var bit = vec.GetBit(0);
            double vRail = _analog.GetNodeVoltage(b.PowerRailNet);
            double vGnd = _analog.GetNodeVoltage(b.GroundRailNet);

            if (b.Mode == MixedBridgeMode.OpenDrain)
            {
                bool pullLow = bit.State == LogicBit.Zero && bit.Strength >= DriveStrength.Strong;
                double g = pullLow ? 1.0 / Math.Max(1.0, b.ROutLowOhms) : 1e-9;
                _analog.SetBridgeTarget(b.Name, vGnd, g, b.TFallSeconds);
            }
            else if (bit.State == LogicBit.HighZ || bit.Strength == DriveStrength.HighZ)
            {
                _analog.SetBridgeTarget(b.Name, vGnd, 1e-9, b.TRiseSeconds);
            }
            else
            {
                bool high = bit.State == LogicBit.One;
                double vTarget = high ? vRail : vGnd;
                double g = 1.0 / Math.Max(1.0, high ? b.ROutHighOhms : b.ROutLowOhms);
                _analog.SetBridgeTarget(b.Name, vTarget, g, high ? b.TRiseSeconds : b.TFallSeconds);
            }
        }
    }

    private void PushRailLoadsToAnalog()
    {
        if (_analog is null) return;
        var loads = new List<RailCurrentLoad>();
        var totals = new Dictionary<(string Rail, string Gnd), (double Current, double Slew)>();
        foreach (var model in _hub.Models.Values)
        {
            if (model is ICosimPowerDomainModel pdm)
            {
                loads.Clear();
                pdm.GetRailLoads(CurrentTime, loads);
                foreach (var l in loads)
                {
                    var key = (l.PowerRailNet, l.GroundRailNet);
                    double iDyn = l.SlewTimeSeconds > 0 ? l.DynamicChargeCoulombs / l.SlewTimeSeconds : 0.0;
                    double iTot = l.StaticCurrentAmps + iDyn;
                    totals[key] = totals.TryGetValue(key, out var prev)
                        ? (prev.Current + iTot, Math.Min(prev.Slew, l.SlewTimeSeconds))
                        : (iTot, l.SlewTimeSeconds);
                }
            }
        }
        foreach (var ((rail, gnd), (cur, slew)) in totals)
            _analog.SetRailCurrentLoad(rail, gnd, cur, slew);
    }

    private void NotifyPowerDomainsAndClampAlerts(CosimTime now)
    {
        if (_analog is null) return;
        foreach (var (railNet, gndNet, opMin, opMax) in _monitoredRails)
        {
            double v = _analog.GetNodeVoltage(railNet) - _analog.GetNodeVoltage(gndNet);
            var health = v < 0.25 ? RailHealth.Unpowered
                : v < opMin ? RailHealth.Undervoltage
                : v > opMax ? RailHealth.Overvoltage
                : RailHealth.Valid;
            var state = new CosimRailState(railNet, gndNet, v, opMin, opMax, health);

            if (!_lastRailHealth.TryGetValue(railNet, out var prev) || prev != health)
            {
                _lastRailHealth[railNet] = health;
                _hub.Emit(new CosimEvent(now.Picoseconds, railNet, CosimEventCategory.PowerState, "rail_health_changed",
                    $"Rail '{railNet}' transitioned to {health} ({v:F3}V, valid {opMin:F2}..{opMax:F2}V)."));
            }

            foreach (var model in _hub.Models.Values)
                if (model is ICosimPowerDomainModel pdm)
                    pdm.OnRailStateChanged(now, in state, _hub);
        }

        // Check ESD clamp-diode current injection on every bridge!
        foreach (var b in _bridges.Where(x => x.EnableEsdClamps))
        {
            double iClamp = Math.Abs(_analog.GetClampCurrent(b.Name));
            if (iClamp > b.ClampMaxCurrentA)
            {
                _hub.Emit(new CosimEvent(now.Picoseconds, b.Name, CosimEventCategory.ProtocolViolation, "esd_clamp_overcurrent",
                    $"ESD clamp diode on '{b.Name}' conducting {iClamp * 1000.0:F2}mA > {b.ClampMaxCurrentA * 1000.0:F2}mA (back-powering '{b.PowerRailNet}')!"));
            }
        }
    }

    private void ObserveMonitors(CosimTime now)
    {
        foreach (var m in _monitors)
        {
            m.Observe(now, _digitalNets, _hub);
            if (!string.IsNullOrEmpty(m.LastDecodedSummary))
                _protocolTracks[m.MonitorId] = m.LastDecodedSummary!;
        }
    }

    private void CommitDigitalSnapshot(CosimTime now)
    {
        ObserveMonitors(now);
        RecordWaveforms(now);
        CommittedSteps++;
    }

    private void RecordWaveforms(CosimTime now)
    {
        if (_waveSinks.Count == 0) return;
        var analogMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_analog is not null)
        {
            foreach (var node in _analog.NodeNames)
                analogMap[node] = _analog.GetNodeVoltage(node);
        }
        foreach (var sink in _waveSinks)
            sink.RecordCommittedStep(now, analogMap, _digitalNets, _protocolTracks);
    }
}
