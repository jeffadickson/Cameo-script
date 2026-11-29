using Cameo.Netlist;

namespace Cameo.Cosim.Models;

/// <summary>
/// Behavioral JEDEC SPI NOR Flash mock model (<c>kind="cameo.flash.spi"</c>) supporting
/// JEDEC ID (<c>0x9F</c>), Read Data (<c>0x03</c>), Read Status (<c>0x05</c>),
/// Write Enable (<c>0x06</c>), Page Program (<c>0x02</c>), and 4 KiB Sector Erase (<c>0x20</c>)
/// via both byte-level SPI transfers and bit-banged 4-pin (<c>cs_n, sclk, mosi, miso</c>)
/// <see cref="Evaluate"/>.
/// </summary>
public sealed class SpiFlashMockModel : ICosimModel
{
    private readonly byte[] _mem;
    private readonly byte[] _jedecId;
    private readonly double _iStandby;
    private readonly double _iActive;
    private bool _writeEnable;
    private bool _csActive;
    private bool _prevSclk;
    private byte _rxShift;
    private byte _txShift;
    private int _bitCount;
    private readonly List<byte> _frame = [];
    private int _readAddr = -1;

    public SpiFlashMockModel(
        string instanceName,
        int sizeBytes = 64 * 1024,
        uint jedecId = 0xEF4018,
        double iStandbyAmps = 50e-6,
        double iActiveAmps = 12e-3)
    {
        InstanceName = instanceName;
        _mem = new byte[sizeBytes];
        Array.Fill(_mem, (byte)0xFF);
        _jedecId = [(byte)((jedecId >> 16) & 0xFF), (byte)((jedecId >> 8) & 0xFF), (byte)(jedecId & 0xFF)];
        _iStandby = iStandbyAmps;
        _iActive = iActiveAmps;

        Ports =
        [
            new FlagshipPortDef("cs_n", "in", 1),
            new FlagshipPortDef("sclk", "in", 1),
            new FlagshipPortDef("mosi", "in", 1),
            new FlagshipPortDef("miso", "out", 1)
        ];
    }

    public string InstanceName { get; }
    public string KindId => "cameo.flash.spi";
    public string Protocol => "spi";
    public IReadOnlyList<FlagshipPortDef> Ports { get; }

    public static SpiFlashMockModel FromBlock(FlagshipMockBlock block)
    {
        var p = block.Parameters;
        int sz = Math.Max(4096, (int)Math.Round(p.GetValueOrDefault("size_bytes", 64 * 1024)));
        uint jedec = (uint)Math.Round(p.GetValueOrDefault("jedec_id", 0xEF4018));
        return new SpiFlashMockModel(
            block.Name,
            sz,
            jedec,
            block.AnalogIo?.IStandbyAmps ?? 50e-6,
            block.AnalogIo?.IActiveAmps ?? 12e-3);
    }

    public void Reset(CosimResetContext context)
    {
        _writeEnable = false;
        _csActive = false;
        _prevSclk = false;
        _rxShift = 0;
        _txShift = 0;
        _bitCount = 0;
        _frame.Clear();
        _readAddr = -1;
    }

    public void Preload(int offset, ReadOnlySpan<byte> data)
    {
        data.CopyTo(_mem.AsSpan(offset, data.Length));
    }

    /// <summary>Executes a complete CS-low to CS-high SPI transaction at byte granularity.</summary>
    public byte[] TransferTransaction(CosimTime time, ReadOnlySpan<byte> mosiBytes, ICosimEventSink? events = null)
    {
        var miso = new byte[mosiBytes.Length];
        _frame.Clear();
        _readAddr = -1;
        for (int i = 0; i < mosiBytes.Length; ++i)
        {
            miso[i] = ProcessByte(time, mosiBytes[i], events);
        }
        FinishTransaction(time, events);
        return miso;
    }

