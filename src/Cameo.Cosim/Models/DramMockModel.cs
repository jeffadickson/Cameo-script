using System.Buffers.Binary;
using Cameo.Netlist;

namespace Cameo.Cosim.Models;

/// <summary>
/// Configuration parameters for <see cref="DramMockModel"/> (SDRAM / DDR-lite behavioral mock).
/// </summary>
public sealed record DramMockConfig(
    int SizeBytes = 1024 * 1024,
    int BankCount = 4,
    int RowBytes = 1024,
    int BusWidthBits = 64,
    double TRcdNs = 15.0,
    double TCasNs = 15.0,
    double TRpNs = 15.0,
    double RefreshIntervalUs = 64.0,
    double IStandbyAmps = 0.008,
    double IActiveAmps = 0.120,
    double IRefreshAmps = 0.220,
    double ROutOhms = 40.0,
    double CPinFarads = 1.5e-12);

/// <summary>
/// Result of a behavioral DRAM transaction including exact bank/row-buffer hit/miss
/// classification and timing latency in picoseconds.
/// </summary>
public sealed record DramTransactionResult(
    bool Succeeded,
    ulong Data,
    int Bank,
    int Row,
    string RowStatus,
    long LatencyPs,
    string? Error = null);

/// <summary>
/// Multi-bank behavioral SDRAM/DDR-lite mock model usable identically across Spice V2
/// (with dynamic PDN current draw &amp; I/O impedance), VeloSim, and SharpTestBench
/// (Verilator/Icarus/GHDL/NVC).
///
/// Models per-bank open/precharged row buffers (<c>tRCD</c>, <c>tCAS</c>, <c>tRP</c>),
/// periodic refresh window tracking with <see cref="CosimEventCategory.ProtocolViolation"/>
/// alerts, bit-flip fault injection, both direct bus transactions and rising-edge pin-level
/// <see cref="Evaluate"/>, and full binary <see cref="SnapshotState"/>/<see cref="RestoreState"/>.
/// </summary>
public sealed class DramMockModel : IDeltaSnapshotModel, ICosimPowerDomainModel
{
    private const int DirtyPageBytes = 4096;

    private sealed record DramCheckpoint(
        long Token,
        long LastRefreshPs,
        long RefreshingUntilPs,
        bool PrevClkHigh,
        ulong LastRData,
        bool LastValid,
        int[] OpenRow,
        long[] BankBusyUntilPs,
        Dictionary<int, byte[]> OriginalDirtyPages);

    private readonly DramMockConfig _cfg;
    private readonly byte[] _mem;
    private readonly int[] _openRow;
    private readonly long[] _bankBusyUntilPs;
    private readonly Stack<DramCheckpoint> _checkpoints = new();
    private long _nextCpToken = 1;
    private long _lastRefreshPs;
    private long _refreshingUntilPs;
    private bool _prevClkHigh;
    private ulong _lastRData;
    private bool _lastValid;
    public string PowerRailNet { get; set; } = "VCC_DRAM";
    public string GroundRailNet { get; set; } = "GND";

    public DramMockModel(string instanceName, DramMockConfig? config = null, string protocol = "axi4")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        _cfg = config ?? new DramMockConfig();
        if (_cfg.SizeBytes <= 0 || _cfg.BankCount <= 0 || _cfg.RowBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(config), "DRAM size, banks, and row size must be strictly positive.");

        InstanceName = instanceName;
        Protocol = protocol;
        _mem = new byte[_cfg.SizeBytes];
        _openRow = new int[_cfg.BankCount];
        _bankBusyUntilPs = new long[_cfg.BankCount];
        Array.Fill(_openRow, -1);

