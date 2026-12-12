using System.Runtime.InteropServices;

namespace DeviceCheck.Agent.UI.Updates;

/// <summary>How this copy of the agent was installed: decides how it can be updated.</summary>
internal enum InstallKind
{
    /// <summary>Per-user Inno Setup installer (also what winget installs): the agent can run the new installer.</summary>
    Installer,
    /// <summary>Portable ZIP: the agent only points to the download page.</summary>
    Portable,
    /// <summary>Microsoft Store (MSIX): the Store updates it; the agent does not check at all.</summary>
    Store,
}

internal static class InstallKindDetector
{
    private const int AppModelErrorNoPackage = 15700;

    public static InstallKind Detect(string baseDirectory)
    {
        if (IsPackaged()) return InstallKind.Store;
        // Inno Setup leaves its uninstaller next to the program.
        return File.Exists(Path.Combine(baseDirectory, "unins000.exe")) ? InstallKind.Installer : InstallKind.Portable;
    }

    private static bool IsPackaged()
    {
        try
        {
            int length = 0;
            return GetCurrentPackageFullName(ref length, null) != AppModelErrorNoPackage;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);
}
