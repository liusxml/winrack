using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChonkyBird.WinRack.Core.Foundation.Interop;

/// <summary>
/// Wraps a Win32 Job Object configured with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so
/// attached child process trees are reliably terminated on cancellation, timeout, or parent exit.
/// </summary>
public sealed partial class Win32JobObject : IDisposable
{
    private const uint JobObjectLimitKillOnJobClose = 0x00002000u;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint ProcessSetQuotaAndTerminate = 0x0101u;

    private readonly Lock _sync = new();
    private readonly SafeJobHandle _jobHandle;
    private bool _disposed;

    /// <summary>
    /// Gets the native unmanaged byte size of <c>JOBOBJECT_BASIC_LIMIT_INFORMATION</c>.
    /// </summary>
    public static int BasicLimitInformationStructSize
        => Marshal.SizeOf<JobObjectBasicLimitInformation>();

    /// <summary>
    /// Gets the native unmanaged byte size of <c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c>.
    /// </summary>
    public static int ExtendedLimitInformationStructSize
        => Marshal.SizeOf<JobObjectExtendedLimitInformation>();

    /// <summary>
    /// Initializes a new anonymous Win32 Job Object with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>.
    /// </summary>
    /// <exception cref="Win32Exception">Thrown when creating or configuring the kernel job object fails.</exception>
    public Win32JobObject()
    {
        var rawJobHandle = CreateJobObjectW(0, null);
        if (rawJobHandle == 0 || rawJobHandle == -1)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        _jobHandle = new SafeJobHandle(rawJobHandle);
        try
        {
            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };

            if (!SetInformationJobObject(
                    _jobHandle,
                    JobObjectExtendedLimitInformationClass,
                    in info,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        catch
        {
            _jobHandle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Attempts to assign an active process by PID to this job object.
    /// </summary>
    /// <param name="processId">Target process identifier.</param>
    /// <returns>
    /// <see langword="true"/> if the process was assigned; <see langword="false"/> if the job was already
    /// disposed, the process has exited, or access is restricted.
    /// </returns>
    public bool TryAssignProcess(int processId)
    {
        if (processId <= 0)
        {
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _jobHandle.IsInvalid || _jobHandle.IsClosed)
            {
                return false;
            }

            var rawProcessHandle = OpenProcess(ProcessSetQuotaAndTerminate, false, (uint)processId);
            if (rawProcessHandle == 0 || rawProcessHandle == -1)
            {
                return false;
            }

            using var processHandle = new SafeProcessHandle(rawProcessHandle, ownsHandle: true);
            return AssignProcessToJobObject(_jobHandle, processHandle);
        }
    }

    /// <summary>
    /// Attempts to assign a process represented by an open <see cref="SafeProcessHandle"/> to this job object.
    /// </summary>
    /// <param name="processHandle">Valid process handle with quota and terminate rights.</param>
    /// <returns><see langword="true"/> if assignment succeeded; otherwise, <see langword="false"/>.</returns>
    public bool TryAssignProcess(SafeProcessHandle processHandle)
    {
        ArgumentNullException.ThrowIfNull(processHandle);
        if (processHandle.IsInvalid || processHandle.IsClosed)
        {
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _jobHandle.IsInvalid || _jobHandle.IsClosed)
            {
                return false;
            }

            return AssignProcessToJobObject(_jobHandle, processHandle);
        }
    }

    /// <summary>
    /// Terminates all processes currently associated with this job object.
    /// </summary>
    /// <param name="exitCode">Exit code assigned to terminated processes.</param>
    /// <returns><see langword="true"/> if termination succeeded; otherwise, <see langword="false"/>.</returns>
    public bool Terminate(uint exitCode = 1)
    {
        lock (_sync)
        {
            if (_disposed || _jobHandle.IsInvalid || _jobHandle.IsClosed)
            {
                return false;
            }

            return TerminateJobObject(_jobHandle, exitCode);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _jobHandle.Dispose();
        }
    }

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInformationClass,
        in JobObjectExtendedLimitInformation lpJobObjectInformation,
        uint cbJobObjectInformationLength);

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
    private static partial bool AssignProcessToJobObject(SafeJobHandle hJob, SafeProcessHandle hProcess);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle(nint existingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
