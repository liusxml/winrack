using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChonkyBird.WinRack.Core.Foundation.Interop;

/// <summary>
/// Provides bidirectional Named Pipe peer process ID inspection using Win32 kernel APIs.
/// </summary>
public static partial class Win32NamedPipeInterop
{
    /// <summary>
    /// Queries the client process ID connected to the server-side <paramref name="pipeHandle"/>.
    /// </summary>
    /// <param name="pipeHandle">Open server-side named pipe handle.</param>
    /// <param name="processId">Resolved client process ID when successful; otherwise <c>0</c>.</param>
    /// <returns><see langword="true"/> when a valid client PID was obtained; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetClientProcessId(SafePipeHandle pipeHandle, out int processId)
    {
        ArgumentNullException.ThrowIfNull(pipeHandle);
        if (pipeHandle.IsInvalid || pipeHandle.IsClosed)
        {
            processId = 0;
            return false;
        }

        if (!GetNamedPipeClientProcessId(pipeHandle, out var nativePid) || nativePid == 0 || nativePid > int.MaxValue)
        {
            processId = 0;
            return false;
        }

        processId = (int)nativePid;
        return true;
    }

    /// <summary>
    /// Queries the server process ID hosting the client-side <paramref name="pipeHandle"/>.
    /// </summary>
    /// <param name="pipeHandle">Open client-side named pipe handle.</param>
    /// <param name="processId">Resolved server process ID when successful; otherwise <c>0</c>.</param>
    /// <returns><see langword="true"/> when a valid server PID was obtained; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetServerProcessId(SafePipeHandle pipeHandle, out int processId)
    {
        ArgumentNullException.ThrowIfNull(pipeHandle);
        if (pipeHandle.IsInvalid || pipeHandle.IsClosed)
        {
            processId = 0;
            return false;
        }

        if (!GetNamedPipeServerProcessId(pipeHandle, out var nativePid) || nativePid == 0 || nativePid > int.MaxValue)
        {
            processId = 0;
            return false;
        }

        processId = (int)nativePid;
        return true;
    }

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
