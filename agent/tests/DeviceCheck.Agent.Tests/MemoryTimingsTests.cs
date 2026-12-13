using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Core.Normalization;
using DeviceCheck.Agent.Core.Sources;
using DeviceCheck.Agent.Export;

namespace DeviceCheck.Agent.Tests;

public class MemoryTimingsTests
{
    /// <summary>
    /// UMC registers of a real Ryzen 7 7840HS (Phoenix), DDR5-5600 SODIMM 2 × 32 GiB, read through PawnIO.
    /// AIDA64 shows 46-45-45-90 CR1 on this machine. The P-state register reads all-ones on Phoenix.
    /// </summary>
    internal static Dictionary<uint, uint> PhoenixUmc() => new()
    {
        [0x50000] = 0x00000001, [0x50008] = 0x00000000, [0x50100] = 0x80000701, [0x5012C] = 0x05391232,
        [0x50D6C] = 0xFFFFFFFF, [0x50DF0] = 0x000300E8,
        // P0
        [0x50200] = 0x40C50AF0, [0x50204] = 0x2D2D5A2E, [0x50208] = 0x002D0087, [0x5020C] = 0x15000E08,
        [0x50210] = 0x00000020, [0x50214] = 0x001C072C, [0x50218] = 0x00000054, [0x50230] = 0x00002A8C, [0x50260] = 0x01BF01BF,
        // P1 = P0
        [0x50300] = 0x40C50AF0, [0x50304] = 0x2D2D5A2E, [0x50308] = 0x002D0087, [0x5030C] = 0x15000E08,
        [0x50310] = 0x00000020, [0x50314] = 0x001C072C, [0x50318] = 0x00000054, [0x50330] = 0x00002A8C, [0x50360] = 0x01BF01BF,
        // P2: 2000 MT/s
        [0x50400] = 0x404503E8, [0x50404] = 0x10102016, [0x50408] = 0x00100030, [0x5040C] = 0x0C000808,
        [0x50410] = 0x00000020, [0x50414] = 0x00100414, [0x50418] = 0x00000030, [0x50430] = 0x00000F31, [0x50460] = 0x00A000A0,
        // P3: unused
        [0x50500] = 0x40010000, [0x50504] = 0x12122712, [0x50508] = 0x00120039, [0x5050C] = 0x09000404,
        [0x50510] = 0x0000001A, [0x50514] = 0x0003030C, [0x50518] = 0x00000012, [0x50530] = 0x00002490, [0x50560] = 0x00C00138,
    };

    /// <summary>Same register set on the given UMC channels; any other address reads 0 (channel without DIMMs).</summary>
    internal sealed class FakeSmn(Dictionary<uint, uint> umc, params int[] channels) : ISmnReader
    {
        public Dictionary<(int Channel, uint Reg), uint> Overrides { get; } = [];
        public int Reads { get; private set; }

        public uint Read(uint address)
        {
            Reads++;
            int ch = (int)(address >> 20);
            uint reg = address & 0xFFFFF;
            if (Overrides.TryGetValue((ch, reg), out var o)) return o;
            return channels.Contains(ch) && umc.TryGetValue(reg, out var v) ? v : 0;
        }
    }

    [Fact]
    public void Phoenix_ddr5_matches_aida64()
    {
        var r = AmdUmcTimings.ReadDdr5(new FakeSmn(PhoenixUmc(), 0, 1, 2, 3), 5600);
        Assert.Equal("ok", r.Status);
        Assert.Null(r.Detail);
        Assert.Equal([0, 1, 2, 3], r.Channels);
        Assert.Equal(5600, r.DataRateMts);
        var t = r.Timings;
        Assert.Equal((46, 45, 45, 90), (t.CasLatency.Value, t.Trcd.Value, t.Trp.Value, t.Tras.Value));
        Assert.Equal("1T", t.CommandRate.Value);
        Assert.Equal(45, t.TrcdWr.Value);
        Assert.Equal(135, t.Trc.Value);
        Assert.Equal(447, t.Trfc.Value);        // FGR = 1 → tRFC2; 447 cycles at 2800 MHz = 160 ns
        Assert.Equal((8, 14, 32), (t.TrrdS.Value, t.TrrdL.Value, t.Tfaw.Value));
        Assert.Equal((84, 44, 21, 10892), (t.Twr.Value, t.Tcwl.Value, t.Trtp.Value, t.Trefi.Value));
        Assert.True(t.GearDown.Value);
        Assert.Equal(Confidence.Exact, t.CasLatency.Confidence);
        Assert.Contains("UMC0", t.CasLatency.Source);
        Assert.Equal("not_decoded", t.ControllerRatio.Reason);
    }

