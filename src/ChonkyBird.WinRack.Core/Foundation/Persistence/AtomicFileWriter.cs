using System.Collections.Immutable;
using System.Text;

namespace ChonkyBird.WinRack.Core.Foundation.Persistence;

/// <summary>
/// Provides crash-safe atomic file replacement with bounded backoff retries and shared-read helpers.
/// </summary>
public sealed class AtomicFileWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ImmutableArray<TimeSpan> _retryDelays;
    private readonly Action<int>? _onMoveRetry;

    /// <summary>
    /// Default retry backoff delays (<c>20, 40, 80, 120, 160 ms</c>) for transient move contention.
    /// </summary>
    public static readonly ImmutableArray<TimeSpan> DefaultRetryDelays =
    [
        TimeSpan.FromMilliseconds(20),
        TimeSpan.FromMilliseconds(40),
        TimeSpan.FromMilliseconds(80),
        TimeSpan.FromMilliseconds(120),
        TimeSpan.FromMilliseconds(160),
    ];

    /// <summary>
    /// Gets a shared instance configured with <see cref="DefaultRetryDelays"/>.
    /// </summary>
    public static AtomicFileWriter Default { get; } = new();

    /// <summary>
    /// Initializes a new instance of <see cref="AtomicFileWriter"/>.
    /// </summary>
    /// <param name="retryDelays">
    /// Optional sequence of retry delays between <see cref="File.Move(string, string, bool)"/> attempts.
    /// Defaults to <see cref="DefaultRetryDelays"/>.
    /// </param>
    /// <param name="onMoveRetry">
    /// Optional callback invoked with the 1-based retry index before waiting to retry a contended move.
    /// </param>
    public AtomicFileWriter(
        IReadOnlyList<TimeSpan>? retryDelays = null,
        Action<int>? onMoveRetry = null)
    {
        _onMoveRetry = onMoveRetry;
        if (retryDelays is null)
        {
            _retryDelays = DefaultRetryDelays;
            return;
        }

        var builder = ImmutableArray.CreateBuilder<TimeSpan>(retryDelays.Count);
        foreach (var delay in retryDelays)
        {
            if (delay < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(retryDelays), delay, "Retry delay cannot be negative.");
            }

            builder.Add(delay);
        }

        _retryDelays = builder.MoveToImmutable();
    }

    /// <summary>
    /// Atomically writes binary bytes to <paramref name="targetPath"/> via a same-directory temporary file.
    /// </summary>
    /// <param name="targetPath">Destination file path.</param>
    /// <param name="content">UTF-8 or binary content bytes to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous write operation.</returns>
    public async Task WriteAllBytesAsync(
        string targetPath,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        var (fullPath, tempPath) = PrepareTempPath(targetPath);
        var moved = false;

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; attempt <= _retryDelays.Length; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    File.Move(tempPath, fullPath, overwrite: true);
                    moved = true;
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < _retryDelays.Length)
                {
                    _onMoveRetry?.Invoke(attempt + 1);
                    var delay = _retryDelays[attempt];
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            if (!moved)
            {
                CleanupTempFile(tempPath);
            }
        }
    }

    /// <summary>
    /// Atomically writes UTF-8 text (without BOM) to <paramref name="targetPath"/>.
    /// </summary>
    /// <param name="targetPath">Destination file path.</param>
    /// <param name="content">Text content to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous write operation.</returns>
    public Task WriteAllTextAsync(
        string targetPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return WriteAllBytesAsync(targetPath, Utf8NoBom.GetBytes(content), cancellationToken);
    }

    /// <summary>
    /// Synchronously and atomically writes binary bytes to <paramref name="targetPath"/>.
    /// </summary>
    /// <param name="targetPath">Destination file path.</param>
    /// <param name="content">Binary content to write.</param>
    public void WriteAllBytesSync(string targetPath, ReadOnlySpan<byte> content)
    {
        var (fullPath, tempPath) = PrepareTempPath(targetPath);
        var moved = false;

        try
        {
            using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; attempt <= _retryDelays.Length; attempt++)
            {
                try
                {
                    File.Move(tempPath, fullPath, overwrite: true);
                    moved = true;
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < _retryDelays.Length)
                {
                    _onMoveRetry?.Invoke(attempt + 1);
                    var delay = _retryDelays[attempt];
                    if (delay > TimeSpan.Zero)
                    {
                        Thread.Sleep(delay);
                    }
                }
            }
        }
        finally
        {
            if (!moved)
            {
                CleanupTempFile(tempPath);
            }
        }
    }

    /// <summary>
    /// Synchronously and atomically writes UTF-8 text (without BOM) to <paramref name="targetPath"/>.
    /// </summary>
    /// <param name="targetPath">Destination file path.</param>
    /// <param name="content">Text content to write.</param>
    public void WriteAllTextSync(string targetPath, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        WriteAllBytesSync(targetPath, Utf8NoBom.GetBytes(content));
    }

    /// <summary>
    /// Opens an existing file for reading with <see cref="FileShare.Read"/> and <see cref="FileShare.Delete"/>.
    /// </summary>
    /// <param name="path">Target file path.</param>
    /// <returns>An open read-only <see cref="FileStream"/>.</returns>
    public static FileStream OpenReadShared(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new FileStream(
            Path.GetFullPath(path),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete);
    }

    /// <summary>
    /// Synchronously reads all bytes from a file using <see cref="FileShare.Read"/> | <see cref="FileShare.Delete"/>.
    /// </summary>
    /// <param name="path">Target file path.</param>
    /// <returns>The file bytes.</returns>
    public static byte[] ReadAllBytesShared(string path)
    {
        using var stream = OpenReadShared(path);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>
    /// Asynchronously reads all bytes from a file using <see cref="FileShare.Read"/> | <see cref="FileShare.Delete"/>.
    /// </summary>
    /// <param name="path">Target file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The file bytes.</returns>
    public static async Task<byte[]> ReadAllBytesSharedAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = OpenReadShared(path);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    /// <summary>
    /// Synchronously reads UTF-8 text from a file using <see cref="FileShare.Read"/> | <see cref="FileShare.Delete"/>.
    /// </summary>
    /// <param name="path">Target file path.</param>
    /// <returns>The decoded text content.</returns>
    public static string ReadAllTextShared(string path)
    {
        using var stream = OpenReadShared(path);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Asynchronously reads UTF-8 text from a file using <see cref="FileShare.Read"/> | <see cref="FileShare.Delete"/>.
    /// </summary>
    /// <param name="path">Target file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decoded text content.</returns>
    public static async Task<string> ReadAllTextSharedAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = OpenReadShared(path);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static (string FullTargetPath, string TempPath) PrepareTempPath(string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        var fullPath = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempName = $".{Guid.NewGuid():N}.tmp";
        var tempPath = string.IsNullOrEmpty(directory) ? tempName : Path.Combine(directory, tempName);
        return (fullPath, tempPath);
    }

    private static void CleanupTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of orphaned temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of orphaned temp file.
        }
    }
}
