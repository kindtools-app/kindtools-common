using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Kindtools.Common.Interop;
using Microsoft.Win32.SafeHandles;

namespace Kindtools.Common.Windows;

/// <summary>
/// Windows hardening for the Kindtools pipes: an explicit ACL (only the current user, never over the network),
/// the name claimed with FIRST_PIPE_INSTANCE, and a check of the process on the other end.
/// </summary>
public static partial class SecurePipes
{
    /// <summary>The pipe name of <paramref name="app"/> in the current Windows session.</summary>
    public static string NameFor(string app) => KindtoolsPipeNames.For(app, CurrentSessionId);

    public static int CurrentSessionId => System.Diagnostics.Process.GetCurrentProcess().SessionId;

    /// <summary>Server stream factory for <see cref="PipeServer"/>.</summary>
    public static NamedPipeServerStream CreateServerStream(string pipeName, bool isFirst, int maxInstances)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("No user SID.");
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        var options = PipeOptions.Asynchronous | (isFirst ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, options, 0, 0, security);
    }

    /// <summary>
    /// A server check for <see cref="PipeClient.TryConnectAsync"/>: the server must run in this session and its exe
    /// must be named <paramref name="exeFileName"/> (e.g. "VolumeLeveler.exe"). Ownership by the current user is
    /// already enforced by <see cref="PipeOptions.CurrentUserOnly"/> on the client.
    /// </summary>
    /// <param name="exeFileName">Expected file name of the server's exe.</param>
    /// <param name="verified">Gets the full path of a server that passed the check (e.g. to start it again later).</param>
    public static PipeServerCheck ServerIs(string exeFileName, Action<string>? verified = null) => stream =>
    {
        if (!GetNamedPipeServerProcessId(stream.SafePipeHandle, out uint pid)) return false;
        if (!ProcessIdToSessionId(pid, out uint session) || session != (uint)CurrentSessionId) return false;
        var path = ImagePath(pid);
        if (path is null || !string.Equals(Path.GetFileName(path), exeFileName, StringComparison.OrdinalIgnoreCase)) return false;
        verified?.Invoke(path);
        return true;
    };

    /// <summary>Connects to another Kindtools app's pipe, checking that its server really is <paramref name="exeFileName"/>.</summary>
    public static Func<CancellationToken, Task<PipeClient?>> Connector(string app, string exeFileName, HelloData me, Action<string>? verified = null) =>
        cancellationToken => PipeClient.TryConnectAsync(NameFor(app), me, TimeSpan.FromSeconds(1), ServerIs(exeFileName, verified), cancellationToken);

    private static string? ImagePath(uint pid)
    {
        const uint QueryLimitedInformation = 0x1000;
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid) return null;
        var buffer = new char[32768];
        int size = buffer.Length;
        return QueryFullProcessImageNameW(process, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] exeName, ref int size);
}
