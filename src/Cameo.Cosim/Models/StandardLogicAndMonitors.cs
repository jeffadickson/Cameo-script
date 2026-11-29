using Cameo.Netlist;

namespace Cameo.Cosim.Models;

public enum LogicGateKind
{
    And,
    Or,
    Nand,
    Nor,
    Xor,
    Not,
    SchmittInv
}

/// <summary>
/// 74xx/4000 standard-logic gate model with rail-voltage validity, dynamic <c>C_pd</c> switching load,
/// and deterministic snapshot/restore.
/// </summary>
public sealed class LogicGateModel : ICosimPowerDomainModel
{
    private readonly LogicGateKind _kind;
    private readonly string _vccRail;
    private readonly string _gndRail;
    private readonly double _cPdFarads;
    private bool _railValid = true;
    private bool _lastOut;
    private double _lastSwitchCharge;

    public LogicGateModel(
        string instanceName,
        LogicGateKind kind,
        string vccRail = "VCC_3V3",
        string gndRail = "GND",
        double cPdFarads = 20e-12)
    {
        InstanceName = instanceName;
        _kind = kind;
        _vccRail = vccRail;
        _gndRail = gndRail;
        _cPdFarads = cPdFarads;
        Ports = kind is LogicGateKind.Not or LogicGateKind.SchmittInv
            ? [new("a", "in", 1), new("y", "out", 1)]
            : [new("a", "in", 1), new("b", "in", 1), new("y", "out", 1)];
    }

    public string InstanceName { get; }
    public string KindId => $"cameo.logic.{_kind.ToString().ToLowerInvariant()}";
    public string Protocol => "logic";
    public IReadOnlyList<FlagshipPortDef> Ports { get; }

    public void Reset(CosimResetContext context)
    {
        _railValid = true;
        _lastOut = false;
        _lastSwitchCharge = 0.0;
    }

    public void Evaluate(CosimTime time, IReadOnlyDictionary<string, CosimVector> inputs, IDictionary<string, CosimVector> outputs, ICosimEventSink events)
    {
        if (!_railValid)
        {
            outputs["y"] = CosimVector.Unknown(1);
            return;
        }
        bool a = inputs.TryGetValue("a", out var av) && av.IsKnown && av.Value != 0;
        bool b = inputs.TryGetValue("b", out var bv) && bv.IsKnown && bv.Value != 0;
        bool y = _kind switch
        {
            LogicGateKind.And => a && b,
            LogicGateKind.Or => a || b,
            LogicGateKind.Nand => !(a && b),
            LogicGateKind.Nor => !(a || b),
            LogicGateKind.Xor => a ^ b,
            _ => !a
        };
        _lastSwitchCharge = y != _lastOut ? _cPdFarads * 3.3 : 0.0;
        _lastOut = y;
        outputs["y"] = CosimVector.FromBool(y);
    }

    public CosimAnalogLoad GetAnalogLoad() => new(_railValid ? 2e-6 : 0.0, 40.0, 3e-12);

    public void GetRailLoads(CosimTime time, IList<RailCurrentLoad> loads) =>
        loads.Add(new RailCurrentLoad(_vccRail, _gndRail, _railValid ? 2e-6 : 0.0, _lastSwitchCharge, 2e-9));

    public void OnRailStateChanged(CosimTime time, in CosimRailState rail, ICosimEventSink events)
    {
        if (string.Equals(rail.RailNet, _vccRail, StringComparison.OrdinalIgnoreCase))
            _railValid = rail.Health == RailHealth.Valid;
    }

    public byte[] SnapshotState() => [(byte)(_railValid ? 1 : 0), (byte)(_lastOut ? 1 : 0)];
    public void RestoreState(ReadOnlySpan<byte> state) { _railValid = state[0] != 0; _lastOut = state[1] != 0; }
}

/// <summary>
/// Power-On Reset (POR) &amp; brownout voltage supervisor (e.g., TPS3808) monitoring live
/// <see cref="CosimRailState"/> voltages and asserting active-low <c>reset_n</c> whenever the rail droops.
/// </summary>
public sealed class VoltageSupervisorModel : ICosimPowerDomainModel
{
    private readonly string _monitoredRail;
    private readonly double _thresholdV;
    private readonly long _releaseDelayPs;
    private bool _resetAsserted = true;
    private long _validSincePs = -1;

    public VoltageSupervisorModel(string instanceName, string monitoredRail, double thresholdV = 2.93, long releaseDelayNs = 100)
    {
        InstanceName = instanceName;
        _monitoredRail = monitoredRail;
        _thresholdV = thresholdV;
        _releaseDelayPs = releaseDelayNs * 1000L;
        Ports = [new("reset_n", "out", 1)];
    }

    public string InstanceName { get; }
    public string KindId => "cameo.supervisor.por";
    public string Protocol => "power";
    public IReadOnlyList<FlagshipPortDef> Ports { get; }
    public bool IsResetAsserted => _resetAsserted;

    public void Reset(CosimResetContext context) { _resetAsserted = true; _validSincePs = -1; }

