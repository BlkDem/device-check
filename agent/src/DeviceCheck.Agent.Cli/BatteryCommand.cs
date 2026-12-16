using System.Globalization;
using System.Reflection;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Monitoring.Battery;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.Cli;

/// <summary><c>battery</c>: battery wear and state — console summary and BatteryHealthReport JSON.</summary>
internal static class BatteryCommand
{
    private const string Usage = """
        Battery health (read-only, no administrator rights needed).

        Usage: DeviceCheck.Agent.Cli battery [--json]
          --json   Print the BatteryHealthReport JSON instead of the summary
        """;

    public static int Run(string[] args)
    {
        bool json = false;
        foreach (var a in args)
        {
            switch (a)
            {
                case "--json": json = true; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                default: Console.Error.WriteLine($"Unknown option: {a}\n\n{Usage}"); return 2;
            }
        }
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
        var report = new BatteryHealthMonitor(new BatterySource(), version).Sample();
        if (json)
        {
            Console.WriteLine(ReportJson.Serialize(report));
            return 0;
        }

        static string V<T>(Field<T> f, string unit = "") =>
            f.HasValue ? Convert.ToString(f.Value, CultureInfo.InvariantCulture) + unit : $"— ({f.Reason})";
        var bs = report.BatteryHealth.Batteries;
        Console.WriteLine(bs.Count == 0 ? "No battery." : $"{bs.Count} battery(ies)");
        foreach (var b in bs)
        {
            Console.WriteLine($"\n{V(b.Name)}  {V(b.Manufacturer)}  {V(b.Chemistry)}  id {b.Id}");
            Console.WriteLine($"  Status          {V(b.Health.Status)}");
            Console.WriteLine($"  Design          {V(b.DesignCapacityMwh, " mWh")}");
            Console.WriteLine($"  Full charge     {V(b.FullChargeCapacityMwh, " mWh")}  ({V(b.CapacityPercent, "%")} of design, wear {V(b.WearPercent, "%")})");
            Console.WriteLine($"  Cycles          {V(b.CycleCount)}");
            Console.WriteLine($"  Now             {V(b.ChargePercent, "%")}  {V(b.RemainingCapacityMwh, " mWh")}  {V(b.PowerState)}  rate {V(b.RateMw, " mW")}  {V(b.VoltageMv, " mV")}");
        }
        StorageCommand.PrintAlerts(report.BatteryHealth.Alerts);
        foreach (var c in report.Diagnostics.Collectors.Where(c => c.Errors.Count > 0))
            foreach (var e in c.Errors) Console.WriteLine($"error: {e}");
        if (report.Limitations.Count > 0) Console.WriteLine("Limitations: " + string.Join(", ", report.Limitations.Select(l => $"{l.Section}:{l.Code}")));
        return report.Diagnostics.Collectors.Any(c => c.Status == "failed") ? 1 : 0;
    }
}
