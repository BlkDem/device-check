using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Core.Sources;

namespace DeviceCheck.Agent.Core.Normalization;

/// <summary>
/// Current DRAM timings from the AMD Unified Memory Controller (UMC) of Zen 4 with DDR5 (Raphael, Phoenix, Genoa).
/// Register layout as documented by the community (ZenStates-Core / ZenTimings); only reads.
/// <list type="bullet">
/// <item>Channel i lives at SMN base i × 0x100000; a channel is in use when 0x50DF0 bit 19 is clear and a DIMM is
/// present (0x50000 or 0x50008 bit 0).</item>
/// <item>Timing registers 0x50200–0x502DF exist once per memory P-state (stride 0x100). The active P-state is
/// 0x50D6C bits 2:0 where that register is readable; on Phoenix it reads all-ones, so the set whose clock ratio gives
/// the SMBIOS data rate is used (lowest P-state first).</item>
/// <item>The clock ratio (0x50200 bits 15:0, MEMCLK = ratio / 100 × 100 MHz) must give the data rate SMBIOS
/// reports; otherwise the values are not trusted.</item>
/// </list>
/// </summary>
public static class AmdUmcTimings
{
    public const string ControllerName = "AMD Zen 4 UMC (DDR5)";
    private const int MaxChannels = 12;
    private const uint TrfcUnused = 0x00C00138;

    public static bool IsInUse(ISmnReader smn, int channel)
    {
        uint b = (uint)channel << 20;
        bool enabled = Bits(smn.Read(b | 0x50DF0), 19, 19) == 0;
        bool dimm = Bits(smn.Read(b | 0x50000), 0, 0) == 1 || Bits(smn.Read(b | 0x50008), 0, 0) == 1;
        return enabled && dimm;
    }

    /// <param name="expectedMts">Configured data rate from SMBIOS, used to verify the register set.</param>
    public static MemoryTimingsResult ReadDdr5(ISmnReader smn, int? expectedMts)
    {
        var result = new MemoryTimingsResult { Controller = ControllerName };
        for (int ch = 0; ch < MaxChannels; ch++)
            if (IsInUse(smn, ch)) result.Channels.Add(ch);
        if (result.Channels.Count == 0)
            return Fail(result, "inconsistent", "no UMC channel in use");

        uint? pstate = ActivePState(smn, result.Channels[0], expectedMts);
        if (pstate is null) return Fail(result, "inconsistent", $"no register set matches {expectedMts} MT/s");
        var first = Channel(smn, result.Channels[0], pstate.Value);
        if (first is null) return Fail(result, "inconsistent", "registers out of range");
        var (regs, mts) = first.Value;
        result.DataRateMts = mts;
        if (expectedMts is > 0 && !Matches(mts, expectedMts.Value))
            return Fail(result, "inconsistent", $"controller clock gives {mts} MT/s, SMBIOS reports {expectedMts}");

        // Channels normally share one configuration; report a mismatch rather than averaging.
        foreach (var ch in result.Channels.Skip(1))
        {
            var other = Channel(smn, ch, pstate.Value);
            if (other is null || !other.Value.Regs.Equals(regs))
            {
                result.Detail = $"UMC{ch} differs from UMC{result.Channels[0]}";
                break;
            }
        }

        string src = $"UMC{result.Channels[0]} registers (SMN, PawnIO)";
        string? note = result.Detail is null ? null : "channels_differ";
        Field<int?> I(uint v) => F.Exact<int?>((int)v, src, note);
        var t = result.Timings;
        t.CasLatency = I(regs.Cl);
        t.Trcd = I(regs.RcdRd);
        t.TrcdWr = I(regs.RcdWr);
        t.Trp = I(regs.Rp);
        t.Tras = I(regs.Ras);
        t.Trc = I(regs.Rc);
        t.Trfc = regs.Rfc > 0 ? I(regs.Rfc) : F.Unavailable<int?>(src, F.Reasons.NotReported);
        t.TrrdS = I(regs.RrdS);
        t.TrrdL = I(regs.RrdL);
        t.Tfaw = I(regs.Faw);
        t.Twr = I(regs.Wr);
        t.Tcwl = I(regs.Cwl);
        t.Trtp = I(regs.Rtp);
        t.Trefi = I(regs.Refi);
        t.CommandRate = F.Exact<string?>(regs.Cmd2T ? "2T" : "1T", src, note);
        t.GearDown = F.Exact<bool?>(regs.GearDown, src, note);
        t.ControllerRatio = F.Unavailable<string?>(src, "not_decoded");
        result.Status = "ok";
        return result;
    }