    public void Evaluate(
        CosimTime time,
        IReadOnlyDictionary<string, CosimVector> inputs,
        IDictionary<string, CosimVector> outputs,
        ICosimEventSink events)
    {
        bool csLow = inputs.TryGetValue("cs_n", out var cs) && cs.IsLow;
        bool sclk = inputs.TryGetValue("sclk", out var ck) && ck.IsHigh;
        bool mosi = inputs.TryGetValue("mosi", out var mo) && mo.IsHigh;

        if (!csLow)
        {
            if (_csActive) FinishTransaction(time, events);
            _csActive = false;
            _bitCount = 0;
            _frame.Clear();
            _readAddr = -1;
            _prevSclk = sclk;
            outputs["miso"] = CosimVector.Unknown(1); // High-Z when CS deasserted
            return;
        }

        if (!_csActive)
        {
            _csActive = true;
            _bitCount = 0;
            _rxShift = 0;
            _txShift = 0;
            _frame.Clear();
            _readAddr = -1;
        }

        // SPI Mode 0: sample MOSI on rising edge, shift out MISO MSB-first
        bool outBit = (_txShift & 0x80) != 0;
        if (sclk && !_prevSclk)
        {
            _rxShift = (byte)((_rxShift << 1) | (mosi ? 1 : 0));
            _txShift <<= 1;
            _bitCount++;
            if (_bitCount == 8)
            {
                _txShift = ProcessByte(time, _rxShift, events);
                _rxShift = 0;
                _bitCount = 0;
            }
        }
        _prevSclk = sclk;
        outputs["miso"] = CosimVector.FromBool(outBit);
    }

    private byte ProcessByte(CosimTime time, byte rx, ICosimEventSink? events)
    {
        _frame.Add(rx);
        byte cmd = _frame[0];

        if (cmd == 0x9F) // JEDEC ID
        {
            int idx = _frame.Count - 1;
            return idx >= 0 && idx < _jedecId.Length ? _jedecId[idx] : (byte)0x00;
        }
        if (cmd == 0x05) // Read Status Register
        {
            return (byte)(_writeEnable ? 0x02 : 0x00);
        }
        if (cmd == 0x03) // Read Data (cmd + 24-bit addr + stream)
        {
            if (_frame.Count == 4)
            {
                _readAddr = (_frame[1] << 16) | (_frame[2] << 8) | _frame[3];
                return _readAddr < _mem.Length ? _mem[_readAddr] : (byte)0xFF;
            }
            if (_frame.Count > 4 && _readAddr >= 0)
            {
                _readAddr = (_readAddr + 1) % _mem.Length;
                return _mem[_readAddr];
            }
        }
        return 0xFF;
    }

    private void FinishTransaction(CosimTime time, ICosimEventSink? events)
    {
        if (_frame.Count == 0) return;
        byte cmd = _frame[0];
        if (cmd == 0x06) // WREN
        {
            _writeEnable = true;
            events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.BusTransaction, "spi_wren", "SPI Flash write-enable latched."));
        }
        else if (cmd == 0x02 && _frame.Count >= 5) // Page Program
        {
            int addr = (_frame[1] << 16) | (_frame[2] << 8) | _frame[3];
            if (!_writeEnable)
            {
                events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.ProtocolViolation, "spi_write_without_wren", "Page program attempted without WREN.", Address: (ulong)addr));
                return;
            }
            for (int i = 4; i < _frame.Count && addr + (i - 4) < _mem.Length; ++i)
            {
                _mem[addr + (i - 4)] &= _frame[i]; // Real NOR flash programs 1 -> 0 bits
            }
            _writeEnable = false;
            events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.MemoryAccess, "spi_page_program", $"Programmed {_frame.Count - 4} byte(s) at 0x{addr:X}.", Address: (ulong)addr));
        }
        else if (cmd == 0x20 && _frame.Count >= 4) // 4 KiB Sector Erase
        {
            int addr = ((_frame[1] << 16) | (_frame[2] << 8) | _frame[3]) & ~0xFFF;
            if (!_writeEnable)
            {
                events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.ProtocolViolation, "spi_erase_without_wren", "Sector erase attempted without WREN.", Address: (ulong)addr));
                return;
            }
            int len = Math.Min(4096, Math.Max(0, _mem.Length - addr));
            Array.Fill(_mem, (byte)0xFF, addr, len);
            _writeEnable = false;
            events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.MemoryAccess, "spi_sector_erase", $"Erased 4 KiB sector at 0x{addr:X}.", Address: (ulong)addr));
        }
    }

    public CosimAnalogLoad GetAnalogLoad() => new(_csActive ? _iActive : _iStandby, 50.0, 4e-12);

    public byte[] SnapshotState()
    {
        using var ms = new MemoryStream(_mem.Length + 64 + _frame.Count);
        using var bw = new BinaryWriter(ms);
        bw.Write(0x53504947); // "SPIG" v2 (includes full bit-level shift state for SPICE rollback!)
        bw.Write(_mem.Length);
        bw.Write(_writeEnable);
        bw.Write(_csActive);
        bw.Write(_prevSclk);
        bw.Write(_rxShift);
        bw.Write(_txShift);
        bw.Write(_bitCount);
        bw.Write(_readAddr);
        bw.Write(_frame.Count);
        foreach (byte b in _frame) bw.Write(b);
        bw.Write(_mem);
        return ms.ToArray();
    }

    public void RestoreState(ReadOnlySpan<byte> state)
    {
        using var ms = new MemoryStream(state.ToArray(), writable: false);
        using var br = new BinaryReader(ms);
        int magic = br.ReadInt32();
        if (magic != 0x53504947 && magic != 0x53504946) throw new InvalidDataException("Invalid SPI Flash snapshot.");
        int len = br.ReadInt32();
        if (len != _mem.Length) throw new InvalidDataException("SPI Flash size mismatch.");
        _writeEnable = br.ReadBoolean();
        _csActive = br.ReadBoolean();
        _prevSclk = br.ReadBoolean();
        if (magic == 0x53504947)
        {
            _rxShift = br.ReadByte();
            _txShift = br.ReadByte();
            _bitCount = br.ReadInt32();
            _readAddr = br.ReadInt32();
            int fLen = br.ReadInt32();
            _frame.Clear();
            for (int i = 0; i < fLen; i++) _frame.Add(br.ReadByte());
        }
        br.ReadExactly(_mem);
    }
}

