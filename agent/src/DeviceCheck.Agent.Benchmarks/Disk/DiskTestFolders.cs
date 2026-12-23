namespace DeviceCheck.Agent.Benchmarks.Disk;

/// <summary>
/// Where the test files go: on the volume that holds the user's temp folder, under %TEMP%\DeviceCheckAgent (the
/// volume root is not writable for standard users there); on other volumes, X:\DeviceCheckAgent-test.
/// </summary>
public static class DiskTestFolders
{
    public const string OtherVolumeFolder = "DeviceCheckAgent-test";

    public static string TempFolder => Path.Combine(Path.GetTempPath(), "DeviceCheckAgent");

    public static string For(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        var temp = Path.GetPathRoot(Path.GetTempPath());
        return temp is { Length: >= 2 } && char.ToUpperInvariant(temp[0]) == letter
            ? TempFolder
            : $"{letter}:\\{OtherVolumeFolder}";
    }

    /// <summary>
    /// Test files left behind by a power loss or a crash of Windows itself (a normal crash of the agent closes the
    /// handles, and Windows deletes the files then). Called when the agent starts.
    /// </summary>
    public static int CleanLeftovers()
    {
        int removed = 0;
        var folders = new List<string> { TempFolder };
        try
        {
            folders.AddRange(DriveInfo.GetDrives()
                .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady)
                .Select(d => Path.Combine(d.RootDirectory.FullName, OtherVolumeFolder)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var dir in folders)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir, DiskTest.FilePrefix + "*.tmp"))
                {
                    try { File.Delete(f); removed++; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // in use: a test runs
                }
                if (dir != TempFolder && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}
