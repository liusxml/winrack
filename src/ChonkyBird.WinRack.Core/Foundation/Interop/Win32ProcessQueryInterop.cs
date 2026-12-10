using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChonkyBird.WinRack.Core.Foundation.Interop;

/// <summary>
/// Captures a single process entry observed during an on-demand Win32 ToolHelp process snapshot.
/// </summary>
/// <param name="ProcessId">Operating system process identifier (PID).</param>
/// <param name="ParentProcessId">Parent process identifier.</param>
/// <param name="ExecutableName">Base executable file name (for example <c>pwsh.exe</c>).</param>
/// <param name="FullImagePath">Full Win32 executable image path when accessible; otherwise, <see langword="null"/>.</param>
/// <param name="AccessDenied"><see langword="true"/> when <c>OpenProcess</c> failed with <c>ERROR_ACCESS_DENIED</c> (for example elevated or protected system processes).</param>
public sealed record RunningProcessImageInfo(
    int ProcessId,
    int ParentProcessId,
    string ExecutableName,
    string? FullImagePath,
    bool AccessDenied);

/// <summary>
/// Provides fast, on-demand Win32 process enumeration via <c>CreateToolhelp32Snapshot</c>,
/// <c>Process32FirstW</c> / <c>Process32NextW</c>, <c>OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)</c>,
/// and <c>QueryFullProcessImageNameW</c> with zero <c>unsafe</c> code and minimal managed allocations.
/// </summary>
public static partial class Win32ProcessQueryInterop
{
    private const uint Th32CsSnapProcess = 0x00000002u;
    private const uint ProcessQueryLimitedInformation = 0x00001000u;
    private const uint ProcessTerminate = 0x00000001u;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInsufficientBuffer = 122;
    private const int InitialImagePathChars = 1024;
    private const int MaxImagePathChars = 4096;

    /// <summary>
    /// Captures a point-in-time snapshot of all currently running Windows processes and resolves full Win32
    /// executable paths where permitted by the current token.
    /// </summary>
    /// <returns>List of running process descriptors observed in the snapshot.</returns>
    public static IReadOnlyList<RunningProcessImageInfo> EnumerateRunningProcesses()
    {
        var rawSnapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (rawSnapshot == 0 || rawSnapshot == -1)
        {
            return [];
        }

        var results = new List<RunningProcessImageInfo>(128);
        using var snapshotHandle = new SafeSnapshotHandle(rawSnapshot);

        var entry = new ProcessEntry32W
        {
            Size = (uint)Marshal.SizeOf<ProcessEntry32W>(),
        };

        if (!Process32FirstW(snapshotHandle, ref entry))
        {
            return results;
        }

        Span<ushort> pathBuffer = stackalloc ushort[InitialImagePathChars];

        do
        {
            var pid = unchecked((int)entry.ProcessId);
            var parentPid = unchecked((int)entry.ParentProcessId);
            var exeName = ExtractNullTerminatedString(entry.ExeFile);

            string? fullPath = null;
            var accessDenied = false;

            if (pid > 4)
            {
                (fullPath, accessDenied) = TryQueryFullProcessImageName(entry.ProcessId, pathBuffer);
            }

            results.Add(new RunningProcessImageInfo(pid, parentPid, exeName, fullPath, accessDenied));
            entry.Size = (uint)Marshal.SizeOf<ProcessEntry32W>();
        }
        while (Process32NextW(snapshotHandle, ref entry));

        return results;
    }

    /// <summary>
    /// Probes whether the current process token can open <paramref name="processId"/> with <c>PROCESS_TERMINATE</c>
    /// without actually terminating it, distinguishing same-elevation apps from elevated processes.
    /// </summary>
    /// <param name="processId">Target process identifier.</param>
    /// <returns><see langword="true"/> when the current token has terminate permission; otherwise, <see langword="false"/>.</returns>
    public static bool CanTerminateProcess(int processId)
    {
        if (processId <= 4)
        {
            return false;
        }

        var rawHandle = OpenProcess(ProcessTerminate, bInheritHandle: false, unchecked((uint)processId));
        if (rawHandle == 0 || rawHandle == -1)
        {
            return false;
        }

        using var processHandle = new SafeProcessHandle(rawHandle, ownsHandle: true);
        return !processHandle.IsInvalid;
    }

    private static (string? FullPath, bool AccessDenied) TryQueryFullProcessImageName(
        uint processId,
        Span<ushort> initialBuffer)
    {
        var rawHandle = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, processId);
        if (rawHandle == 0 || rawHandle == -1)
        {
            var err = Marshal.GetLastPInvokeError();
            return (null, err == ErrorAccessDenied);
        }

        using var processHandle = new SafeProcessHandle(rawHandle, ownsHandle: true);
        var capacity = (uint)initialBuffer.Length;
        if (QueryFullProcessImageNameW(processHandle, 0, ref MemoryMarshal.GetReference(initialBuffer), ref capacity) &&
            capacity > 0 &&
            capacity <= initialBuffer.Length)
        {
            return (new string(MemoryMarshal.Cast<ushort, char>(initialBuffer[..(int)capacity])), false);
        }

        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
        {
            return (null, false);
        }

        var expanded = new ushort[MaxImagePathChars];
        var expandedCapacity = (uint)expanded.Length;
        if (QueryFullProcessImageNameW(processHandle, 0, ref MemoryMarshal.GetArrayDataReference(expanded), ref expandedCapacity) &&
            expandedCapacity > 0 &&
            expandedCapacity <= expanded.Length)
        {
            return (new string(MemoryMarshal.Cast<ushort, char>(expanded.AsSpan(0, (int)expandedCapacity))), false);
        }

        return (null, false);
    }

    private static string ExtractNullTerminatedString(in MaxPathUtf16Buffer buffer)
    {
        var rawSpan = MemoryMarshal.CreateReadOnlySpan(in buffer.Element0, 260);
        var chars = MemoryMarshal.Cast<ushort, char>(rawSpan);
        var terminator = chars.IndexOf('\0');
        var slice = terminator >= 0 ? chars[..terminator] : chars;
        return new string(slice);
    }

    [InlineArray(260)]
    private struct MaxPathUtf16Buffer
    {
        internal ushort Element0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry32W
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint ThreadCount;
        public uint ParentProcessId;
        public int BasePriorityClass;
        public uint Flags;
        public MaxPathUtf16Buffer ExeFile;
    }

    private sealed class SafeSnapshotHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeSnapshotHandle(nint existingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessId);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(SafeSnapshotHandle hSnapshot, ref ProcessEntry32W lppe);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(SafeSnapshotHandle hSnapshot, ref ProcessEntry32W lppe);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(
        SafeProcessHandle hProcess,
        uint dwFlags,
        ref ushort lpExeName,
        ref uint lpdwSize);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