/// <summary>
/// Register-mapped I2C slave sensor mock (<c>kind="cameo.i2c.sensor"</c>, e.g., TMP117/INA219)
/// supporting 7-bit addressing, read/write registers, dynamic physical reading updates,
/// event emission, and binary snapshot/restore.
/// </summary>
public sealed class I2cSensorMockModel : ICosimModel
{
    private readonly byte[] _regs = new byte[256];
    private readonly double _iStandby;
    private readonly double _iActive;
    private bool _active;
    private bool _prevScl = true;
    private bool _prevSda = true;
    private int _fsmState; // 0=IDLE, 1=ADDR, 2=REG_PTR, 3=WRITE_DATA, 4=READ_DATA
    private int _bitIdx;
    private byte _shift;
    private byte _regPtr;
    private bool _ackDriveLow;
    private bool _sdaOut = true;

    public I2cSensorMockModel(
        string instanceName,
        byte address7Bit = 0x48,
        double initialTempC = 25.0,
        double iStandbyAmps = 10e-6,
        double iActiveAmps = 250e-6)
    {
        InstanceName = instanceName;
        Address7Bit = address7Bit;
        _iStandby = iStandbyAmps;
        _iActive = iActiveAmps;
        SetTemperatureCelsius(initialTempC);
        _regs[0x0F] = 0x5A; // WHO_AM_I register
        Ports = [new FlagshipPortDef("scl", "in", 1), new FlagshipPortDef("sda", "inout", 1)];
    }

    public string InstanceName { get; }
    public string KindId => "cameo.i2c.sensor";
    public string Protocol => "i2c";
    public byte Address7Bit { get; }
    public IReadOnlyList<FlagshipPortDef> Ports { get; }

    public static I2cSensorMockModel FromBlock(FlagshipMockBlock block)
    {
        byte addr = (byte)Math.Clamp((int)Math.Round(block.Parameters.GetValueOrDefault("address", 0x48)), 0, 127);
        double temp = block.Parameters.GetValueOrDefault("temp_c", 25.0);
        return new I2cSensorMockModel(block.Name, addr, temp, block.AnalogIo?.IStandbyAmps ?? 10e-6, block.AnalogIo?.IActiveAmps ?? 250e-6);
    }

    /// <summary>Encodes temperature in Q8.8 fixed-point into registers 0x00 (MSB) and 0x01 (LSB).</summary>
    public void SetTemperatureCelsius(double tempC)
    {
        short q88 = (short)Math.Clamp(Math.Round(tempC * 256.0), short.MinValue, short.MaxValue);
        _regs[0x00] = (byte)((q88 >> 8) & 0xFF);
        _regs[0x01] = (byte)(q88 & 0xFF);
    }