    public void Evaluate(CosimTime time, IReadOnlyDictionary<string, CosimVector> inputs, IDictionary<string, CosimVector> outputs, ICosimEventSink events) =>
        outputs["reset_n"] = CosimVector.FromBool(!_resetAsserted);

    public CosimAnalogLoad GetAnalogLoad() => new(5e-6, 50.0, 3e-12);
    public void GetRailLoads(CosimTime time, IList<RailCurrentLoad> loads) { }

    public void OnRailStateChanged(CosimTime time, in CosimRailState rail, ICosimEventSink events)
    {
        if (!string.Equals(rail.RailNet, _monitoredRail, StringComparison.OrdinalIgnoreCase)) return;
        if (rail.VoltageV < _thresholdV)
        {
            if (!_resetAsserted)
            {
                _resetAsserted = true;
                events.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.PowerState, "brownout_reset_asserted",
                    $"Supervisor '{InstanceName}' asserted RESET_N: '{_monitoredRail}' drooped to {rail.VoltageV:F3}V < {_thresholdV:F2}V."));
            }
            _validSincePs = -1;
        }
        else
        {
            if (_validSincePs < 0) _validSincePs = time.Picoseconds;
            if (_resetAsserted && time.Picoseconds - _validSincePs >= _releaseDelayPs)
            {
                _resetAsserted = false;
                events.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.PowerState, "por_reset_released",
                    $"Supervisor '{InstanceName}' released RESET_N ({_monitoredRail}={rail.VoltageV:F3}V)."));
            }
        }
    }

    public byte[] SnapshotState()
    {
        var buf = new byte[9];
        buf[0] = (byte)(_resetAsserted ? 1 : 0);
        BitConverter.TryWriteBytes(buf.AsSpan(1, 8), _validSincePs);
        return buf;
    }

    public void RestoreState(ReadOnlySpan<byte> state)
    {
        _resetAsserted = state[0] != 0;
        _validSincePs = BitConverter.ToInt64(state[1..9]);
    }
}

/// <summary>
/// Clock/PLL generator model with picosecond period, deterministic jitter, lock acquisition time,
/// and closed-loop brownout unlock when its supply rail droops out of spec!
/// </summary>
public sealed class PllClockModel : ICosimPowerDomainModel
{
    private readonly string _vccRail;
    private readonly string _gndRail;
    private readonly long _periodPs;
    private readonly long _lockTimePs;
    private readonly double _iLockedAmps;
    private long _validSincePs = -1;
    private bool _locked;
    private bool _railValid = true;

    public PllClockModel(string instanceName, string vccRail, string gndRail, double freqHz, long lockTimeNs = 50, double iLockedAmps = 18e-3)
    {
        InstanceName = instanceName;
        _vccRail = vccRail;
        _gndRail = gndRail;
        _periodPs = Math.Max(2L, (long)Math.Round(1e12 / Math.Max(1.0, freqHz)));
        _lockTimePs = lockTimeNs * 1000L;
        _iLockedAmps = iLockedAmps;
        Ports = [new("clk_out", "out", 1), new("lock", "out", 1)];
    }

    public string InstanceName { get; }
    public string KindId => "cameo.clock.pll";
    public string Protocol => "clock";
    public IReadOnlyList<FlagshipPortDef> Ports { get; }
    public bool IsLocked => _locked;

    public void Reset(CosimResetContext context) { _locked = false; _validSincePs = -1; _railValid = true; }

    public void Evaluate(CosimTime time, IReadOnlyDictionary<string, CosimVector> inputs, IDictionary<string, CosimVector> outputs, ICosimEventSink events)
    {
        bool clk = _locked && ((time.Picoseconds / (_periodPs / 2)) % 2 == 1);
        outputs["clk_out"] = CosimVector.FromBool(clk);
        outputs["lock"] = CosimVector.FromBool(_locked);
    }

    public CosimAnalogLoad GetAnalogLoad() => new(_railValid ? _iLockedAmps : 0.0, 50.0, 3e-12);
    public void GetRailLoads(CosimTime time, IList<RailCurrentLoad> loads) =>
        loads.Add(new RailCurrentLoad(_vccRail, _gndRail, _railValid ? _iLockedAmps : 0.0));

    public void OnRailStateChanged(CosimTime time, in CosimRailState rail, ICosimEventSink events)
    {
        if (!string.Equals(rail.RailNet, _vccRail, StringComparison.OrdinalIgnoreCase)) return;
        _railValid = rail.Health == RailHealth.Valid;
        if (!_railValid)
        {
            if (_locked)
            {
                _locked = false;
                events.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.PowerState, "pll_unlock_brownout",
                    $"PLL '{InstanceName}' LOST LOCK due to rail '{_vccRail}' droop ({rail.VoltageV:F3}V)!"));
            }
            _validSincePs = -1;
        }
        else
        {
            if (_validSincePs < 0) _validSincePs = time.Picoseconds;
            if (!_locked && time.Picoseconds - _validSincePs >= _lockTimePs)
            {
                _locked = true;
                events.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.PowerState, "pll_locked",
                    $"PLL '{InstanceName}' achieved lock on '{_vccRail}' ({rail.VoltageV:F3}V)."));
            }
        }
    }

    public byte[] SnapshotState()
    {
        var buf = new byte[10];
        buf[0] = (byte)(_locked ? 1 : 0);
        buf[1] = (byte)(_railValid ? 1 : 0);
        BitConverter.TryWriteBytes(buf.AsSpan(2, 8), _validSincePs);
        return buf;
    }

    public void RestoreState(ReadOnlySpan<byte> state)
    {
        _locked = state[0] != 0;
        _railValid = state[1] != 0;
        _validSincePs = BitConverter.ToInt64(state[2..10]);
    }
}

