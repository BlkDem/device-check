using System.Globalization;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.Cli;

/// <summary><c>memory-timings</c>: current DRAM timings from the memory controller (PawnIO, run as administrator).</summary>
internal static class MemoryTimingsCommand
{
    private const string Usage = """
        Current memory timings, read from the memory controller registers through the PawnIO driver.
        Read-only. Needs "Run as administrator" and PawnIO (winget install namazso.PawnIO).
        Supported: AMD Zen 4 with DDR5.

        Usage: DeviceCheck.Agent.Cli memory-timings [--json] [--out <file>]
        """;

    public static int Run(string[] args)
    {
        bool json = false;
        string? outPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json": json = true; break;
                case "--dump": return Dump(outPath);
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                default: Console.Error.WriteLine($"Unknown option: {args[i]}\n\n{Usage}"); return 2;
            }
        }

        var r = MemoryTimingsReader.ReadThisMachine();
        var text = ReportJson.Serialize(r);
        if (outPath is not null) File.WriteAllText(outPath, text, new System.Text.UTF8Encoding(false));
        if (json) Console.WriteLine(text);
        else Print(r);
        return r.Status == "ok" ? 0 : 1;
    }

    /// <summary>Raw UMC0 registers (all memory P-states): for diagnosing a new platform.</summary>
    private static int Dump(string? outPath)
    {
        var lines = new List<string>();
        using (var smn = PawnIoSmnReader.Open())
        {
            foreach (var reg in new uint[] { 0x50000, 0x50008, 0x50100, 0x5012C, 0x50D6C, 0x50DF0 })
                lines.Add($"UMC0 0x{reg:X5} = 0x{smn.Read(reg):X8}");
            for (uint p = 0; p < 4; p++)
                foreach (var reg in new uint[] { 0x50200, 0x50204, 0x50208, 0x5020C, 0x50210, 0x50214, 0x50218, 0x50230, 0x50260 })
                    lines.Add($"UMC0 P{p} 0x{reg + 0x100 * p:X5} = 0x{smn.Read(reg + 0x100 * p):X8}");
        }
        if (outPath is not null) File.WriteAllLines(outPath, lines);
        foreach (var l in lines) Console.WriteLine(l);
        return 0;
    }

    private static void Print(MemoryTimingsResult r)
    {
        static string V<T>(Field<T> f) => f.HasValue ? Convert.ToString(f.Value, CultureInfo.InvariantCulture) ?? "" : "—";
        Console.WriteLine($"Status      {r.Status}{(r.Detail is null ? "" : $"  ({r.Detail})")}");
        if (r.Status != "ok") return;
        var t = r.Timings;
        Console.WriteLine($"Controller  {r.Controller}, channels {string.Join(",", r.Channels)}, {r.DataRateMts} MT/s");
        Console.WriteLine($"Primary     {V(t.CasLatency)}-{V(t.Trcd)}-{V(t.Trp)}-{V(t.Tras)} {V(t.CommandRate)}   (tRCD write {V(t.TrcdWr)})");
        Console.WriteLine($"Secondary   tRC {V(t.Trc)}  tRFC {V(t.Trfc)}  tRRD_S {V(t.TrrdS)}  tRRD_L {V(t.TrrdL)}  tFAW {V(t.Tfaw)}  tWR {V(t.Twr)}  tCWL {V(t.Tcwl)}  tRTP {V(t.Trtp)}  tREFI {V(t.Trefi)}  GDM {V(t.GearDown)}");
    }
}