    public bool WriteRegister(CosimTime time, byte devAddr7, byte regAddr, byte value, ICosimEventSink? events = null)
    {
        if (devAddr7 != Address7Bit) return false;
        _active = true;
        _regs[regAddr] = value;
        events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.BusTransaction, "i2c_write",
            $"I2C[0x{devAddr7:X2}] reg 0x{regAddr:X2} <- 0x{value:X2}", Address: regAddr, Data: value));
        return true;
    }

    public bool TryReadRegister(CosimTime time, byte devAddr7, byte regAddr, out byte value, ICosimEventSink? events = null)
    {
        if (devAddr7 != Address7Bit) { value = 0xFF; return false; }
        _active = true;
        value = _regs[regAddr];
        events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.BusTransaction, "i2c_read",
            $"I2C[0x{devAddr7:X2}] reg 0x{regAddr:X2} -> 0x{value:X2}", Address: regAddr, Data: value));
        return true;
    }

    public void Reset(CosimResetContext context)
    {
        _active = false;
        _prevScl = true;
        _prevSda = true;
        _fsmState = 0;
        _bitIdx = 0;
        _shift = 0;
        _regPtr = 0;
        _ackDriveLow = false;
        _sdaOut = true;
    }

    public void Evaluate(CosimTime time, IReadOnlyDictionary<string, CosimVector> inputs, IDictionary<string, CosimVector> outputs, ICosimEventSink events)
    {
        bool scl = !inputs.TryGetValue("scl", out var sv) || sv.Value != 0;
        bool sdaIn = !inputs.TryGetValue("sda", out var dv) || dv.Value != 0;

        // Detect I2C START (SDA falls while SCL high) and STOP (SDA rises while SCL high)
        if (scl && _prevScl && _prevSda && !sdaIn)
        {
            _fsmState = 1; // ADDR
            _bitIdx = 0;
            _shift = 0;
            _ackDriveLow = false;
            _sdaOut = true;
            _active = true;
        }
        else if (scl && _prevScl && !_prevSda && sdaIn)
        {
            _fsmState = 0; // IDLE
            _ackDriveLow = false;
            _sdaOut = true;
            _active = false;
        }
        else if (_fsmState != 0)
        {
            if (scl && !_prevScl) // Rising edge of SCL: sample SDA
            {
                if (_fsmState is 1 or 2 or 3)
                {
                    if (_bitIdx < 8)
                    {
                        _shift = (byte)((_shift << 1) | (sdaIn ? 1 : 0));
                        _bitIdx++;
                        if (_bitIdx == 8)
                        {
                            if (_fsmState == 1)
                            {
                                byte devAddr = (byte)(_shift >> 1);
                                bool isRead = (_shift & 1) != 0;
                                if (devAddr == Address7Bit)
                                {
                                    _ackDriveLow = true;
                                    _fsmState = isRead ? 4 : 2;
                                    if (isRead) _shift = _regs[_regPtr];
                                }
                                else
                                {
                                    _fsmState = 0;
                                }
                            }
                            else if (_fsmState == 2)
                            {
                                _regPtr = _shift;
                                _ackDriveLow = true;
                                _fsmState = 3;
                            }
                            else if (_fsmState == 3)
                            {
                                WriteRegister(time, Address7Bit, _regPtr++, _shift, events);
                                _ackDriveLow = true;
                            }
                        }
                    }
                    else
                    {
                        // 9th clock completed (ACK phase)
                        _bitIdx = 0;
                        _ackDriveLow = false;
                        if (_fsmState != 4) _shift = 0;
                    }
                }
                else if (_fsmState == 4) // READ_DATA: master samples on rising edge
                {
                    if (_bitIdx == 8)
                    {
                        // Master ACK/NACK bit
                        if (sdaIn) { _fsmState = 0; _sdaOut = true; } // NACK -> end read
                        else { TryReadRegister(time, Address7Bit, ++_regPtr, out _shift, events); _bitIdx = 0; }
                    }
                    else
                    {
                        _bitIdx++;
                    }
                }
            }
            else if (!scl && _prevScl) // Falling edge of SCL: update SDA open-drain output
            {
                if (_ackDriveLow)
                    _sdaOut = false;
                else if (_fsmState == 4 && _bitIdx < 8)
                    _sdaOut = ((_shift >> (7 - _bitIdx)) & 1) != 0;
                else
                    _sdaOut = true;
            }
        }

        _prevScl = scl;
        _prevSda = sdaIn;
        outputs["sda"] = CosimVector.FromBool(_sdaOut);
    }

    public CosimAnalogLoad GetAnalogLoad() => new(_active ? _iActive : _iStandby, 100.0, 5e-12);

    public byte[] SnapshotState()
    {
        var buf = new byte[1 + _regs.Length];
        buf[0] = (byte)(_active ? 1 : 0);
        Buffer.BlockCopy(_regs, 0, buf, 1, _regs.Length);
        return buf;
    }

    public void RestoreState(ReadOnlySpan<byte> state)
    {
        if (state.Length != 1 + _regs.Length) throw new InvalidDataException("Invalid I2C sensor snapshot.");
        _active = state[0] != 0;
        state[1..].CopyTo(_regs);
    }
}

