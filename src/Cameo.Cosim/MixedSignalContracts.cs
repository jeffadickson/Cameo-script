namespace Cameo.Cosim;

/// <summary>True 4-state logic value separating High-Z from Unknown (X).</summary>
public enum LogicBit : byte
{
    Zero = 0,
    One = 1,
    HighZ = 2,
    Unknown = 3
}

/// <summary>IEEE-1364 8-level drive strength for open-drain, pull-up/down, tri-state, and contention resolution.</summary>
public enum DriveStrength : byte
{
    HighZ = 0,
    SmallCap = 1,
    MediumCap = 2,
    Weak = 3,
    LargeCap = 4,
    Pull = 5,
    Strong = 6,
    Supply = 7
}

public readonly record struct DrivenBit(LogicBit State, DriveStrength Strength)
{
    public static DrivenBit Z => new(LogicBit.HighZ, DriveStrength.HighZ);
    public static DrivenBit Strong0 => new(LogicBit.Zero, DriveStrength.Strong);
    public static DrivenBit Strong1 => new(LogicBit.One, DriveStrength.Strong);
    public static DrivenBit Pull0 => new(LogicBit.Zero, DriveStrength.Pull);
    public static DrivenBit Pull1 => new(LogicBit.One, DriveStrength.Pull);
    public static DrivenBit Supply0 => new(LogicBit.Zero, DriveStrength.Supply);
    public static DrivenBit Supply1 => new(LogicBit.One, DriveStrength.Supply);
    public static DrivenBit X => new(LogicBit.Unknown, DriveStrength.Strong);

    public char ToVcdChar() => State switch
    {
        LogicBit.Zero => Strength <= DriveStrength.Pull ? 'l' : '0',
        LogicBit.One => Strength <= DriveStrength.Pull ? 'h' : '1',
        LogicBit.HighZ => 'z',
        _ => 'x'
    };
}

/// <summary>
/// 64-bit 4-state logic vector with explicit <see cref="HighZBits"/> and IEEE-1364 <see cref="Strength"/>
/// (eliminating the X/Z ambiguity of legacy 2-mask vectors).
/// </summary>
public readonly record struct CosimStrengthVector(
    ulong ValueBits,
    ulong UnknownBits,
    ulong HighZBits,
    int Width = 1,
    DriveStrength Strength = DriveStrength.Strong)
{
    public static CosimStrengthVector FromDrivenBit(DrivenBit bit) => bit.State switch
    {
        LogicBit.Zero => new(0UL, 0UL, 0UL, 1, bit.Strength),
        LogicBit.One => new(1UL, 0UL, 0UL, 1, bit.Strength),
        LogicBit.HighZ => new(0UL, 0UL, 1UL, 1, DriveStrength.HighZ),
        _ => new(0UL, 1UL, 0UL, 1, bit.Strength)
    };

    public static CosimStrengthVector FromUInt(ulong value, int width, DriveStrength strength = DriveStrength.Strong)
    {
        int w = Math.Clamp(width, 1, 64);
        ulong mask = w == 64 ? ulong.MaxValue : ((1UL << w) - 1UL);
        return new(value & mask, 0UL, 0UL, w, strength);
    }

    public static CosimStrengthVector HighZ(int width = 1)
    {
        int w = Math.Clamp(width, 1, 64);
        ulong mask = w == 64 ? ulong.MaxValue : ((1UL << w) - 1UL);
        return new(0UL, 0UL, mask, w, DriveStrength.HighZ);
    }

    public DrivenBit GetBit(int index)
    {
        ulong bit = 1UL << index;
        if ((UnknownBits & bit) != 0) return new DrivenBit(LogicBit.Unknown, Strength);
        if ((HighZBits & bit) != 0) return DrivenBit.Z;
        return new DrivenBit((ValueBits & bit) != 0 ? LogicBit.One : LogicBit.Zero, Strength);
    }

    public string ToVcdString()
    {
        var chars = new char[Width];
        for (int i = 0; i < Width; i++)
            chars[Width - 1 - i] = GetBit(i).ToVcdChar();
        return new string(chars);
    }
}

/// <summary>Exact IEEE-1364 multi-driver net resolver with contention detection.</summary>
public static class CosimNetResolver
{
    public static (DrivenBit Resolved, bool Contention) Resolve(ReadOnlySpan<DrivenBit> drivers)
    {
        DriveStrength maxStr = DriveStrength.HighZ;
        bool hasZero = false, hasOne = false, hasUnknown = false;

        foreach (var d in drivers)
        {
            if (d.State == LogicBit.HighZ || d.Strength == DriveStrength.HighZ) continue;
            if (d.Strength > maxStr)
            {
                maxStr = d.Strength;
                hasZero = d.State == LogicBit.Zero;
                hasOne = d.State == LogicBit.One;
                hasUnknown = d.State == LogicBit.Unknown;
            }
            else if (d.Strength == maxStr)
            {
                if (d.State == LogicBit.Zero) hasZero = true;
                else if (d.State == LogicBit.One) hasOne = true;
                else if (d.State == LogicBit.Unknown) hasUnknown = true;
            }
        }

        if (maxStr == DriveStrength.HighZ)
            return (DrivenBit.Z, false);
        if (hasZero && hasOne)
            return (new DrivenBit(LogicBit.Unknown, maxStr), maxStr >= DriveStrength.Strong);
        if (hasUnknown)
            return (new DrivenBit(LogicBit.Unknown, maxStr), false);
        return (new DrivenBit(hasOne ? LogicBit.One : LogicBit.Zero, maxStr), false);
    }
}

