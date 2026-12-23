using System.Globalization;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Monitoring.Sensors;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.Cli;

/// <summary><c>sensors</c>: live CPU and GPU readings (load, clocks, temperature…), once or every second.</summary>
internal static class SensorsCommand
{
    private const string Usage = """
        Live sensors: CPU load and effective clock, GPU load, temperature, clocks, fan and memory use.
        CPU temperature and package power (AMD Zen, PawnIO driver) are read only when run as administrator.

        Usage: DeviceCheck.Agent.Cli sensors [--json] [--watch]
          --json    Print the SensorsSnapshot JSON instead of the summary
          --watch   Repeat every second until Ctrl+C
        """;

    public static int Run(string[] args)
    {
        bool json = false, watch = false;
        foreach (var a in args)
        {
            switch (a)
            {
                case "--json": json = true; break;
                case "--watch": watch = true; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                default: Console.Error.WriteLine($"Unknown option: {a}\n\n{Usage}"); return 2;
            }
        }
        using var power = new LocalCpuPowerProvider();
        using var hub = new SensorHub(() => new CpuSensorSource(), () => new GpuSensorSource(), power);
        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        do
        {
            var s = hub.Sample();
            if (json) Console.WriteLine(ReportJson.Serialize(s, indented: !watch));
            else Print(s);
        } while (watch && !stop.Wait(1000));
        return 0;
    }

    private static string V<T>(Field<T> f, string unit = "") =>
        f.HasValue ? Convert.ToString(f.Value, CultureInfo.InvariantCulture) + unit : $"— ({f.Reason})";

    private static void Print(SensorsSnapshot s)
    {
        var c = s.Cpu;
        Console.WriteLine($"{s.CollectedAt.ToLocalTime():HH:mm:ss}  CPU load {V(c.LoadPercent, "%")}  clock {V(c.ClockMhz, " MHz")} (max {V(c.MaxClockMhz, " MHz")}, base {V(c.BaseClockMhz, " MHz")})  temp {V(c.TemperatureC, " °C")}  power {V(c.PackagePowerW, " W")}");
        Console.WriteLine("          threads " + string.Join(" ", c.Threads.Select(t => $"{t.Index}:{t.LoadPercent:0}%/{t.ClockMhz}")));
        foreach (var g in s.Gpus)
            Console.WriteLine($"          GPU {V(g.Name)}  load {V(g.LoadPercent, "%")}  temp {V(g.TemperatureC, " °C")}  core {V(g.CoreClockMhz, " MHz")}/{V(g.CoreClockMaxMhz)}  mem {V(g.MemoryClockMhz, " MHz")}  {V(g.VoltageMv, " mV")}  power {V(g.PowerPercent, "%")}  fan {V(g.FanRpm, " rpm")}  vram {V(g.DedicatedUsedBytes)} shared {V(g.SharedUsedBytes)}");
    }
}
