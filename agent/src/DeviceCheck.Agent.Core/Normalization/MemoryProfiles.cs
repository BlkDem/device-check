using System.Text.RegularExpressions;
using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Core.Normalization;

/// <summary>Rated speed and timings encoded in a module part number. Always the kit's rating, never the current setting.</summary>
public sealed record PartNumberRating(int SpeedMts, string? Timings, string Decoder);

/// <summary>Inputs for profile inference, one per populated module.</summary>
public sealed record ProfileInput(string? MemoryType, int? ConfiguredMts, int? RatedMts, int? ConfiguredMv, int? PartSpeedMts);

/// <summary>
/// Memory operating profile without SPD access.
/// <list type="bullet">
/// <item>Above the JEDEC voltage, above the highest JEDEC speed bin, or above the module's rated speed → "xmp_expo"
/// (XMP, EXPO or manual tuning: which SPD profile it is cannot be told without reading SPD).</item>
/// <item>JEDEC voltage and speed within JEDEC bins → "jedec". An XMP profile that keeps the JEDEC voltage is indistinguishable.</item>
/// <item>No configured voltage and nothing above the limits → unavailable (voltage_not_reported).</item>
/// </list>
/// </summary>
public static partial class MemoryProfiles
{
    public const string Jedec = "jedec";
    public const string XmpExpo = "xmp_expo";

    /// <summary>JEDEC nominal VDD, mV. DDR3L (1.35 V) is also JEDEC: anything up to 1.5 V counts as nominal for DDR3.</summary>
    public static int? NominalVoltageMv(string? type) => type switch
    {
        "DDR3" => 1500,
        "DDR4" => 1200,
        "DDR5" => 1100,
        _ => null,
    };

    /// <summary>Highest JEDEC speed bin, MT/s (DDR5 per JESD79-5C).</summary>
    public static int? JedecMaxMts(string? type) => type switch
    {
        "DDR3" => 2133,
        "DDR4" => 3200,
        "DDR5" => 8800,
        _ => null,
    };

    private const int VoltageToleranceMv = 25;

    public static Field<string?> Infer(IReadOnlyList<ProfileInput> modules, string source)
    {
        if (modules.Count == 0) return F.Unavailable<string?>(source, F.Reasons.NotReported);

        var verdicts = modules.Select(One).ToList();
        int xmp = verdicts.FindIndex(v => v.Value == XmpExpo);
        if (xmp >= 0) return F.Detected<string?>(XmpExpo, source, verdicts[xmp].Code);
        if (verdicts.All(v => v.Value == Jedec))
        {
            var code = verdicts.Any(v => v.Code == "jedec_below_rated") ? "jedec_below_rated" : verdicts[0].Code;
            return F.Detected<string?>(Jedec, source, code);
        }
        return F.Unavailable<string?>(source, verdicts.First(v => v.Value is null).Code);
    }

    private static (string? Value, string Code) One(ProfileInput m)
    {
        if (m.MemoryType is null) return (null, F.Reasons.NotReported);
        if (MemoryTypes.IsLowPower(m.MemoryType)) return (Jedec, "lpddr_no_oc_profiles");
        var nominal = NominalVoltageMv(m.MemoryType);
        var max = JedecMaxMts(m.MemoryType);
        if (nominal is null || max is null) return (null, F.Reasons.NoReliableSource);

        if (m.ConfiguredMts > max) return (XmpExpo, "speed_above_jedec");
        if (m.ConfiguredMv > nominal + VoltageToleranceMv) return (XmpExpo, "voltage_above_jedec");
        if (m.ConfiguredMts is > 0 && m.RatedMts is > 0 && m.ConfiguredMts > m.RatedMts) return (XmpExpo, "speed_above_rated");
        if (m.ConfiguredMv is null) return (null, "voltage_not_reported");

        bool below = m.ConfiguredMts is > 0 && (m.RatedMts > m.ConfiguredMts || m.PartSpeedMts > m.ConfiguredMts);
        return (Jedec, below ? "jedec_below_rated" : "jedec_voltage_and_speed");
    }

    /// <summary>Peak theoretical bandwidth in decimal bytes per second: MT/s × bus width / 8.</summary>
    public static long? TheoreticalBandwidth(int? speedMts, int? busWidthBits) =>
        speedMts is > 0 && busWidthBits is > 0 ? speedMts.Value * 1_000_000L * busWidthBits.Value / 8 : null;

    // ------------------------------------------------------------ part numbers

