using Cameo.Cosim;
using Cameo.Cosim.Models;
using Cameo.Netlist;
using Cameo.Netlist.Scripting;
using Xunit;

namespace Cameo.Tests;

public sealed class CameoCosimAndNetlistScriptingTests
{
    [Fact]
    public void Cameo_1_0_netlist_script_builds_hierarchical_netlist_with_units_and_dual_hashes()
    {
        const string script = """
            readonly record StageSpec {
                name: string
                rVal: SharpUnits.Quantity
                cVal: SharpUnits.Quantity
            }

            let stages = [
                StageSpec { name = "s1", rVal = units.qty(1.0, "kOhm"), cVal = units.qty(100.0, "nF") },
                StageSpec { name = "s2", rVal = units.qty(2.2, "kOhm"), cVal = units.qty(47.0, "nF") }
            ]

            net.design("cameo_1_0_filter")
            net.vsrc("V1", "in", "0", units.qty(3.3, "V"))

            var prev = "in"
            for entry in stages.enumerate() {
                let [idx, st] = entry
                let stageNum = idx + 1
                let node = if stageNum == stages.len() { "out" } else { $"mid{stageNum}" }
                net.resistor($"R{stageNum}", prev, node, st.rVal)
                net.capacitor($"C{stageNum}", node, "0", st.cVal)
                prev = node
            }

            net.mock("U_DRAM", "cameo.dram.sdram", "sdram")
            net.mock_param("banks", 4)
            net.mock_port("clk", "input", 1)
            net.mock_analog_io(
                units.qty(0.0, "V"),
                units.qty(1.8, "V"),
                units.qty(40.0, "Ohm"),
                units.qty(3.0, "pF"),
                units.qty(10.0, "mA"),
                units.qty(150.0, "mA")
            )
            net.end_mock()
            net.pcb_board(units.qty(40.0, "mm"), units.qty(25.0, "mm"), 4)
            net.pcb_place("R1", units.qty(10.0, "mm"), units.qty(12.0, "mm"), "top", 0, "0603")
            """;

        var eval = CameoNetlistScriptHost.Evaluate(script);
        Assert.True(eval.Succeeded, string.Join("; ", eval.Diagnostics.Select(d => d.Message)));
        Assert.NotNull(eval.Document);
        Assert.Equal("cameo_1_0_filter", eval.Document!.Name);
        Assert.Equal(5, eval.Document.Circuit.Parts.Count);
        Assert.NotNull(eval.Document.Mocks);
        Assert.Single(eval.Document.Mocks!);
        Assert.Equal("cameo.dram.sdram", eval.Document.Mocks[0].KindId);
        Assert.False(string.IsNullOrWhiteSpace(eval.Document.ElectricalSha256));
        Assert.False(string.IsNullOrWhiteSpace(eval.Document.LayoutSha256));

        string circuitJson = VeloSimIngestion.ExportCircuitJson(eval.Document);
        Assert.Contains("source_component", circuitJson);
        Assert.Contains("pcb_component", circuitJson);
    }

    [Fact]
    public void CosimHub_coordinates_builtin_mocks_and_atomic_checkpoint_rollback()
    {
        var cfg = new DramMockConfig(
            SizeBytes: 64 * 1024,
            BankCount: 4,
            RowBytes: 1024,
            BusWidthBits: 64,
            TRcdNs: 15.0,
            TCasNs: 15.0,
            TRpNs: 15.0,
            RefreshIntervalUs: 10.0,
            IStandbyAmps: 0.010,
            IActiveAmps: 0.150,
            IRefreshAmps: 0.280);

        var dram = new DramMockModel("U_DRAM", cfg);
        var axi = new Axi4MemorySlaveMock("U_AXI_RAM", baseAddress: 0x1000_0000, sizeBytes: 4096, waitStates: 2);
        var hub = new CosimHub();
        hub.AddModel(dram);
        hub.AddModel(axi);
        hub.ResetAll();

        var w1 = dram.WriteWord(CosimTime.FromNanoseconds(10), 0x0000, 0xCAFE_BABE_1234_5678UL, hub);
        Assert.True(w1.Succeeded);
        Assert.Equal(0, axi.BurstWrite(CosimTime.FromNanoseconds(20), 0x1000_0000, [0x1122_3344_5566_7788UL], wstrb: 0xFF, events: hub));

        var snap = hub.SnapshotAll();

        dram.InjectBitFlip(0, 0xFF);
        Assert.Equal(0, axi.BurstWrite(CosimTime.FromNanoseconds(40), 0x1000_0000, [0UL], wstrb: 0xFF, events: hub));

        hub.RestoreAll(snap);
        var r1 = dram.ReadWord(CosimTime.FromNanoseconds(50), 0x0000, hub);
        Assert.Equal(0xCAFE_BABE_1234_5678UL, r1.Data);
        var rx = new ulong[1];
        Assert.Equal(0, axi.BurstRead(CosimTime.FromNanoseconds(60), 0x1000_0000, rx, events: hub));
        Assert.Equal(0x1122_3344_5566_7788UL, rx[0]);
    }

    [Fact]
    public void CameoScriptMockModel_runs_custom_cameo_1_0_behavioral_peripheral_and_rolls_back()
    {
        const string mockScript = """
            fn on_eval(t_ns) {
                let req = mock.get_in("req", 0)
                if req > 0 {
                    mock.set_reg("count", mock.get_reg("count", 0) + 1)
                    mock.set_current_amps(0.008)
                } else {
                    mock.set_current_amps(0.001)
                }
                let cnt = mock.get_reg("count", 0)
                let tripped = if cnt >= threshold { 1 } else { 0 }
                mock.set_out("trip", tripped, 1)
                if tripped == 1 {
                    mock.emit("watchdog_tripped", "Activity threshold reached", cnt, 1)
                }
            }
            """;

        var model = new CameoScriptMockModel(
            instanceName: "U_WDOG",
            scriptSource: mockScript,
            protocol: "custom",
            ports: [new FlagshipPortDef("req", "input", 1), new FlagshipPortDef("trip", "output", 1)],
            parameters: new Dictionary<string, double> { ["threshold"] = 2 },
            analogIo: new FlagshipAnalogIoProfile(0.0, 1.8, 50.0, 2e-12, 0.001, 0.008));

        var hub = new CosimHub();
        hub.AddModel(model);
        var log = new InMemoryCosimEventLog("wdog", new CosimEventFilter(SourceInstance: "U_WDOG"));
        hub.AddListener(log);
        hub.ResetAll();

        var o1 = hub.StepModel("U_WDOG", CosimTime.FromNanoseconds(10), new Dictionary<string, CosimVector> { ["req"] = CosimVector.One() });
        Assert.True(o1["trip"].IsLow);
        var snap = hub.SnapshotAll();

        var o2 = hub.StepModel("U_WDOG", CosimTime.FromNanoseconds(20), new Dictionary<string, CosimVector> { ["req"] = CosimVector.One() });
        Assert.True(o2["trip"].IsHigh);
        Assert.Contains(log.Events, e => e.Kind == "watchdog_tripped");

        hub.RestoreAll(snap);
        var o2Again = hub.StepModel("U_WDOG", CosimTime.FromNanoseconds(20), new Dictionary<string, CosimVector> { ["req"] = CosimVector.Zero() });
        Assert.True(o2Again["trip"].IsLow);
        Assert.Equal(0.001, model.GetAnalogLoad().SupplyCurrentAmps, 6);
    }
}
