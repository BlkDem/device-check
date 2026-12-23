using System.Globalization;
using System.Reflection;
using DeviceCheck.Agent.Benchmarks.Cpu;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Monitoring.Sensors;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.Cli;

/// <summary><c>cpu-test</c>: CPU benchmark (scores) or stress test with result checking, in this console.</summary>
internal static class CpuTestCommand
{
    private const string Usage = """
        CPU benchmark (about 30 s: all threads, then one thread) or stress test. Every result is checked against a
        reference computed on two cores: a mismatch is a computation error (unstable CPU, overclock, cooling, power).

        Usage: DeviceCheck.Agent.Cli cpu-test [--stress] [--load render|heat|cycle] [--seconds <n>] [--threads <n>]
                                              [--json] [--png <file>]
          --stress           Stress test instead of the benchmark (until Ctrl+C or --seconds)
          --load <kind>      render: the benchmark scene on all threads (default); heat: AVX-512/AVX2 FMA, the most
                             heat; cycle: one core at a time at full boost (finds the core that fails)
          --seconds <n>      Stress duration
          --threads <n>      Worker threads (default: all logical processors)
          --json             Print the CpuTestReport JSON at the end
          --png <file>       Save the rendered picture
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        string mode = CpuTestModes.Benchmark, load = CpuTestLoads.Render;
        int? seconds = null, threads = null;
        bool json = false;
        string? png = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stress": mode = CpuTestModes.Stress; break;
                case "--load" when i + 1 < args.Length && CpuTestLoads.All.Contains(args[i + 1]): load = args[++i]; break;
                case "--seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], out var s) && s > 0: seconds = s; i++; break;
                case "--threads" when i + 1 < args.Length && int.TryParse(args[i + 1], out var t) && t > 0: threads = t; i++; break;
                case "--json": json = true; break;
                case "--png" when i + 1 < args.Length: png = args[++i]; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                default: Console.Error.WriteLine($"Unknown option: {args[i]}\n\n{Usage}"); return 2;
            }
        }
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
        var test = new CpuTest(new CpuTestOptions
        {
            AgentVersion = version, Mode = mode, Load = load, Threads = threads,
            Duration = seconds is int sec ? TimeSpan.FromSeconds(sec) : null,
            CpuModel = new ProcessorSource().GetCpuid()?.Brand?.Trim(),
        }, new WindowsCpuTopology());

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; test.Stop(CpuTestStopReasons.User); };
        using var power = new LocalCpuPowerProvider();
        using var hub = new SensorHub(() => new CpuSensorSource(), () => new GpuSensorSource(), power);
        var log = json ? Console.Error : Console.Out;
        log.WriteLine($"Device Check Agent {version} — CPU {mode}{(mode == CpuTestModes.Stress ? $" ({load})" : "")}, {test.Snapshot().Threads} threads, {HeatKernel.InstructionSet}");

        var run = test.RunAsync(cts.Token);
        while (!run.IsCompleted)
        {
            await Task.WhenAny(run, Task.Delay(1000));
            var s = hub.Sample();
            test.AddSample(new CpuTestSample((long)test.Elapsed.TotalMilliseconds, s.Cpu.ClockMhz.Value, s.Cpu.MaxClockMhz.Value,
                s.Cpu.LoadPercent.Value, s.Cpu.TemperatureC.Value, s.Cpu.PackagePowerW.Value));
            var r = test.Snapshot(int.MaxValue);
            log.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {r.ElapsedMs / 1000.0,6:0.0}s {r.Phase,-13} {(r.Progress is double p ? $"{p * 100,3:0}%" : "   ")}  load {s.Cpu.LoadPercent.Value,5:0.#}%  clock {s.Cpu.ClockMhz.Value} MHz (max {s.Cpu.MaxClockMhz.Value})  {(s.Cpu.TemperatureC.Value is double tc ? $"{tc:0.0} °C " : "")}{(s.Cpu.PackagePowerW.Value is double w ? $"{w:0.0} W " : "")}errors {r.Errors}{(r.Stress?.ActiveCore is int c ? $"  core {c}" : "")}"));
        }
        var result = await run;
        if (png is not null) await File.WriteAllBytesAsync(png, PngWriter.Encode(test.Scene.Width, test.Scene.Height, test.Frame));
        if (json) Console.WriteLine(ReportJson.Serialize(result));
        else
        {
            Console.WriteLine($"\n{result.State}{(result.StopReason is { } why ? $" ({why})" : "")} after {result.ElapsedMs / 1000.0:0.0} s, errors: {result.Errors}{(result.Error is { } e ? $", {e}" : "")}");
            if (result.Benchmark is { } b)
                Console.WriteLine($"Single thread: {b.SingleThreadScore} pts ({b.SingleThreadSamplesPerSec:0} samples/s)\nAll threads:   {b.MultiThreadScore} pts ({b.MultiThreadSamplesPerSec:0} samples/s), scaling ×{b.Scaling}");
            if (result.Stress is { } st) Console.WriteLine($"Verified units: {st.Units}");
            foreach (var w in result.Workers.Where(w => w.Errors > 0)) Console.WriteLine($"  errors on cpu {w.Cpu} (core {w.Core}): {w.Errors}");
            var sm = result.Summary;
            Console.WriteLine($"Clock avg {sm.AvgClockMhz} / min {sm.MinClockMhz} / max {sm.MaxClockMhz} MHz, drop {sm.ClockDropPercent?.ToString() ?? "—"} %, max temp {sm.MaxTemperatureC?.ToString() ?? "—"} °C, power avg {sm.AvgPowerW?.ToString() ?? "—"} W");
        }
        return result.Errors > 0 ? 1 : result.State == CpuTestStates.Failed ? 3 : 0;
    }
}