        Ports =
        [
            new FlagshipPortDef("clk", "in", 1),
            new FlagshipPortDef("rst_n", "in", 1),
            new FlagshipPortDef("cmd", "in", 3), // 0=NOP, 1=ACT, 2=READ, 3=WRITE, 4=PRE, 5=REF
            new FlagshipPortDef("addr", "in", 32),
            new FlagshipPortDef("wdata", "in", Math.Clamp(_cfg.BusWidthBits, 8, 64)),
            new FlagshipPortDef("rdata", "out", Math.Clamp(_cfg.BusWidthBits, 8, 64)),
            new FlagshipPortDef("ready", "out", 1),
            new FlagshipPortDef("valid", "out", 1)
        ];
    }

    public string InstanceName { get; }
    public string KindId => "cameo.dram.sdram";
    public string Protocol { get; }
    public IReadOnlyList<FlagshipPortDef> Ports { get; }
    public DramMockConfig Config => _cfg;

    public static DramMockModel FromBlock(FlagshipMockBlock block)
    {
        var p = block.Parameters;
        var aio = block.AnalogIo;
        var cfg = new DramMockConfig(
            SizeBytes: (int)Math.Round(p.GetValueOrDefault("size_bytes", 1024 * 1024)),
            BankCount: Math.Max(1, (int)Math.Round(p.GetValueOrDefault("banks", 4))),
            RowBytes: Math.Max(64, (int)Math.Round(p.GetValueOrDefault("row_bytes", 1024))),
            BusWidthBits: Math.Clamp((int)Math.Round(p.GetValueOrDefault("bus_width", 64)), 8, 64),
            TRcdNs: p.GetValueOrDefault("t_rcd_ns", 15.0),
            TCasNs: p.GetValueOrDefault("t_cas_ns", 15.0),
            TRpNs: p.GetValueOrDefault("t_rp_ns", 15.0),
            RefreshIntervalUs: p.GetValueOrDefault("refresh_us", 64.0),
            IStandbyAmps: aio?.IStandbyAmps ?? p.GetValueOrDefault("i_standby", 0.008),
            IActiveAmps: aio?.IActiveAmps ?? p.GetValueOrDefault("i_active", 0.120),
            IRefreshAmps: p.GetValueOrDefault("i_refresh", Math.Max(0.220, (aio?.IActiveAmps ?? 0.120) * 1.5)),
            ROutOhms: aio?.ROutOhms ?? 40.0,
            CPinFarads: aio?.CPinFarads ?? 1.5e-12);
        return new DramMockModel(block.Name, cfg, block.Protocol);
    }

    public void Reset(CosimResetContext context)
    {
        Array.Fill(_openRow, -1);
        Array.Fill(_bankBusyUntilPs, context.StartTime.Picoseconds);
        _lastRefreshPs = context.StartTime.Picoseconds;
        _refreshingUntilPs = context.StartTime.Picoseconds;
        _prevClkHigh = false;
        _lastRData = 0;
        _lastValid = false;
    }

    public void Preload(int byteOffset, ReadOnlySpan<byte> data)
    {
        if (byteOffset < 0 || byteOffset + data.Length > _mem.Length)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Preload exceeds DRAM capacity.");
        data.CopyTo(_mem.AsSpan(byteOffset, data.Length));
    }

    public void InjectBitFlip(ulong byteAddress, byte xorMask)
    {
        if (byteAddress >= (ulong)_mem.Length)
            throw new ArgumentOutOfRangeException(nameof(byteAddress));
        _mem[(int)byteAddress] ^= xorMask;
    }

    public int GetOpenRow(int bank) => _openRow[bank];

    public DramTransactionResult ReadWord(CosimTime time, ulong byteAddress, ICosimEventSink? events = null) =>
        ExecuteMemoryOp(time, byteAddress, isWrite: false, writeData: 0UL, events);

    public DramTransactionResult WriteWord(CosimTime time, ulong byteAddress, ulong data, ICosimEventSink? events = null) =>
        ExecuteMemoryOp(time, byteAddress, isWrite: true, writeData: data, events);

    public void PrechargeAll(CosimTime time, ICosimEventSink? events = null)
    {
        Array.Fill(_openRow, -1);
        long busyUntil = time.Picoseconds + NsToPs(_cfg.TRpNs);
        Array.Fill(_bankBusyUntilPs, busyUntil);
        events?.Emit(new CosimEvent(
            time.Picoseconds, InstanceName, CosimEventCategory.DramBank, "precharge_all",
            "All DRAM banks precharged to idle/standby.",
            LatencyPs: NsToPs(_cfg.TRpNs),
            CurrentAmps: _cfg.IStandbyAmps));
        EmitPower(time, events);
    }

    public void Refresh(CosimTime time, ICosimEventSink? events = null)
    {
        Array.Fill(_openRow, -1);
        _lastRefreshPs = time.Picoseconds;
        long tRfcPs = NsToPs(_cfg.TRpNs + _cfg.TRcdNs + _cfg.TCasNs);
        _refreshingUntilPs = time.Picoseconds + tRfcPs;
        Array.Fill(_bankBusyUntilPs, _refreshingUntilPs);
        events?.Emit(new CosimEvent(
            time.Picoseconds, InstanceName, CosimEventCategory.DramBank, "auto_refresh",
            $"Auto-refresh cycle issued (tRFC={tRfcPs * 1e-3:F1}ns).",
            LatencyPs: tRfcPs,
            CurrentAmps: _cfg.IRefreshAmps));
        EmitPower(time, events);
    }

    public void Evaluate(
        CosimTime time,
        IReadOnlyDictionary<string, CosimVector> inputs,
        IDictionary<string, CosimVector> outputs,
        ICosimEventSink events)
    {
        bool rstN = !inputs.TryGetValue("rst_n", out var rVec) || rVec.IsHigh;
        if (!rstN)
        {
            Reset(new CosimResetContext(time));
            outputs["rdata"] = CosimVector.Zero(_cfg.BusWidthBits);
            outputs["ready"] = CosimVector.Zero(1);
            outputs["valid"] = CosimVector.Zero(1);
            return;
        }

        bool clkHigh = inputs.TryGetValue("clk", out var cVec) && cVec.IsHigh;
        bool risingEdge = clkHigh && !_prevClkHigh;
        _prevClkHigh = clkHigh;

        if (risingEdge)
        {
            _lastValid = false;
            ulong cmd = inputs.TryGetValue("cmd", out var cmdVec) ? cmdVec.Value : 0UL;
            ulong addr = inputs.TryGetValue("addr", out var addrVec) ? addrVec.Value : 0UL;
            ulong wdata = inputs.TryGetValue("wdata", out var wdVec) ? wdVec.Value : 0UL;

            switch (cmd)
            {
                case 2: // READ
                {
                    var res = ReadWord(time, addr, events);
                    if (res.Succeeded) { _lastRData = res.Data; _lastValid = true; }
                    break;
                }
                case 3: // WRITE
                    WriteWord(time, addr, wdata, events);
                    break;
                case 4: // PRECHARGE ALL
                    PrechargeAll(time, events);
                    break;
                case 5: // AUTO REFRESH
                    Refresh(time, events);
                    break;
            }
        }

        outputs["rdata"] = CosimVector.FromUInt(_lastRData, _cfg.BusWidthBits);
        outputs["ready"] = CosimVector.FromBool(time.Picoseconds >= _refreshingUntilPs);
        outputs["valid"] = CosimVector.FromBool(_lastValid);
    }

    public CosimAnalogLoad GetAnalogLoad()
    {
        // Determine instantaneous operating power state: refresh > active bank > standby
        bool anyOpen = false;
        long maxBusy = 0;
        for (int b = 0; b < _cfg.BankCount; ++b)
        {
            if (_openRow[b] >= 0) anyOpen = true;
            if (_bankBusyUntilPs[b] > maxBusy) maxBusy = _bankBusyUntilPs[b];
        }
        double current = _refreshingUntilPs > _lastRefreshPs && _refreshingUntilPs >= maxBusy && !anyOpen
            ? _cfg.IRefreshAmps
            : (anyOpen ? _cfg.IActiveAmps : _cfg.IStandbyAmps);
        return new CosimAnalogLoad(current, _cfg.ROutOhms, _cfg.CPinFarads);
    }

    public void GetRailLoads(CosimTime time, IList<RailCurrentLoad> loads)
    {
        var load = GetAnalogLoad();
        loads.Add(new RailCurrentLoad(PowerRailNet, GroundRailNet, load.SupplyCurrentAmps, 0.0, 2e-9));
    }

    public void OnRailStateChanged(CosimTime time, in CosimRailState rail, ICosimEventSink events)
    {
        if (string.Equals(rail.RailNet, PowerRailNet, StringComparison.OrdinalIgnoreCase) && rail.Health is RailHealth.Undervoltage or RailHealth.Unpowered)
        {
            Array.Fill(_openRow, -1);
            events.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.PowerState, "dram_brownout_precharge",
                $"DRAM '{InstanceName}' forced bank close on '{PowerRailNet}' brownout ({rail.VoltageV:F3}V)."));
        }
    }

    public long CaptureCheckpoint()
    {
        long token = _nextCpToken++;
        _checkpoints.Push(new DramCheckpoint(
            token, _lastRefreshPs, _refreshingUntilPs, _prevClkHigh, _lastRData, _lastValid,
            (int[])_openRow.Clone(), (long[])_bankBusyUntilPs.Clone(), new Dictionary<int, byte[]>()));
        return token;
    }

    public void RollbackToCheckpoint(long token)
    {
        if (_checkpoints.Count == 0 || _checkpoints.Peek().Token != token)
            throw new InvalidOperationException($"DRAM checkpoint token mismatch ({token}).");
        var cp = _checkpoints.Pop();
        _lastRefreshPs = cp.LastRefreshPs;
        _refreshingUntilPs = cp.RefreshingUntilPs;
        _prevClkHigh = cp.PrevClkHigh;
        _lastRData = cp.LastRData;
        _lastValid = cp.LastValid;
        Array.Copy(cp.OpenRow, _openRow, _openRow.Length);
        Array.Copy(cp.BankBusyUntilPs, _bankBusyUntilPs, _bankBusyUntilPs.Length);
        foreach (var (pageIdx, origPage) in cp.OriginalDirtyPages)
        {
            int dst = pageIdx * DirtyPageBytes;
            int len = Math.Min(DirtyPageBytes, _mem.Length - dst);
            Buffer.BlockCopy(origPage, 0, _mem, dst, len);
        }
    }

    public void CommitCheckpoint(long token)
    {
        if (_checkpoints.Count == 0 || _checkpoints.Peek().Token != token)
            throw new InvalidOperationException($"DRAM checkpoint token mismatch ({token}).");
        _checkpoints.Pop();
    }

    private void RecordDirtyRange(int byteOffset, int length)
    {
        if (_checkpoints.Count == 0) return;
        int firstPage = byteOffset / DirtyPageBytes;
        int lastPage = (byteOffset + Math.Max(1, length) - 1) / DirtyPageBytes;
        foreach (var cp in _checkpoints)
        {
            for (int p = firstPage; p <= lastPage; p++)
            {
                if (!cp.OriginalDirtyPages.ContainsKey(p))
                {
                    int src = p * DirtyPageBytes;
                    int len = Math.Min(DirtyPageBytes, _mem.Length - src);
                    var copy = new byte[len];
                    Buffer.BlockCopy(_mem, src, copy, 0, len);
                    cp.OriginalDirtyPages[p] = copy;
                }
            }
        }
    }

    public byte[] SnapshotState()
    {
        using var ms = new MemoryStream(_mem.Length + 64 + _cfg.BankCount * 12);
        using var bw = new BinaryWriter(ms);
        bw.Write(0x4452414D); // "DRAM" magic
        bw.Write(_cfg.BankCount);
        bw.Write(_mem.Length);
        bw.Write(_lastRefreshPs);
        bw.Write(_refreshingUntilPs);
        bw.Write(_prevClkHigh);
        bw.Write(_lastRData);
        bw.Write(_lastValid);
        for (int b = 0; b < _cfg.BankCount; ++b)
        {
            bw.Write(_openRow[b]);
            bw.Write(_bankBusyUntilPs[b]);
        }
        bw.Write(_mem);
        return ms.ToArray();
    }

    public void RestoreState(ReadOnlySpan<byte> state)
    {
        using var ms = new MemoryStream(state.ToArray(), writable: false);
        using var br = new BinaryReader(ms);
        int magic = br.ReadInt32();
        if (magic != 0x4452414D) throw new InvalidDataException("Invalid DRAM snapshot magic.");
        int banks = br.ReadInt32();
        int memLen = br.ReadInt32();
        if (banks != _cfg.BankCount || memLen != _mem.Length)
            throw new InvalidDataException("DRAM snapshot geometry mismatch.");
        _lastRefreshPs = br.ReadInt64();
        _refreshingUntilPs = br.ReadInt64();
        _prevClkHigh = br.ReadBoolean();
        _lastRData = br.ReadUInt64();
        _lastValid = br.ReadBoolean();
        for (int b = 0; b < _cfg.BankCount; ++b)
        {
            _openRow[b] = br.ReadInt32();
            _bankBusyUntilPs[b] = br.ReadInt64();
        }
        int read = br.Read(_mem, 0, _mem.Length);
        if (read != _mem.Length) throw new InvalidDataException("Truncated DRAM memory snapshot.");
    }

    private DramTransactionResult ExecuteMemoryOp(
        CosimTime time,
        ulong byteAddress,
        bool isWrite,
        ulong writeData,
        ICosimEventSink? events)
    {
        int wordBytes = Math.Max(1, _cfg.BusWidthBits / 8);
        if (byteAddress + (ulong)wordBytes > (ulong)_mem.Length)
        {
            events?.Emit(new CosimEvent(
                time.Picoseconds, InstanceName, CosimEventCategory.ProtocolViolation, "dram_out_of_bounds",
                $"DRAM {(isWrite ? "write" : "read")} address 0x{byteAddress:X} exceeds size 0x{_mem.Length:X}.",
                Address: byteAddress));
            return new DramTransactionResult(false, 0, -1, -1, "error", 0, "out_of_bounds");
        }

        // Check periodic refresh window compliance
        long refreshLimitPs = (long)Math.Round(_cfg.RefreshIntervalUs * 1_000_000.0);
        if (time.Picoseconds - _lastRefreshPs > refreshLimitPs)
        {
            events?.Emit(new CosimEvent(
                time.Picoseconds, InstanceName, CosimEventCategory.ProtocolViolation, "dram_refresh_overdue",
                $"DRAM refresh overdue by {(time.Picoseconds - _lastRefreshPs - refreshLimitPs) * 1e-6:F2}us (limit={_cfg.RefreshIntervalUs}us).",
                Address: byteAddress));
        }

        // Address decode: bank-interleaved rows
        int rowIndexGlobal = (int)(byteAddress / (ulong)_cfg.RowBytes);
        int bank = rowIndexGlobal % _cfg.BankCount;
        int row = rowIndexGlobal / _cfg.BankCount;

        string rowStatus;
        long latencyPs;
        if (_openRow[bank] == row)
        {
            rowStatus = "row_hit";
            latencyPs = NsToPs(_cfg.TCasNs);
        }
        else if (_openRow[bank] < 0)
        {
            rowStatus = "row_open";
            latencyPs = NsToPs(_cfg.TRcdNs + _cfg.TCasNs);
            _openRow[bank] = row;
        }
        else
        {
            rowStatus = "row_miss";
            latencyPs = NsToPs(_cfg.TRpNs + _cfg.TRcdNs + _cfg.TCasNs);
            _openRow[bank] = row;
        }

        _bankBusyUntilPs[bank] = Math.Max(_bankBusyUntilPs[bank], time.Picoseconds) + latencyPs;

        ulong data;
        int offset = (int)byteAddress;
        if (isWrite)
        {
            RecordDirtyRange(offset, wordBytes);
            WriteLittleEndian(_mem.AsSpan(offset, wordBytes), writeData);
            data = writeData;
        }
        else
        {
            data = ReadLittleEndian(_mem.AsSpan(offset, wordBytes));
        }

        events?.Emit(new CosimEvent(
            time.Picoseconds, InstanceName, CosimEventCategory.DramBank, rowStatus,
            $"Bank {bank} Row {row} {rowStatus} ({latencyPs * 1e-3:F1}ns).",
            Address: byteAddress,
            Data: data,
            LatencyPs: latencyPs,
            CurrentAmps: _cfg.IActiveAmps,
            Fields: new Dictionary<string, string> { ["bank"] = bank.ToString(), ["row"] = row.ToString(), ["op"] = isWrite ? "write" : "read" }));

        events?.Emit(new CosimEvent(
            time.Picoseconds, InstanceName, CosimEventCategory.BusTransaction, isWrite ? "write" : "read",
            $"DRAM {(isWrite ? "WRITE" : "READ")} @0x{byteAddress:X} = 0x{data:X} ({rowStatus}).",
            Address: byteAddress,
            Data: data,
            LatencyPs: latencyPs));

        EmitPower(time, events);
        return new DramTransactionResult(true, data, bank, row, rowStatus, latencyPs);
    }

    private void EmitPower(CosimTime time, ICosimEventSink? events)
    {
        var load = GetAnalogLoad();
        events?.Emit(new CosimEvent(
            time.Picoseconds, InstanceName, CosimEventCategory.PowerState, "supply_load",
            $"DRAM instantaneous supply draw = {load.SupplyCurrentAmps * 1e3:F1} mA.",
            CurrentAmps: load.SupplyCurrentAmps));
    }

    private static long NsToPs(double ns) => (long)Math.Round(ns * 1_000.0);

    private static void WriteLittleEndian(Span<byte> dst, ulong val)
    {
        for (int i = 0; i < dst.Length; ++i) dst[i] = (byte)((val >> (8 * i)) & 0xFF);
    }

    private static ulong ReadLittleEndian(ReadOnlySpan<byte> src)
    {
        ulong v = 0;
        for (int i = 0; i < src.Length; ++i) v |= ((ulong)src[i]) << (8 * i);
        return v;
    }
}