public enum RailHealth : byte
{
    Unpowered = 0,
    Undervoltage = 1,
    Valid = 2,
    Overvoltage = 3
}

public readonly record struct CosimRailState(
    string RailNet,
    string GroundNet,
    double VoltageV,
    double OpMinV,
    double OpMaxV,
    RailHealth Health);

public readonly record struct RailCurrentLoad(
    string PowerRailNet,
    string GroundRailNet,
    double StaticCurrentAmps,
    double DynamicChargeCoulombs = 0.0,
    double SlewTimeSeconds = 1e-9);

/// <summary>Optional multi-rail power-aware co-simulation model contract closing the analog PDN loop.</summary>
public interface ICosimPowerDomainModel : ICosimModel
{
    void GetRailLoads(CosimTime time, IList<RailCurrentLoad> loads);
    void OnRailStateChanged(CosimTime time, in CosimRailState rail, ICosimEventSink events);
}

/// <summary>
/// Fast dirty-page / undo-log checkpointing contract avoiding full-array copies on speculative SPICE steps.
/// </summary>
public interface IDeltaSnapshotModel : ICosimModel
{
    long CaptureCheckpoint();
    void RollbackToCheckpoint(long token);
    void CommitCheckpoint(long token);
}

public enum MixedBridgeMode : byte
{
    E2L,
    L2E,
    Bidir,
    OpenDrain,
    DiffRx,
    DiffTx
}

/// <summary>
/// Supply-sensitive E2L/L2E/OpenDrain/Diff bridge specification auto-synthesized from PCBForge
/// <c>LogicSpec</c> with live rail-tracking hysteresis thresholds and ESD clamp-diode modeling.
/// </summary>
public sealed record SupplySensitiveBridgeSpec(
    string Name,
    MixedBridgeMode Mode,
    string DigitalNet,
    string AnalogNet,
    string? AnalogNegNet,
    string PowerRailNet,
    string GroundRailNet,
    double VilRatio = 0.30,
    double VihRatio = 0.70,
    double? FixedVilV = null,
    double? FixedVihV = null,
    double HysteresisV = 0.05,
    double ROutHighOhms = 40.0,
    double ROutLowOhms = 35.0,
    double CPinFarads = 2e-12,
    double TRiseSeconds = 2e-9,
    double TFallSeconds = 2e-9,
    bool EnableEsdClamps = true,
    double ClampOffsetV = 0.3,
    double ClampSeriesOhms = 20.0,
    double ClampMaxCurrentA = 0.010);

public enum AnalogStepOutcome : byte
{
    Accepted,
    ThresholdCrossed,
    RejectedConvergence
}

public readonly record struct AnalogCrossingEvent(
    string BridgeName,
    long CrossingTimePs,
    LogicBit NewLogicState,
    double CrossingVoltageV);

/// <summary>
/// Analog solver backend interface implemented both by PCBForge's built-in C# nodal PDN/bridge solver
/// and by VeloSim / Spice V2 native C++20 co-simulation DLLs.
/// </summary>
public interface IAnalogSolverBackend
{
    double CurrentTimeSeconds { get; }
    void SetBridgeTarget(string bridgeName, double targetVoltageV, double conductanceS, double rampSeconds);
    void SetRailCurrentLoad(string powerRailNet, string groundRailNet, double currentAmps, double slewSeconds);
    void AddBreakpoint(double timeSeconds);
    AnalogStepOutcome ProposeStep(double maxTargetTimeSeconds, out double reachedTimeSeconds, List<AnalogCrossingEvent> crossings);
    void AcceptStep();
    void RejectStep();
    double GetNodeVoltage(string netName);
    double GetBranchCurrent(string branchId);
    double GetClampCurrent(string bridgeName);
    IReadOnlyCollection<string> NodeNames { get; }
}

public interface ICosimProtocolMonitor
{
    string MonitorId { get; }
    string Protocol { get; }
    void Observe(CosimTime time, IReadOnlyDictionary<string, CosimStrengthVector> nets, ICosimEventSink events);
    string? LastDecodedSummary { get; }
}

public interface IUnifiedWaveformSink : IDisposable
{
    void DeclareAnalogNode(string name);
    void DeclareDigitalNet(string name, int width, bool isWiredAnd = false);
    void DeclareProtocolTrack(string name);
    void RecordCommittedStep(
        CosimTime time,
        IReadOnlyDictionary<string, double> analogValues,
        IReadOnlyDictionary<string, CosimStrengthVector> digitalValues,
        IReadOnlyDictionary<string, string> protocolStrings);
}

public interface IMixedSignalCoordinator
{
    CosimTime CurrentTime { get; }
    long PeekNextDigitalEventPs();
    void ScheduleDigitalEvent(long timePs, Action action);
    void StepTo(CosimTime targetTime);
    void RegisterMonitor(ICosimProtocolMonitor monitor);
    void AttachWaveformSink(IUnifiedWaveformSink sink);
}