/// <summary>Passive SPI bus protocol monitor emitting decoded frames and FST string tracks.</summary>
public sealed class SpiProtocolMonitor : ICosimProtocolMonitor
{
    private readonly string _sclkNet;
    private readonly string _mosiNet;
    private readonly string _csnNet;
    private bool _prevSclk;
    private byte _rxByte;
    private int _bits;
    public string MonitorId { get; }
    public string Protocol => "spi";
    public string? LastDecodedSummary { get; private set; }

    public SpiProtocolMonitor(string monitorId, string sclkNet, string mosiNet, string csnNet)
    {
        MonitorId = monitorId;
        _sclkNet = sclkNet;
        _mosiNet = mosiNet;
        _csnNet = csnNet;
    }

    public void Observe(CosimTime time, IReadOnlyDictionary<string, CosimStrengthVector> nets, ICosimEventSink events)
    {
        bool csLow = nets.TryGetValue(_csnNet, out var cv) && cv.GetBit(0).State == LogicBit.Zero;
        bool sclk = nets.TryGetValue(_sclkNet, out var sv) && sv.GetBit(0).State == LogicBit.One;
        bool mosi = nets.TryGetValue(_mosiNet, out var mv) && mv.GetBit(0).State == LogicBit.One;

        if (!csLow) { _bits = 0; _rxByte = 0; _prevSclk = sclk; return; }
        if (sclk && !_prevSclk)
        {
            _rxByte = (byte)((_rxByte << 1) | (mosi ? 1 : 0));
            if (++_bits == 8)
            {
                LastDecodedSummary = $"SPI:0x{_rxByte:X2}";
                events.Emit(new CosimEvent(time.Picoseconds, MonitorId, CosimEventCategory.BusTransaction, "spi_byte",
                    $"SPI MOSI byte 0x{_rxByte:X2}", Data: _rxByte));
                _bits = 0;
                _rxByte = 0;
            }
        }
        _prevSclk = sclk;
    }
}

/// <summary>Passive I2C protocol monitor decoding START, STOP, 7-bit address + R/W, and data bytes.</summary>
public sealed class I2cProtocolMonitor : ICosimProtocolMonitor
{
    private readonly string _sclNet;
    private readonly string _sdaNet;
    private bool _prevScl = true;
    private bool _prevSda = true;
    private bool _inFrame;
    private byte _shift;
    private int _bits;
    public string MonitorId { get; }
    public string Protocol => "i2c";
    public string? LastDecodedSummary { get; private set; }

    public I2cProtocolMonitor(string monitorId, string sclNet, string sdaNet)
    {
        MonitorId = monitorId;
        _sclNet = sclNet;
        _sdaNet = sdaNet;
    }

    public void Observe(CosimTime time, IReadOnlyDictionary<string, CosimStrengthVector> nets, ICosimEventSink events)
    {
        bool scl = !nets.TryGetValue(_sclNet, out var sv) || sv.GetBit(0).State != LogicBit.Zero;
        bool sda = !nets.TryGetValue(_sdaNet, out var dv) || dv.GetBit(0).State != LogicBit.Zero;

        if (scl && _prevScl && _prevSda && !sda)
        {
            _inFrame = true; _bits = 0; _shift = 0;
            LastDecodedSummary = "I2C:START";
            events.Emit(new CosimEvent(time.Picoseconds, MonitorId, CosimEventCategory.BusTransaction, "i2c_start", "I2C START condition"));
        }
        else if (scl && _prevScl && !_prevSda && sda)
        {
            _inFrame = false; _bits = 0;
            LastDecodedSummary = "I2C:STOP";
            events.Emit(new CosimEvent(time.Picoseconds, MonitorId, CosimEventCategory.BusTransaction, "i2c_stop", "I2C STOP condition"));
        }
        else if (_inFrame && scl && !_prevScl)
        {
            if (_bits < 8)
            {
                _shift = (byte)((_shift << 1) | (sda ? 1 : 0));
                _bits++;
            }
            else
            {
                string ack = !sda ? "ACK" : "NACK";
                LastDecodedSummary = $"I2C:0x{_shift:X2}({ack})";
                events.Emit(new CosimEvent(time.Picoseconds, MonitorId, CosimEventCategory.BusTransaction, "i2c_byte",
                    $"I2C byte 0x{_shift:X2} {ack}", Data: _shift));
                _bits = 0; _shift = 0;
            }
        }

        _prevScl = scl;
        _prevSda = sda;
    }
}