    public readonly record struct Ddr5Registers(
        uint Cl, uint RcdRd, uint RcdWr, uint Rp, uint Ras, uint Rc, uint Rfc, uint RrdS, uint RrdL, uint Faw,
        uint Wr, uint Cwl, uint Rtp, uint Refi, bool Cmd2T, bool GearDown);

    private static bool Matches(int mts, int expected) => Math.Abs(mts - expected) <= expected / 50;

    /// <summary>
    /// Memory P-state in use: the debug register when it holds a valid value whose set is plausible (and matches
    /// SMBIOS), else the lowest P-state whose set matches the SMBIOS data rate, else P0 when SMBIOS gave nothing.
    /// </summary>
    private static uint? ActivePState(ISmnReader smn, int channel, int? expectedMts)
    {
        uint b = (uint)channel << 20;
        uint reg = smn.Read(b | 0x50D6C);
        bool Ok(uint p) => Channel(smn, channel, p) is { } c && (expectedMts is not > 0 || Matches(c.Mts, expectedMts.Value));
        if (reg != uint.MaxValue && Bits(reg, 2, 0) is var p and <= 3 && Ok(p)) return p;
        for (uint i = 0; i < 4; i++) if (Ok(i)) return i;
        return null;
    }

    private static (Ddr5Registers Regs, int Mts)? Channel(ISmnReader smn, int channel, uint pstate)
    {
        uint b = (uint)channel << 20;
        uint R(uint reg) => smn.Read(b | (reg is >= 0x50200 and <= 0x502DF ? reg + 0x100 * pstate : reg));

        uint r200 = R(0x50200), r204 = R(0x50204), r208 = R(0x50208), r20c = R(0x5020C);
        uint r210 = R(0x50210), r214 = R(0x50214), r218 = R(0x50218), r230 = R(0x50230);
        uint ratio = Bits(r200, 15, 0);                       // MEMCLK = ratio / 100 × 100 MHz
        int mts = (int)Math.Round(ratio * 2.0);               // DDR: 2 transfers per MEMCLK

        // Refresh: fine-granularity mode picks tRFC1 or tRFC2; the 4 per-chip-select registers hold the same value,
        // unused ones keep the reset value.
        uint fgr = Bits(smn.Read(b | 0x5012C), 18, 16);
        uint rfc = 0;
        for (uint cs = 0; cs < 4 && rfc == 0; cs++)
        {
            uint v = R(0x50260 + 4 * cs);
            if (v is 0 or TrfcUnused) continue;
            rfc = fgr == 1 ? Bits(v, 31, 16) : Bits(v, 15, 0);
        }

        var regs = new Ddr5Registers(
            Cl: Bits(r204, 5, 0), RcdRd: Bits(r204, 21, 16), RcdWr: Bits(r204, 29, 24), Ras: Bits(r204, 14, 8),
            Rp: Bits(r208, 21, 16), Rc: Bits(r208, 7, 0),
            Rfc: rfc,
            RrdS: Bits(r20c, 4, 0), RrdL: Bits(r20c, 12, 8), Rtp: Bits(r20c, 28, 24),
            Faw: Bits(r210, 7, 0), Cwl: Bits(r214, 5, 0), Wr: Bits(r218, 7, 0), Refi: Bits(r230, 15, 0),
            Cmd2T: Bits(r200, 17, 17) == 1, GearDown: Bits(r200, 18, 18) == 1);

        // Plausibility: an unpopulated, powered-down or misread controller returns zeros or all-ones.
        bool plausible = regs.Cl is >= 10 and <= 80 && regs.RcdRd is >= 10 and <= 80 && regs.Rp is >= 10 and <= 80
                         && regs.Ras >= regs.RcdRd && regs.Rc >= regs.Ras && mts is >= 3200 and <= 12000;
        return plausible ? (regs, mts) : null;
    }

    private static MemoryTimingsResult Fail(MemoryTimingsResult r, string status, string detail)
    {
        r.Status = status;
        r.Detail = detail;
        return r;
    }

    /// <summary>Bits hi..lo inclusive.</summary>
    public static uint Bits(uint v, int hi, int lo) => (v >> lo) & (hi - lo >= 31 ? uint.MaxValue : (1u << (hi - lo + 1)) - 1);
}
