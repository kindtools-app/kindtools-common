using System.Runtime.InteropServices;

namespace Kindtools.Common.Windows;

/// <summary>Whether the app runs from an MSIX package (the Microsoft Store build) or as a plain exe.</summary>
public static partial class PackageInfo
{
    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    private static readonly Lazy<bool> Packaged = new(Detect);

    public static bool IsPackaged => Packaged.Value;

    /// <summary>Store, portable or standard, for the About window.</summary>
    public static AppEdition EditionFor(bool isPortable) =>
        IsPackaged ? AppEdition.Store : isPortable ? AppEdition.Portable : AppEdition.Standard;

    /// <summary>
    /// True when Windows started the packaged app through its StartupTask (sign-in). A packaged startup task can't
    /// pass command-line arguments, so this replaces the "start in the background" argument there.
    /// </summary>
    public static bool WasLaunchedByStartupTask()
    {
        if (!IsPackaged) return false;
        try
        {
            var args = global::Windows.ApplicationModel.AppInstance.GetActivatedEventArgs();
            return args?.Kind == global::Windows.ApplicationModel.Activation.ActivationKind.StartupTask;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Detect()
    {
        int length = 0;
        int result = GetCurrentPackageFullName(ref length, IntPtr.Zero);
        return result != AppModelErrorNoPackage && (result == ErrorInsufficientBuffer || result == 0);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetCurrentPackageFullName(ref int packageFullNameLength, IntPtr packageFullName);
}