    /// <summary>
    /// Decodes vendor part numbers that encode speed (and CAS latency, sometimes tRCD/tRP) by a published scheme.
    /// Unknown formats return null: nothing is guessed from similar-looking strings.
    /// </summary>
    public static PartNumberRating? DecodePartNumber(string? partNumber)
    {
        if (string.IsNullOrWhiteSpace(partNumber)) return null;
        var p = partNumber.Trim().ToUpperInvariant();
        Match m;

        // Corsair: CMK32GX5M2B5600C36, CMSX16GX4M1A2666C18
        if ((m = CorsairRx().Match(p)).Success) return Make(Int(m, 1), Cl(m, 2), "corsair");
        // G.Skill DDR5: F5-6000J3038F16GX2 → CL30, tRCD 38 (tRP = tRCD on these kits, but it is not encoded)
        if ((m = GskillDdr5Rx().Match(p)).Success) return Make(Int(m, 1), $"CL{Int(m, 2)}-{Int(m, 3)}", "gskill");
        // G.Skill DDR3/DDR4: F4-3200C16D-16GVK
        if ((m = GskillRx().Match(p)).Success) return Make(Int(m, 1), Cl(m, 2), "gskill");
        // Kingston FURY / HyperX: KF556C40BBK2-32, KF548S38IB-16, HX432C16FB3/8
        if ((m = KingstonFuryRx().Match(p)).Success) return Make(TwoDigitSpeed(Int(m, 1)), Cl(m, 2), "kingston");
        // Kingston ValueRAM: KVR56S46BS8-16, KVR32S22S8/16, KVR16N11/8
        if ((m = KingstonValueRx().Match(p)).Success) return Make(TwoDigitSpeed(Int(m, 1)), Cl(m, 2), "kingston");
        // Crucial / Crucial Pro / Ballistix: CT32G56C46S5, CP2K16G56C46U5, BL2K16G36C16U4B
        if ((m = CrucialRx().Match(p)).Success) return Make(TwoDigitSpeed(Int(m, 1)), Cl(m, 2), "crucial");
        // ADATA XPG DDR5: AX5U6000C3016G-DCLARBK
        if ((m = AdataRx().Match(p)).Success) return Make(Int(m, 1), Cl(m, 2), "adata");
        // TeamGroup: FF3D532G6000HC38ABK, TLZGD432G3200HC16FDC01
        if ((m = TeamRx().Match(p)).Success) return Make(Int(m, 1), Cl(m, 2), "teamgroup");
        // Samsung OEM: M425R2GA3BB0-CWMOD, M471A1K43DB1-CWE (speed + JEDEC bin code after "-C")
        if ((m = SamsungRx().Match(p)).Success && SamsungCodes.TryGetValue((m.Groups[1].Value, m.Groups[2].Value), out var s))
            return Make(s.Speed, s.Timings, "samsung");
        // SK hynix DDR4 OEM: HMA82GS6CJR8N-XN
        if ((m = HynixRx().Match(p)).Success && HynixCodes.TryGetValue(m.Groups[1].Value, out var h))
            return Make(h.Speed, h.Timings, "skhynix");
        // Micron DDR4 OEM: MTA8ATF1G64HZ-3G2J1 (speed only)
        if ((m = MicronRx().Match(p)).Success && MicronSpeeds.TryGetValue(m.Groups[1].Value, out var ms))
            return Make(ms, null, "micron");
        return null;
    }

    private static PartNumberRating? Make(int speed, string? timings, string decoder) =>
        speed is >= 800 and <= 12000 ? new PartNumberRating(speed, timings, decoder) : null;

    private static int Int(Match m, int g) => int.Parse(m.Groups[g].Value, System.Globalization.CultureInfo.InvariantCulture);
    private static string Cl(Match m, int g) => $"CL{Int(m, g)}";

    /// <summary>Two-digit speed codes: 56 → 5600, 26 → 2666, 29 → 2933, 21 → 2133.</summary>
    private static int TwoDigitSpeed(int n) => n switch
    {
        10 => 1066,
        13 => 1333,
        18 => 1866,
        21 => 2133,
        26 => 2666,
        29 => 2933,
        _ => n * 100,
    };

    // (type letter after the module code: A = DDR4, R = DDR5; speed/bin code) → rating
    private static readonly Dictionary<(string, string), (int Speed, string Timings)> SamsungCodes = new()
    {
        [("A", "RC")] = (2400, "CL17-17-17"),
        [("A", "TD")] = (2666, "CL19-19-19"),
        [("A", "VF")] = (2933, "CL21-21-21"),
        [("A", "WE")] = (3200, "CL22-22-22"),
        [("R", "QK")] = (4800, "CL40-39-39"),
        [("R", "WM")] = (5600, "CL46-45-45"),
    };

    private static readonly Dictionary<string, (int Speed, string Timings)> HynixCodes = new()
    {
        ["VK"] = (2666, "CL19-19-19"),
        ["XN"] = (3200, "CL22-22-22"),
    };

    private static readonly Dictionary<string, int> MicronSpeeds = new()
    {
        ["2G1"] = 2133, ["2G4"] = 2400, ["2G6"] = 2666, ["2G9"] = 2933, ["3G2"] = 3200,
    };

    [GeneratedRegex(@"^CM\w*?X[345]M\d[A-Z](\d{4})C(\d{2})")]
    private static partial Regex CorsairRx();

    [GeneratedRegex(@"^F5-(\d{4})[A-Z](\d{2})(\d{2})")]
    private static partial Regex GskillDdr5Rx();

    [GeneratedRegex(@"^F[34]-(\d{4})C(\d{2})")]
    private static partial Regex GskillRx();

    [GeneratedRegex(@"^(?:KF|HX)[345](\d{2})[CS](\d{2})")]
    private static partial Regex KingstonFuryRx();

    [GeneratedRegex(@"^KVR(\d{2})[A-Z](\d{2})")]
    private static partial Regex KingstonValueRx();

    [GeneratedRegex(@"^(?:CT|CP|BL)(?:\d+K)?\d+G(\d{2})C(\d{2})[A-Z]")]
    private static partial Regex CrucialRx();

    [GeneratedRegex(@"^AX5U(\d{4})C(\d{2})")]
    private static partial Regex AdataRx();

    [GeneratedRegex(@"^(?:FF|TL|TF|CT|TE|TD|UD)\w*?\d+G(\d{4})HC(\d{2})")]
    private static partial Regex TeamRx();

    [GeneratedRegex(@"^M[34]\d{2}([AR])\w+-C([A-Z]{2})")]
    private static partial Regex SamsungRx();

    [GeneratedRegex(@"^HMA\w+-([A-Z]{2})")]
    private static partial Regex HynixRx();

    [GeneratedRegex(@"^MTA\w+-(\dG\d)")]
    private static partial Regex MicronRx();
}
