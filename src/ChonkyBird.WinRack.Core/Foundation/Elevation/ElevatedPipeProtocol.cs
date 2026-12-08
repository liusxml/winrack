using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Elevation;

/// <summary>
/// Implements restricted-ACL one-time token storage, named-pipe security descriptors, constant-time
/// token verification, and length-prefixed UTF-8 JSON framing (<c>1..65,536</c> bytes) for UAC RPC.
/// </summary>
public static class ElevatedPipeProtocol
{
    /// <summary>
    /// Maximum encoded JSON frame payload size in bytes (64 KB).
    /// </summary>
    public const int MaxFrameBytes = 64 * 1024;

    /// <summary>
    /// Byte length of the 256-bit cryptographically random one-time authentication token.
    /// </summary>
    public const int TokenByteLength = 32;

    /// <summary>
    /// Default connection and frame I/O timeout (15,000 ms).
    /// </summary>
    public static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromMilliseconds(15_000);

    private const int MaxTokenFileBytes = 256;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Generates a fresh 256-bit cryptographically random one-time token encoded as lowercase hexadecimal.
    /// </summary>
    /// <returns>A 64-character lowercase hexadecimal token string.</returns>
    public static string GenerateOneTimeTokenHex()
        => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(TokenByteLength));

    /// <summary>
    /// Compares an expected 256-bit hex token against an untrusted candidate in constant time.
    /// </summary>
    /// <param name="expectedTokenHex">Expected 64-character hex token.</param>
    /// <param name="actualTokenHex">Untrusted candidate string.</param>
    /// <returns><see langword="true"/> if both decode to identical 32-byte tokens; otherwise, <see langword="false"/>.</returns>
    public static bool FixedTimeEqualsTokenHex(string expectedTokenHex, string? actualTokenHex)
    {
        if (string.IsNullOrEmpty(expectedTokenHex) ||
            string.IsNullOrEmpty(actualTokenHex) ||
            expectedTokenHex.Length != TokenByteLength * 2 ||
            actualTokenHex.Length != TokenByteLength * 2)
        {
            return false;
        }

        Span<byte> expectedBytes = stackalloc byte[TokenByteLength];
        Span<byte> actualBytes = stackalloc byte[TokenByteLength];

        if (!TryDecodeHexBytes(expectedTokenHex, expectedBytes) ||
            !TryDecodeHexBytes(actualTokenHex, actualBytes))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static bool TryDecodeHexBytes(ReadOnlySpan<char> hex, Span<byte> destination)
    {
        if (hex.Length != destination.Length * 2)
        {
            return false;
        }

        for (var i = 0; i < destination.Length; i++)
        {
            if (!TryParseHexNibble(hex[i * 2], out var high) ||
                !TryParseHexNibble(hex[(i * 2) + 1], out var low))
            {
                return false;
            }

            destination[i] = (byte)((high << 4) | low);
        }

        return true;
    }

    private static bool TryParseHexNibble(char ch, out int value)
    {
        if (ch is >= '0' and <= '9')
        {
            value = ch - '0';
            return true;
        }

        if (ch is >= 'a' and <= 'f')
        {
            value = ch - 'a' + 10;
            return true;
        }

        if (ch is >= 'A' and <= 'F')
        {
            value = ch - 'A' + 10;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Creates a protected file security descriptor granting full control exclusively to the current user SID
    /// and <c>BUILTIN\Administrators</c>.
    /// </summary>
    /// <returns>Configured <see cref="FileSecurity"/> instance.</returns>
    public static FileSecurity CreateRestrictedFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var (currentUserSid, administratorsSid) = ResolvePrincipalSids();
        if (currentUserSid is not null)
        {
            security.SetOwner(currentUserSid);
            security.AddAccessRule(new FileSystemAccessRule(
                currentUserSid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        }

        if (currentUserSid is null || !currentUserSid.Equals(administratorsSid))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                administratorsSid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// Creates a protected pipe security descriptor granting access exclusively to the current user SID
    /// and <c>BUILTIN\Administrators</c> (for cross-elevation and OTS administrator sessions).
    /// </summary>
    /// <returns>Configured <see cref="PipeSecurity"/> instance.</returns>
    public static PipeSecurity CreateRestrictedPipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var (currentUserSid, administratorsSid) = ResolvePrincipalSids();
        if (currentUserSid is not null)
        {
            security.SetOwner(currentUserSid);
            security.AddAccessRule(new PipeAccessRule(
                currentUserSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        if (currentUserSid is null || !currentUserSid.Equals(administratorsSid))
        {
            security.AddAccessRule(new PipeAccessRule(
                administratorsSid,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// Creates a single-instance duplex asynchronous named pipe server protected by <see cref="CreateRestrictedPipeSecurity"/>
    /// without setting <c>PipeOptions.CurrentUserOnly</c>.
    /// </summary>
    /// <param name="pipeName">Unique pipe instance name.</param>
    /// <returns>Configured <see cref="NamedPipeServerStream"/> ready for connection.</returns>
    public static NamedPipeServerStream CreateServerPipe(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            0,
            0,
            CreateRestrictedPipeSecurity());
    }

    /// <summary>
    /// Creates an asynchronous client pipe requesting only <see cref="PipeAccessRights.ReadWrite"/> and
    /// <see cref="PipeAccessRights.Synchronize"/> so Over-The-Shoulder administrators match the server ACE.
    /// </summary>
    /// <param name="pipeName">Target pipe instance name.</param>
    /// <returns>Configured <see cref="NamedPipeClientStream"/>.</returns>
    public static NamedPipeClientStream CreateClientPipe(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

        return new NamedPipeClientStream(
            ".",
            pipeName,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.None,
            HandleInheritability.None);
    }

    /// <summary>
    /// Queries the owner security identifier (SID) of the connected named pipe server object.
    /// </summary>
    /// <param name="pipe">Connected named pipe stream.</param>
    /// <returns>The pipe owner's <see cref="SecurityIdentifier"/>, or <see langword="null"/> if unavailable.</returns>
    public static SecurityIdentifier? TryGetPipeOwnerSid(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);

        try
        {
            return pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates a one-time <c>.tok</c> file atomically with restricted ACLs directly upon creation and flushes to disk.
    /// </summary>
    /// <param name="directory">Directory in which the token file is created.</param>
    /// <param name="tokenHex">256-bit hexadecimal token string.</param>
    /// <returns>Full path to the created <c>.tok</c> file.</returns>
    public static string WriteOneTimeTokenFile(string directory, string tokenHex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!FixedTimeEqualsTokenHex(tokenHex, tokenHex))
        {
            throw new ArgumentException("Token must be a valid 64-character hexadecimal string.", nameof(tokenHex));
        }

        Directory.CreateDirectory(directory);
        var tokenPath = Path.Combine(directory, $"winrack-uac-{Guid.NewGuid():N}.tok");
        var fileInfo = new FileInfo(tokenPath);
        var security = CreateRestrictedFileSecurity();

        var fileCreated = false;
        try
        {
            using var stream = fileInfo.Create(
                FileMode.CreateNew,
                FileSystemRights.FullControl,
                FileShare.None,
                4096,
                FileOptions.None,
                security);
            fileCreated = true;
            var bytes = Utf8NoBom.GetBytes(tokenHex);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return tokenPath;
        }
        catch when (fileCreated)
        {
            TryDeleteTokenFile(tokenPath);
            throw;
        }
    }

    /// <summary>
    /// Performs purely lexical validation that <paramref name="tokenFilePath"/> is a non-UNC local canonical path
    /// matching <c>winrack-uac-&lt;32hex&gt;.tok</c> (and optionally inside <paramref name="expectedDirectory"/>),
    /// without probing filesystem or SMB metadata.
    /// </summary>
    /// <param name="tokenFilePath">Candidate token file path.</param>
    /// <param name="expectedDirectory">Optional expected parent directory confining token files.</param>
    /// <returns><see langword="true"/> if lexically valid; otherwise, <see langword="false"/>.</returns>
    public static bool IsLexicallyValidTokenFilePath(string? tokenFilePath, string? expectedDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(tokenFilePath))
        {
            return false;
        }

        var trimmed = tokenFilePath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(trimmed))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var fileName = Path.GetFileName(fullPath);
        if (!IsTokenFileName(fileName))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedDirectory))
        {
            string expectedFullDir;
            try
            {
                expectedFullDir = Path.GetFullPath(expectedDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            var actualDir = Path.GetDirectoryName(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(actualDir, expectedFullDir, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates that <paramref name="tokenFilePath"/> is a non-reparse, canonical local token path matching
    /// <c>winrack-uac-&lt;32hex&gt;.tok</c> (and optionally inside <paramref name="expectedDirectory"/>).
    /// </summary>
    /// <param name="tokenFilePath">Candidate token file path.</param>
    /// <param name="expectedDirectory">Optional expected parent directory confining token files.</param>
    /// <returns><see langword="true"/> if safe to open or delete; otherwise, <see langword="false"/>.</returns>
    public static bool IsValidTokenFilePath(string? tokenFilePath, string? expectedDirectory = null)
    {
        if (!IsLexicallyValidTokenFilePath(tokenFilePath, expectedDirectory))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(tokenFilePath!.Trim());
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return true;
    }

    private static bool IsTokenFileName(string fileName)
    {
        const string prefix = "winrack-uac-";
        const string suffix = ".tok";
        const int expectedLength = 12 + 32 + 4;

        if (fileName.Length != expectedLength ||
            !fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hexSpan = fileName.AsSpan(prefix.Length, 32);
        foreach (var ch in hexSpan)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads a validated host-created <c>.tok</c> file through an exclusive delete-on-close handle.
    /// </summary>
    /// <param name="tokenFilePath">Full path to the <c>.tok</c> file.</param>
    /// <param name="expectedDirectory">Optional expected parent directory confining token files.</param>
    /// <returns>Trimmed token string or a structured error.</returns>
    public static WinRackResult<string> ReadAndDeleteOneTimeTokenFile(string tokenFilePath, string? expectedDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenFilePath);

        if (!IsValidTokenFilePath(tokenFilePath, expectedDirectory))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ElevationDenied,
                "Elevation token file path failed security validation.");
        }

        var fullPath = Path.GetFullPath(tokenFilePath);
        try
        {
            byte[] bytes;
            using (var stream = new FileStream(
                       fullPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.None,
                       4096,
                       FileOptions.DeleteOnClose))
            {
                if (stream.Length <= 0 || stream.Length > MaxTokenFileBytes)
                {
                    return WinRackResult.Fail<string>(
                        WinRackErrorCode.ElevationDenied,
                        "Elevation token file is missing, empty, or exceeds size bounds.");
                }

                bytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(bytes);
            }

            var token = Utf8NoBom.GetString(bytes).Trim();
            if (!FixedTimeEqualsTokenHex(token, token))
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ElevationDenied,
                    "Elevation token file contents failed validation.");
            }

            return WinRackResult.Ok(token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ElevationDenied,
                SensitiveDataRedactor.Redact(ex.Message));
        }
        finally
        {
            TryDeleteTokenFile(fullPath, expectedDirectory);
        }
    }

    /// <summary>
    /// Best-effort deletion of a temporary elevation token file matching the host naming policy.
    /// </summary>
    /// <param name="tokenFilePath">Token file path; ignored when null, empty, or outside token naming bounds.</param>
    /// <param name="expectedDirectory">Optional expected parent directory confining token files.</param>
    public static void TryDeleteTokenFile(string? tokenFilePath, string? expectedDirectory = null)
    {
        if (!IsValidTokenFilePath(tokenFilePath, expectedDirectory))
        {
            return;
        }

        try
        {
            var fullPath = Path.GetFullPath(tokenFilePath!);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup for transient lock or already-deleted token file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup when directory permissions restrict delete.
        }
    }

    /// <summary>
    /// Serializes <paramref name="payload"/> and writes a 4-byte little-endian length-prefixed UTF-8 JSON frame.
    /// </summary>
    /// <typeparam name="T">Source-generated DTO type.</typeparam>
    /// <param name="stream">Target connected pipe or bidirectional stream.</param>
    /// <param name="payload">Payload instance to encode.</param>
    /// <param name="jsonTypeInfo">Source-generated JSON type metadata.</param>
    /// <param name="ioTimeout">I/O timeout; defaults to <see cref="DefaultIoTimeout"/>.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>Success or structured error.</returns>
    public static async ValueTask<WinRackResult> WriteFrameAsync<T>(
        Stream stream,
        T payload,
        JsonTypeInfo<T> jsonTypeInfo,
        TimeSpan? ioTimeout = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        var effectiveTimeout = ioTimeout ?? DefaultIoTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Pipe frame I/O timeout must be positive.");
        }

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonTypeInfo);
        if (payloadBytes.Length == 0 || payloadBytes.Length > MaxFrameBytes)
        {
            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                $"Serialized pipe frame ({payloadBytes.Length} bytes) exceeds the {MaxFrameBytes}-byte limit.");
        }

        var framedBuffer = new byte[4 + payloadBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(framedBuffer, payloadBytes.Length);
        payloadBytes.CopyTo(framedBuffer, 4);

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout, timeProvider ?? TimeProvider.System);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            await stream.WriteAsync(framedBuffer, linkedCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            return WinRackResult.Ok();
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? WinRackResult.Fail(WinRackErrorCode.Cancelled, "Pipe frame write was cancelled.")
                : WinRackResult.Fail(WinRackErrorCode.ProcessTimeout, "Pipe frame write timed out.");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    /// <summary>
    /// Reads and deserializes a 4-byte little-endian length-prefixed UTF-8 JSON frame bounded to <see cref="MaxFrameBytes"/>.
    /// </summary>
    /// <typeparam name="T">Source-generated DTO type.</typeparam>
    /// <param name="stream">Source connected pipe or bidirectional stream.</param>
    /// <param name="jsonTypeInfo">Source-generated JSON type metadata.</param>
    /// <param name="ioTimeout">I/O timeout; defaults to <see cref="DefaultIoTimeout"/>.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>Decoded payload instance or structured failure.</returns>
    public static async ValueTask<WinRackResult<T>> ReadFrameAsync<T>(
        Stream stream,
        JsonTypeInfo<T> jsonTypeInfo,
        TimeSpan? ioTimeout = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        var effectiveTimeout = ioTimeout ?? DefaultIoTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            return WinRackResult.Fail<T>(WinRackErrorCode.ValidationFailed, "Pipe frame I/O timeout must be positive.");
        }

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout, timeProvider ?? TimeProvider.System);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var header = new byte[4];
        try
        {
            await stream.ReadExactlyAsync(header, linkedCts.Token).ConfigureAwait(false);
            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (payloadLength <= 0 || payloadLength > MaxFrameBytes)
            {
                return WinRackResult.Fail<T>(
                    WinRackErrorCode.ValidationFailed,
                    $"Pipe frame length ({payloadLength} bytes) is outside valid range 1..{MaxFrameBytes}.");
            }

            var payloadBytes = new byte[payloadLength];
            await stream.ReadExactlyAsync(payloadBytes, linkedCts.Token).ConfigureAwait(false);

            var decoded = JsonSerializer.Deserialize(payloadBytes, jsonTypeInfo);
            if (decoded is null)
            {
                return WinRackResult.Fail<T>(WinRackErrorCode.ConfigCorrupted, "Pipe frame deserialized to null.");
            }

            return WinRackResult.Ok(decoded);
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? WinRackResult.Fail<T>(WinRackErrorCode.Cancelled, "Pipe frame read was cancelled.")
                : WinRackResult.Fail<T>(WinRackErrorCode.ProcessTimeout, "Pipe frame read timed out.");
        }
        catch (JsonException ex)
        {
            return WinRackResult.Fail<T>(WinRackErrorCode.ConfigCorrupted, SensitiveDataRedactor.Redact(ex.Message));
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ObjectDisposedException or NotSupportedException)
        {
            return WinRackResult.Fail<T>(WinRackErrorCode.GeneralError, SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private static (SecurityIdentifier? CurrentUserSid, SecurityIdentifier AdministratorsSid) ResolvePrincipalSids()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User;
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        return (currentUser, admins);
    }
}