/// <summary>
/// Burst-capable AXI4 / AXI4-Lite behavioral memory slave (<c>kind="cameo.axi4.ram"</c>)
/// aligned with <c>SharpTestBench.Protocols.Axi4Full</c>, supporting configurable base address,
/// wait-state latency, byte write strobes, SLVERR protocol-violation reporting, and binary rollback.
/// </summary>
public sealed class Axi4MemorySlaveMock : ICosimModel
{
    private readonly byte[] _mem;
    private readonly ulong _baseAddress;
    private readonly int _waitStates;
    private readonly double _iStandby;
    private readonly double _iActive;
    private bool _busy;

    public Axi4MemorySlaveMock(
        string instanceName,
        ulong baseAddress = 0x0000_0000,
        int sizeBytes = 64 * 1024,
        int waitStates = 1,
        double iStandbyAmps = 2e-3,
        double iActiveAmps = 25e-3)
    {
        InstanceName = instanceName;
        _baseAddress = baseAddress;
        _mem = new byte[sizeBytes];
        _waitStates = Math.Max(0, waitStates);
        _iStandby = iStandbyAmps;
        _iActive = iActiveAmps;

        Ports =
        [
            new FlagshipPortDef("aclk", "in", 1),
            new FlagshipPortDef("aresetn", "in", 1),
            new FlagshipPortDef("awaddr", "in", 32),
            new FlagshipPortDef("wdata", "in", 64),
            new FlagshipPortDef("wstrb", "in", 8),
            new FlagshipPortDef("araddr", "in", 32),
            new FlagshipPortDef("rdata", "out", 64),
            new FlagshipPortDef("rresp", "out", 2),
            new FlagshipPortDef("bresp", "out", 2)
        ];
    }

    public string InstanceName { get; }
    public string KindId => "cameo.axi4.ram";
    public string Protocol => "axi4";
    public IReadOnlyList<FlagshipPortDef> Ports { get; }

    public static Axi4MemorySlaveMock FromBlock(FlagshipMockBlock block)
    {
        var p = block.Parameters;
        return new Axi4MemorySlaveMock(
            block.Name,
            baseAddress: (ulong)Math.Max(0, Math.Round(p.GetValueOrDefault("base_addr", 0.0))),
            sizeBytes: Math.Max(256, (int)Math.Round(p.GetValueOrDefault("size_bytes", 64 * 1024))),
            waitStates: Math.Max(0, (int)Math.Round(p.GetValueOrDefault("wait_states", 1.0))),
            iStandbyAmps: block.AnalogIo?.IStandbyAmps ?? 2e-3,
            iActiveAmps: block.AnalogIo?.IActiveAmps ?? 25e-3);
    }

