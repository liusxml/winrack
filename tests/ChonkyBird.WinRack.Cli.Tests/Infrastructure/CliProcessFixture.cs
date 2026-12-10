using System.Diagnostics;
using System.Text;

namespace ChonkyBird.WinRack.Cli.Tests.Infrastructure;

/// <summary>
/// Captures raw byte streams and decoded UTF-8 text from an isolated <c>winrack.exe</c> process invocation.
/// </summary>
/// <param name="ExitCode">Process exit code.</param>
/// <param name="StandardOutputBytes">Raw bytes emitted on <c>stdout</c>.</param>
/// <param name="StandardErrorBytes">Raw bytes emitted on <c>stderr</c>.</param>
/// <param name="StandardOutput">Decoded UTF-8 <c>stdout</c> text.</param>
/// <param name="StandardError">Decoded UTF-8 <c>stderr</c> text.</param>
public sealed record CliProcessResult(
    int ExitCode,
    byte[] StandardOutputBytes,
    byte[] StandardErrorBytes,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Manages an isolated temporary sandbox root and launches the compiled <c>winrack.exe</c> binary cleanly.
/// </summary>
public sealed class CliProcessFixture : IDisposable
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="CliProcessFixture"/> with an isolated sandbox directory.
    /// </summary>
    public CliProcessFixture()
    {
        SandboxRoot = Path.Combine(
            Path.GetTempPath(),
            $"winrack-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(SandboxRoot);
        ExecutablePath = Path.Combine(AppContext.BaseDirectory, "winrack.exe");
    }

    /// <summary>
    /// Gets the path to the isolated temporary sandbox directory.
    /// </summary>
    public string SandboxRoot { get; }

    /// <summary>
    /// Gets the directory used when running <c>winrack.exe</c> in an isolated portable copy inside <see cref="SandboxRoot"/>.
    /// </summary>
    public string PortableAppDirectory => Path.Combine(SandboxRoot, "portable-cli");

    /// <summary>
    /// Gets the portable data root directory resolved by <see cref="PortableAppDirectory"/>.
    /// </summary>
    public string PortableDataRoot => Path.Combine(PortableAppDirectory, "data");

    /// <summary>
    /// Gets the resolved path to the built <c>winrack.exe</c> executable under test.
    /// </summary>
    public string ExecutablePath { get; }

    /// <summary>
    /// Checks whether <paramref name="bytes"/> starts with a UTF-8 byte order mark (<c>EF BB BF</c>).
    /// </summary>
    /// <param name="bytes">Captured output byte sequence.</param>
    /// <returns><see langword="true"/> when a UTF-8 BOM prefix is present; otherwise <see langword="false"/>.</returns>
    public static bool HasUtf8Bom(byte[] bytes)
        => bytes is { Length: >= 3 }
           && bytes[0] == 0xEF
           && bytes[1] == 0xBB
           && bytes[2] == 0xBF;

    /// <summary>
    /// Executes the real compiled <c>winrack.exe</c> process in isolation and returns its exit code and raw byte output.
    /// </summary>
    /// <param name="arguments">CLI arguments passed to <c>winrack.exe</c>.</param>
    /// <param name="enableSandboxHome">Whether to inject <c>WINRACK_ALLOW_CUSTOM_HOME=1</c> and <c>WINRACK_HOME</c>.</param>
    /// <param name="extraEnvironmentVariables">Optional environment variable overrides.</param>
    /// <param name="workingDirectory">Optional working directory; defaults to <see cref="SandboxRoot"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Captured process result.</returns>
    public async Task<CliProcessResult> RunAsync(
        IReadOnlyList<string> arguments,
        bool enableSandboxHome = true,
        IReadOnlyDictionary<string, string?>? extraEnvironmentVariables = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(arguments);

        if (!File.Exists(ExecutablePath))
        {
            throw new FileNotFoundException($"Compiled CLI executable was not found at '{ExecutablePath}'.", ExecutablePath);
        }

        var targetExecutable = enableSandboxHome
            ? ExecutablePath
            : EnsurePortableExecutableCopy();

        var startInfo = new ProcessStartInfo
        {
            FileName = targetExecutable,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? SandboxRoot : workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (enableSandboxHome)
        {
            startInfo.Environment["WINRACK_ALLOW_CUSTOM_HOME"] = "1";
            startInfo.Environment["WINRACK_HOME"] = SandboxRoot;
        }
        else
        {
            startInfo.Environment.Remove("WINRACK_ALLOW_CUSTOM_HOME");
            startInfo.Environment.Remove("WINRACK_HOME");
        }

        if (extraEnvironmentVariables is not null)
        {
            foreach (var (key, value) in extraEnvironmentVariables)
            {
                if (value is null)
                {
                    startInfo.Environment.Remove(key);
                }
                else
                {
                    startInfo.Environment[key] = value;
                }
            }
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start '{ExecutablePath}'.");
        }

        process.StandardInput.Close();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        using var stdoutBuffer = new MemoryStream();
        using var stderrBuffer = new MemoryStream();

        var copyStdout = process.StandardOutput.BaseStream.CopyToAsync(stdoutBuffer, timeoutCts.Token);
        var copyStderr = process.StandardError.BaseStream.CopyToAsync(stderrBuffer, timeoutCts.Token);

        try
        {
            await Task.WhenAll(copyStdout, copyStderr, process.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // Process exited while killing.
            }

            throw;
        }

        var stdoutBytes = stdoutBuffer.ToArray();
        var stderrBytes = stderrBuffer.ToArray();

        return new CliProcessResult(
            process.ExitCode,
            stdoutBytes,
            stderrBytes,
            s_utf8NoBom.GetString(stdoutBytes),
            s_utf8NoBom.GetString(stderrBytes));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (Directory.Exists(SandboxRoot))
            {
                Directory.Delete(SandboxRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of test temp folder.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of test temp folder.
        }
    }

    private string EnsurePortableExecutableCopy()
    {
        var portableExecutable = Path.Combine(PortableAppDirectory, "winrack.exe");
        var portableMarker = Path.Combine(PortableAppDirectory, ".portable");
        if (File.Exists(portableExecutable) && File.Exists(portableMarker))
        {
            return portableExecutable;
        }

        Directory.CreateDirectory(PortableAppDirectory);

        string[] requiredFiles =
        [
            "winrack.exe",
            "winrack.deps.json",
            "winrack.runtimeconfig.json",
        ];

        foreach (var fileName in requiredFiles)
        {
            var source = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(source))
            {
                File.Copy(source, Path.Combine(PortableAppDirectory, fileName), overwrite: true);
            }
        }

        foreach (var dllPath in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            var dest = Path.Combine(PortableAppDirectory, Path.GetFileName(dllPath));
            File.Copy(dllPath, dest, overwrite: true);
        }

        string[] satelliteCultures = ["zh-CN", "zh-TW"];
        foreach (var culture in satelliteCultures)
        {
            var sourceDir = Path.Combine(AppContext.BaseDirectory, culture);
            if (!Directory.Exists(sourceDir))
            {
                continue;
            }

            var destDir = Path.Combine(PortableAppDirectory, culture);
            Directory.CreateDirectory(destDir);
            foreach (var satelliteFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
            {
                File.Copy(satelliteFile, Path.Combine(destDir, Path.GetFileName(satelliteFile)), overwrite: true);
            }
        }

        File.WriteAllText(portableMarker, string.Empty, s_utf8NoBom);
        return portableExecutable;
    }
}
