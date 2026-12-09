using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChonkyBird.WinRack.Core.Foundation.Interop;

/// <summary>
/// Rebuilds expanded user and system environment variables directly from the Windows Registry via
/// <c>CreateEnvironmentBlock</c>, safely destroys the unmanaged block, and broadcasts environment updates.
/// </summary>
public static partial class Win32EnvironmentInterop
{
    private const uint TokenDuplicate = 0x0002u;
    private const uint TokenQuery = 0x0008u;
    private const int MaxEnvironmentBlockChars = 1_048_576;
    private const uint WmSettingChange = 0x001Au;
    private const uint SmtoAbortIfHung = 0x0002u;
    private static readonly nint HwndBroadcast = 0xFFFF;

    /// <summary>
    /// Creates and parses a fresh expanded environment dictionary (<c>HKLM + HKCU + Volatile</c>)
    /// for the current Windows user without inheriting the current process environment.
    /// </summary>
    /// <returns>Case-insensitive environment dictionary parsed from the native block.</returns>
    /// <exception cref="Win32Exception">Thrown if opening the process token or creating the environment block fails.</exception>
    public static IReadOnlyDictionary<string, string> ReadFreshUserEnvironmentBlock()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery | TokenDuplicate, out var rawTokenHandle))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using var tokenHandle = new SafeTokenHandle(rawTokenHandle);
        if (!CreateEnvironmentBlock(out var rawBlockPtr, tokenHandle, false))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using var blockHandle = new SafeEnvironmentBlockHandle(rawBlockPtr);
        return blockHandle.ReadEnvironmentVariables();
    }

    /// <summary>
    /// Parses a double-null-terminated Unicode environment block buffer, skipping drive-letter metadata entries
    /// such as <c>=C:=...</c>.
    /// </summary>
    /// <param name="doubleNullTerminatedBlock">Character span containing null-delimited <c>KEY=VALUE</c> pairs.</param>
    /// <returns>Case-insensitive parsed variable dictionary.</returns>
    public static Dictionary<string, string> ParseEnvironmentEntries(ReadOnlySpan<char> doubleNullTerminatedBlock)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;

        while (index < doubleNullTerminatedBlock.Length)
        {
            var entry = doubleNullTerminatedBlock[index..];
            var terminatorOffset = entry.IndexOf('\0');
            if (terminatorOffset <= 0)
            {
                break;
            }

            var line = entry[..terminatorOffset];
            var separatorIndex = line.IndexOf('=');
            if (separatorIndex > 0)
            {
                var key = line[..separatorIndex].ToString();
                var value = line[(separatorIndex + 1)..].ToString();
                result[key] = value;
            }

            index += terminatorOffset + 1;
        }

        return result;
    }

    /// <summary>
    /// Sends an asynchronous notification (<c>WM_SETTINGCHANGE</c> / <c>"Environment"</c>) to top-level windows so
    /// listeners that handle environment change messages can reload registry variables. Already-running processes
    /// that do not process this message will continue inheriting their existing process environment blocks.
    /// </summary>
    /// <param name="timeoutMs">Per-window timeout in milliseconds before hung windows are skipped.</param>
    /// <returns><see langword="true"/> if the notification call succeeded; otherwise, <see langword="false"/>.</returns>
    public static bool BroadcastEnvironmentChange(uint timeoutMs = 5000)
        => SendMessageTimeoutW(
            HwndBroadcast,
            WmSettingChange,
            0,
            "Environment",
            SmtoAbortIfHung,
            timeoutMs,
            out _) != 0;

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(
        nint hWnd,
        uint msg,
        nuint wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out nint lpEnvironment, SafeTokenHandle hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(nint lpEnvironment);

    private sealed class SafeTokenHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeTokenHandle(nint existingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    private sealed class SafeEnvironmentBlockHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeEnvironmentBlockHandle(nint blockPointer)
            : base(ownsHandle: true)
        {
            SetHandle(blockPointer);
        }

        public Dictionary<string, string> ReadEnvironmentVariables()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (IsInvalid || IsClosed)
            {
                return result;
            }

            var refAdded = false;
            DangerousAddRef(ref refAdded);
            try
            {
                var offsetBytes = 0;
                const int maxBytes = MaxEnvironmentBlockChars * sizeof(char);

                while (offsetBytes < maxBytes)
                {
                    var entry = Marshal.PtrToStringUni(nint.Add(handle, offsetBytes));
                    if (string.IsNullOrEmpty(entry))
                    {
                        break;
                    }

                    var separatorIndex = entry.IndexOf('=', StringComparison.Ordinal);
                    if (separatorIndex > 0)
                    {
                        var key = entry[..separatorIndex];
                        var value = entry[(separatorIndex + 1)..];
                        result[key] = value;
                    }

                    offsetBytes += checked((entry.Length + 1) * sizeof(char));
                }

                return result;
            }
            finally
            {
                if (refAdded)
                {
                    DangerousRelease();
                }
            }
        }

        protected override bool ReleaseHandle() => DestroyEnvironmentBlock(handle);
    }
}
