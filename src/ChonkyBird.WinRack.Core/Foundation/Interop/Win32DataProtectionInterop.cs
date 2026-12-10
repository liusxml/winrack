using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ChonkyBird.WinRack.Core.Foundation.Interop;

/// <summary>
/// Wraps Windows Data Protection API (<c>CryptProtectData</c> / <c>CryptUnprotectData</c>) via source-generated
/// <see cref="LibraryImportAttribute"/> in <c>CurrentUser</c> scope with <c>CRYPTPROTECT_UI_FORBIDDEN</c> and
/// zero additional NuGet dependencies.
/// </summary>
public static partial class Win32DataProtectionInterop
{
    private const uint CryptProtectUiForbidden = 0x01u;
    private const int MaxProtectedBase64Length = 65_536;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] DefaultEntropy = "WinRack.UnifiedProxy.v1"u8.ToArray();

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> as UTF-8 bytes scoped to the current Windows user and encodes the
    /// DPAPI ciphertext as Base64.
    /// </summary>
    /// <param name="plaintext">Sensitive UTF-8 text to protect.</param>
    /// <param name="optionalEntropy">Optional application entropy bytes; defaults to WinRack's unified proxy entropy.</param>
    /// <returns>Base64-encoded DPAPI ciphertext bound to the current Windows user account.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="plaintext"/> is <see langword="null"/>.</exception>
    /// <exception cref="Win32Exception">Thrown when <c>CryptProtectData</c> fails.</exception>
    public static string ProtectUtf8ToBase64(string plaintext, ReadOnlySpan<byte> optionalEntropy = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var plaintextBytes = Utf8NoBom.GetBytes(plaintext);
        var pinnedPlainBuffer = plaintextBytes.Length > 0 ? plaintextBytes : new byte[1];
        var entropyBytes = optionalEntropy.IsEmpty ? DefaultEntropy : optionalEntropy.ToArray();

        GCHandle plainHandle = default;
        GCHandle entropyHandle = default;
        DataBlob outputBlob = default;

        try
        {
            plainHandle = GCHandle.Alloc(pinnedPlainBuffer, GCHandleType.Pinned);
            entropyHandle = GCHandle.Alloc(entropyBytes, GCHandleType.Pinned);

            var inputBlob = new DataBlob
            {
                Size = checked((uint)plaintextBytes.Length),
                Data = plainHandle.AddrOfPinnedObject(),
            };

            var entropyBlob = new DataBlob
            {
                Size = checked((uint)entropyBytes.Length),
                Data = entropyHandle.AddrOfPinnedObject(),
            };

            if (!CryptProtectData(
                    in inputBlob,
                    szDataDescr: 0,
                    in entropyBlob,
                    pvReserved: 0,
                    pPromptStruct: 0,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            if (outputBlob.Data == 0 || outputBlob.Size == 0)
            {
                throw new Win32Exception("CryptProtectData succeeded but returned an empty buffer.");
            }

            var protectedBytes = new byte[checked((int)outputBlob.Size)];
            Marshal.Copy(outputBlob.Data, protectedBytes, 0, protectedBytes.Length);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            if (plainHandle.IsAllocated)
            {
                plainHandle.Free();
            }

            if (entropyHandle.IsAllocated)
            {
                entropyHandle.Free();
            }

            CryptographicOperations.ZeroMemory(plaintextBytes);
            if (outputBlob.Data != 0)
            {
                _ = LocalFree(outputBlob.Data);
            }
        }
    }

    /// <summary>
    /// Attempts to decrypt a Base64-encoded DPAPI ciphertext payload produced for the current Windows user back
    /// into a UTF-8 string.
    /// </summary>
    /// <param name="protectedBase64">Base64-encoded DPAPI ciphertext.</param>
    /// <param name="plaintext">Decrypted UTF-8 text when decryption succeeds; otherwise, <see langword="null"/>.</param>
    /// <param name="optionalEntropy">Optional application entropy bytes matching encryption; defaults to WinRack's unified proxy entropy.</param>
    /// <returns><see langword="true"/> if decryption and UTF-8 decoding succeeded; otherwise, <see langword="false"/>.</returns>
    public static bool TryUnprotectBase64ToUtf8(
        string? protectedBase64,
        [NotNullWhen(true)] out string? plaintext,
        ReadOnlySpan<byte> optionalEntropy = default)
    {
        plaintext = null;
        if (string.IsNullOrWhiteSpace(protectedBase64) || protectedBase64.Length > MaxProtectedBase64Length)
        {
            return false;
        }

        var trimmed = protectedBase64.Trim();
        var maxDecodedLength = (trimmed.Length / 4) * 3 + 3;
        var cipherBytes = new byte[maxDecodedLength];
        if (!Convert.TryFromBase64String(trimmed, cipherBytes, out var cipherLength) || cipherLength == 0)
        {
            return false;
        }

        var entropyBytes = optionalEntropy.IsEmpty ? DefaultEntropy : optionalEntropy.ToArray();
        GCHandle cipherHandle = default;
        GCHandle entropyHandle = default;
        DataBlob outputBlob = default;
        byte[]? decryptedBytes = null;

        try
        {
            cipherHandle = GCHandle.Alloc(cipherBytes, GCHandleType.Pinned);
            entropyHandle = GCHandle.Alloc(entropyBytes, GCHandleType.Pinned);

            var inputBlob = new DataBlob
            {
                Size = checked((uint)cipherLength),
                Data = cipherHandle.AddrOfPinnedObject(),
            };

            var entropyBlob = new DataBlob
            {
                Size = checked((uint)entropyBytes.Length),
                Data = entropyHandle.AddrOfPinnedObject(),
            };

            if (!CryptUnprotectData(
                    in inputBlob,
                    ppszDataDescr: 0,
                    in entropyBlob,
                    pvReserved: 0,
                    pPromptStruct: 0,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                return false;
            }

            if (outputBlob.Size == 0)
            {
                plaintext = string.Empty;
                return true;
            }

            if (outputBlob.Data == 0 || outputBlob.Size > int.MaxValue)
            {
                return false;
            }

            var decryptedLength = (int)outputBlob.Size;
            decryptedBytes = new byte[decryptedLength];
            Marshal.Copy(outputBlob.Data, decryptedBytes, 0, decryptedLength);
            plaintext = Utf8NoBom.GetString(decryptedBytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            plaintext = null;
            return false;
        }
        finally
        {
            if (cipherHandle.IsAllocated)
            {
                cipherHandle.Free();
            }

            if (entropyHandle.IsAllocated)
            {
                entropyHandle.Free();
            }

            if (decryptedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(decryptedBytes);
            }

            if (outputBlob.Data != 0)
            {
                if (outputBlob.Size > 0 && outputBlob.Size <= int.MaxValue)
                {
                    var zeroBuffer = new byte[(int)outputBlob.Size];
                    Marshal.Copy(zeroBuffer, 0, outputBlob.Data, zeroBuffer.Length);
                }

                _ = LocalFree(outputBlob.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint Size;
        public nint Data;
    }

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        in DataBlob pDataIn,
        nint szDataDescr,
        in DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        in DataBlob pDataIn,
        nint ppszDataDescr,
        in DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint LocalFree(nint hMem);
}