    /// <summary>Executes an AXI4 incremental burst write (returns AXI BRESP: 0=OKAY, 2=SLVERR).</summary>
    public int BurstWrite(CosimTime time, ulong startAddr, ReadOnlySpan<ulong> beats, byte wstrb = 0xFF, ICosimEventSink? events = null)
    {
        _busy = true;
        if (startAddr < _baseAddress || (startAddr - _baseAddress) + (ulong)(beats.Length * 8) > (ulong)_mem.Length)
        {
            events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.ProtocolViolation, "axi4_slverr_write",
                $"AXI4 write burst @0x{startAddr:X} ({beats.Length} beats) out of range.", Address: startAddr));
            return 2; // SLVERR
        }
        int off = (int)(startAddr - _baseAddress);
        for (int b = 0; b < beats.Length; ++b)
        {
            ulong val = beats[b];
            for (int lane = 0; lane < 8; ++lane)
            {
                if (((wstrb >> lane) & 1) != 0)
                    _mem[off + b * 8 + lane] = (byte)((val >> (8 * lane)) & 0xFF);
            }
        }
        events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.BusTransaction, "axi4_burst_write",
            $"AXI4 WRITE {beats.Length} beat(s) @0x{startAddr:X}.", Address: startAddr, Data: beats.Length > 0 ? beats[0] : 0UL,
            LatencyPs: (_waitStates + beats.Length) * 10_000L));
        return 0; // OKAY
    }

    /// <summary>Executes an AXI4 incremental burst read (returns AXI RRESP: 0=OKAY, 2=SLVERR).</summary>
    public int BurstRead(CosimTime time, ulong startAddr, Span<ulong> dstBeats, ICosimEventSink? events = null)
    {
        _busy = true;
        if (startAddr < _baseAddress || (startAddr - _baseAddress) + (ulong)(dstBeats.Length * 8) > (ulong)_mem.Length)
        {
            dstBeats.Clear();
            events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.ProtocolViolation, "axi4_slverr_read",
                $"AXI4 read burst @0x{startAddr:X} ({dstBeats.Length} beats) out of range.", Address: startAddr));
            return 2; // SLVERR
        }
        int off = (int)(startAddr - _baseAddress);
        for (int b = 0; b < dstBeats.Length; ++b)
        {
            ulong val = 0;
            for (int lane = 0; lane < 8; ++lane)
                val |= ((ulong)_mem[off + b * 8 + lane]) << (8 * lane);
            dstBeats[b] = val;
        }
        events?.Emit(new CosimEvent(time.Picoseconds, InstanceName, CosimEventCategory.BusTransaction, "axi4_burst_read",
            $"AXI4 READ {dstBeats.Length} beat(s) @0x{startAddr:X}.", Address: startAddr, Data: dstBeats.Length > 0 ? dstBeats[0] : 0UL,
            LatencyPs: (_waitStates + dstBeats.Length) * 10_000L));
        return 0; // OKAY
    }

    public void Reset(CosimResetContext context) => _busy = false;

    public void Evaluate(CosimTime time, IReadOnlyDictionary<string, CosimVector> inputs, IDictionary<string, CosimVector> outputs, ICosimEventSink events)
    {
        bool awValid = inputs.TryGetValue("awvalid", out var awv) && awv.Value != 0;
        bool wValid = inputs.TryGetValue("wvalid", out var wv) && wv.Value != 0;
        bool arValid = inputs.TryGetValue("arvalid", out var arv) && arv.Value != 0;

        ulong rdata = 0;
        int rresp = 0;
        int bresp = 0;
        bool bvalid = false;
        bool rvalid = false;

        if (awValid && wValid)
        {
            ulong awAddr = inputs.TryGetValue("awaddr", out var aa) ? aa.Value : _baseAddress;
            ulong wData = inputs.TryGetValue("wdata", out var wd) ? wd.Value : 0UL;
            byte wStrb = inputs.TryGetValue("wstrb", out var ws) ? (byte)ws.Value : (byte)0xFF;
            bresp = BurstWrite(time, awAddr, [wData], wStrb, events);
            bvalid = true;
        }
        if (arValid)
        {
            ulong arAddr = inputs.TryGetValue("araddr", out var ra) ? ra.Value : _baseAddress;
            Span<ulong> beat = stackalloc ulong[1];
            rresp = BurstRead(time, arAddr, beat, events);
            rdata = beat[0];
            rvalid = true;
        }

        outputs["rdata"] = CosimVector.FromUInt(rdata, 64);
        outputs["rresp"] = CosimVector.FromUInt((ulong)rresp, 2);
        outputs["rvalid"] = CosimVector.FromBool(rvalid);
        outputs["bresp"] = CosimVector.FromUInt((ulong)bresp, 2);
        outputs["bvalid"] = CosimVector.FromBool(bvalid);
    }

    public CosimAnalogLoad GetAnalogLoad() => new(_busy ? _iActive : _iStandby, 40.0, 2e-12);

    public byte[] SnapshotState()
    {
        var buf = new byte[1 + _mem.Length];
        buf[0] = (byte)(_busy ? 1 : 0);
        Buffer.BlockCopy(_mem, 0, buf, 1, _mem.Length);
        return buf;
    }

    public void RestoreState(ReadOnlySpan<byte> state)
    {
        if (state.Length != 1 + _mem.Length) throw new InvalidDataException("Invalid AXI4 RAM snapshot.");
        _busy = state[0] != 0;
        state[1..].CopyTo(_mem);
    }
}
