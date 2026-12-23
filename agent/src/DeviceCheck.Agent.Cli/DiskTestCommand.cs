using System.Globalization;
using System.Reflection;
using DeviceCheck.Agent.Benchmarks.Disk;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Monitoring.Storage;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.Cli;

/// <summary><c>disk-test</c>: drive speed (CrystalDiskMark-style) or sustained write with verification, in this console.</summary>
internal static class DiskTestCommand
{
    private const string Usage = """
        Drive test on a file of its own on the chosen volume (deleted afterwards; nothing else on the drive is touched).

        Usage: DeviceCheck.Agent.Cli disk-test --volume <letter> [--size <MiB>] [--sustained <GB>] [--seconds <n>] [--json]
          --volume <letter>  Volume to test, e.g. C or D:
          --size <MiB>       Speed test file size, default 1024 (64–16384)
          --sustained <GB>   Instead of the speed test: write <GB> sequentially (SLC cache, heat), then read back and verify
          --seconds <n>      Measured time of each speed test, default 5
          --json             Print the DiskTestReport JSON at the end
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        char? letter = null;
        long size = 1L << 30, total = 0;
        int seconds = 5;
        bool json = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--volume" when i + 1 < args.Length && args[i + 1].TrimEnd(':', '\\') is { Length: 1 } v && char.IsAsciiLetter(v[0]): letter = char.ToUpperInvariant(v[0]); i++; break;
                case "--size" when i + 1 < args.Length && int.TryParse(args[i + 1], out var mb) && mb is >= 64 and <= 16384: size = (long)mb << 20; i++; break;
                case "--sustained" when i + 1 < args.Length && int.TryParse(args[i + 1], out var gb) && gb is >= 1 and <= 1000: total = gb * 1_000_000_000L; i++; break;
                case "--seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], out var s) && s is >= 1 and <= 60: seconds = s; i++; break;
                case "--json": json = true; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                default: Console.Error.WriteLine($"Unknown option: {args[i]}\n\n{Usage}"); return 2;
            }
        }
        if (letter is not char l) { Console.Error.WriteLine(Usage); return 2; }
        var drive = new DriveInfo($"{l}:\\");
        if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) { Console.Error.WriteLine($"{l}: is not a ready local drive."); return 2; }
        long need = total > 0 ? total * 2 : size + (1L << 30);
        if (drive.AvailableFreeSpace < need) { Console.Error.WriteLine($"Not enough free space on {l}: ({drive.AvailableFreeSpace / 1e9:0.0} GB free, {need / 1e9:0.0} GB needed)."); return 2; }

        var folder = DiskTestFolders.For(l);
        Directory.CreateDirectory(folder);
        var disks = VolumeDisks.DiskNumbers(l);
        if (disks.Count == 0) { Console.Error.WriteLine($"{l}: has no physical disk under it (cloud or virtual drive)."); return 2; }
        int? disk = disks.Count == 1 ? disks[0] : null;
        PcieLinkInfo? link = null;
        if (disk is int n)
        {
            var wmi = new WmiClient(TimeSpan.FromSeconds(10));
            var rows = await wmi.QueryAsync(DiskInventory.Cimv2, $"SELECT PNPDeviceID FROM Win32_DiskDrive WHERE Index = {n}", CancellationToken.None);
            if (rows.FirstOrDefault()?.Str("PNPDeviceID") is { } id) link = PcieLinkReader.ForDiskInstance(id);
        }
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
        var test = new DiskTest(new DiskTestOptions
        {
            AgentVersion = version, Mode = total > 0 ? DiskTestModes.Sustained : DiskTestModes.Speed, Folder = folder,
            FileBytes = size, TotalBytes = total, MeasureTime = TimeSpan.FromSeconds(seconds),
            Target = new DiskTestTarget { Volume = $"{l}:", Filesystem = drive.DriveFormat, DiskNumber = disk, TotalBytes = drive.TotalSize, FreeBytes = drive.AvailableFreeSpace },
            Link = link,
        });
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; test.Stop(DiskTestStopReasons.User); };
        var log = json ? Console.Error : Console.Out;
        log.WriteLine($"Device Check Agent {version} — drive test on {l}: ({drive.DriveFormat}), disk {disk?.ToString(CultureInfo.InvariantCulture) ?? "?"}, folder {folder}");
        if (link is not null) log.WriteLine($"PCIe link: gen {link.CurrentGen} x{link.CurrentWidth} (max gen {link.MaxGen} x{link.MaxWidth}) ≈ {link.CurrentMbps} MB/s{(link.Downgraded ? "  [DOWNGRADED]" : "")}");

        var devices = new StorageDeviceSource();
        var run = test.RunAsync();
        int shown = 0;
        while (!run.IsCompleted)
        {
            await Task.WhenAny(run, Task.Delay(1000));
            double? temp = null;
            if (disk is int d) try { temp = devices.DeviceTemperature(d)?.CurrentCelsius; } catch (Exception) { }
            test.SetTemperature(temp);
            var r = test.Snapshot(int.MaxValue);
            foreach (var x in r.Results.Skip(shown)) log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {x.Test,-12} {x.Op,-5} {x.Mbps,9:0.0} MB/s {x.Iops,10:0} IOPS {x.LatencyUs,8:0.0} µs"));
            shown = r.Results.Count;
            if (r.Mode == DiskTestModes.Sustained)
                log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {r.ElapsedMs / 1000.0,6:0.0}s {r.Phase,-8} written {r.WrittenBytes / 1e9,6:0.00} GB verified {r.VerifiedBytes / 1e9,6:0.00} GB errors {r.VerifyErrors}{(temp is double t ? $"  {t:0} °C" : "")}"));
        }
        var result = await run;
        if (json) Console.WriteLine(ReportJson.Serialize(result));
        else
        {
            Console.WriteLine($"\n{result.State}{(result.StopReason is { } why ? $" ({why})" : "")} after {result.ElapsedMs / 1000.0:0.0} s{(result.Error is { } e ? $", {e}" : "")}");
            if (result.Cache is { } c)
                Console.WriteLine(c.Exhausted
                    ? $"Fast cache ≈ {c.CacheBytes / 1e9:0.0} GB: {c.BeforeMbps} MB/s, then {c.AfterMbps} MB/s"
                    : $"No slowdown within {result.WrittenBytes / 1e9:0.0} GB ({c.BeforeMbps} MB/s)");
            if (result.Mode == DiskTestModes.Sustained) Console.WriteLine($"Average write {result.Summary.AvgWriteMbps} MB/s, read {result.Summary.AvgReadMbps} MB/s, verify errors {result.VerifyErrors}");
            if (result.Summary.SeqReadPercentOfLink is double p) Console.WriteLine($"Sequential read = {p}% of the PCIe link");
            if (result.Summary.MaxTemperatureC is double mt) Console.WriteLine($"Max drive temperature {mt} °C");
        }
        return result.VerifyErrors > 0 ? 1 : result.State == DiskTestStates.Failed ? 3 : 0;
    }
}