    [Fact]
    public void Valid_pstate_register_selects_that_set()
    {
        var smn = new FakeSmn(PhoenixUmc(), 0, 1);
        smn.Overrides[(0, 0x50D6C)] = 1;
        smn.Overrides[(0, 0x50304)] = 0x2D2D5A30; // P1 with CL 48
        smn.Overrides[(1, 0x50304)] = 0x2D2D5A30;
        Assert.Equal(48, AmdUmcTimings.ReadDdr5(smn, 5600).Timings.CasLatency.Value);

        // A P-state whose set is not a plausible DDR5 rate (P2 = 2000 MT/s, low-power) is ignored: first matching set.
        smn.Overrides[(0, 0x50D6C)] = 2;
        var r = AmdUmcTimings.ReadDdr5(smn, 5600);
        Assert.Equal(("ok", 5600, 46), (r.Status, r.DataRateMts, r.Timings.CasLatency.Value));
    }

    [Fact]
    public void Nothing_matches_smbios_speed()
    {
        var r = AmdUmcTimings.ReadDdr5(new FakeSmn(PhoenixUmc(), 0), 6000);
        Assert.Equal("inconsistent", r.Status);
        Assert.Equal(F.Reasons.DriverRequired, r.Timings.CasLatency.Reason); // nothing guessed
    }

    [Fact]
    public void No_channel_in_use_or_garbage_registers()
    {
        Assert.Equal("inconsistent", AmdUmcTimings.ReadDdr5(new FakeSmn(PhoenixUmc()), 5600).Status);

        var allOnes = PhoenixUmc().ToDictionary(kv => kv.Key, kv => kv.Key is 0x50000 or 0x50DF0 ? kv.Value : 0xFFFFFFFF);
        Assert.Equal("inconsistent", AmdUmcTimings.ReadDdr5(new FakeSmn(allOnes, 0), 5600).Status);
    }

    [Fact]
    public void Channel_without_dimm_or_disabled_is_skipped()
    {
        var smn = new FakeSmn(PhoenixUmc(), 0, 1, 2);
        smn.Overrides[(1, 0x50DF0)] = 0x000300E8 | (1u << 19); // disabled
        smn.Overrides[(2, 0x50000)] = 0;                        // no DIMM
        Assert.Equal([0], AmdUmcTimings.ReadDdr5(smn, 5600).Channels);
    }

    [Fact]
    public void Differing_channels_are_reported_not_averaged()
    {
        var smn = new FakeSmn(PhoenixUmc(), 0, 1);
        smn.Overrides[(1, 0x50204)] = 0x2D2D5A30; // CL 48 on UMC1
        var r = AmdUmcTimings.ReadDdr5(smn, 5600);
        Assert.Equal("ok", r.Status);
        Assert.Equal(46, r.Timings.CasLatency.Value);          // first channel
        Assert.Equal("channels_differ", r.Timings.CasLatency.Note);
        Assert.Contains("UMC1", r.Detail);
    }

    [Fact]
    public void Result_round_trips_through_json()
    {
        var r = AmdUmcTimings.ReadDdr5(new FakeSmn(PhoenixUmc(), 0, 1, 2, 3), 5600);
        var json = ReportJson.Serialize(r);
        Assert.Contains("\"kind\": \"memory_timings\"", json);
        var back = ReportJson.DeserializeMemoryTimings(json)!;
        Assert.Equal(46, back.Timings.CasLatency.Value);
        Assert.Equal("1T", back.Timings.CommandRate.Value);
    }

    [Theory]
    [InlineData(0x2D2D5A2Eu, 5, 0, 46u)]
    [InlineData(0x2D2D5A2Eu, 14, 8, 90u)]
    [InlineData(0xFFFFFFFFu, 31, 0, 0xFFFFFFFFu)]
    [InlineData(0x80000000u, 31, 31, 1u)]
    public void Bit_slices_are_inclusive(uint v, int hi, int lo, uint expected) =>
        Assert.Equal(expected, AmdUmcTimings.Bits(v, hi, lo));
}

public class MemoryTimingsHelperTests
{
    [Theory]
    [InlineData(@"C:\Windows\System32\evil.json")]
    [InlineData("timings-x.txt")]
    [InlineData("other.json")]
    public void Elevated_helper_writes_only_into_the_agent_temp_folder(string name)
    {
        var path = Path.IsPathRooted(name) ? name : Path.Combine(UI.MemoryTimingsService.ResultFolder, name);
        Assert.Equal(2, UI.MemoryTimingsService.RunHelper(path));
        Assert.False(File.Exists(path) && !Path.IsPathRooted(name));
    }
}
