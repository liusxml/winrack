using System.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Foundation;

public sealed class ProcessRunnerAndEnvTests
{
    private static readonly string[] ExpectedWhitelistOrder =
    [
        "WINRACK_HOME",
        "WINRACK_ALLOW_CUSTOM_HOME",
        "SCOOP",
        "SCOOP_GLOBAL",
        "VFOX_HOME",
        "XDG_CONFIG_HOME",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "NO_PROXY",
        "NO_COLOR",
        "SSH_AUTH_SOCK",
    ];

    [Fact]
    public async Task Win32JobObjectMatchesWinNtStructSizesAndTerminatesAssignedProcess()
    {
        var expectedBasicSize = Environment.Is64BitProcess ? 64 : 48;
        var expectedExtendedSize = Environment.Is64BitProcess ? 144 : 112;

        Assert.Equal(expectedBasicSize, Win32JobObject.BasicLimitInformationStructSize);
        Assert.Equal(expectedExtendedSize, Win32JobObject.ExtendedLimitInformationStructSize);

        using var job = new Win32JobObject();
        Assert.False(job.TryAssignProcess(0));
        Assert.False(job.TryAssignProcess(-5));
        Assert.False(job.TryAssignProcess(int.MaxValue));

        using var invalidSafeHandle = new SafeProcessHandle(0, ownsHandle: false);
        Assert.False(job.TryAssignProcess(invalidSafeHandle));

        var startInfo = new ProcessStartInfo("cmd.exe", ["/c", "ping -n 6 127.0.0.1 >nul"]);
        using var child = Process.Start(startInfo)!;
        try
        {
            Assert.True(job.TryAssignProcess(child.SafeHandle));
            Assert.True(job.Terminate(9));

            await child.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(child.HasExited);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }

        job.Dispose();
        job.Dispose();
        Assert.False(job.TryAssignProcess(Environment.ProcessId));
        Assert.False(job.Terminate());
    }

    [Fact]
    public async Task CliWrapProcessRunnerKillsDescendantTreeOnCancelAndEnforcesShortTimeouts()
    {
        var runner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider());
        var grandchildPidSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        const string spawnGrandchildScript =
            "$c = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 30' -WindowStyle Hidden -PassThru; " +
            "[Console]::Out.WriteLine($c.Id); " +
            "Start-Sleep -Seconds 30";

        var trackedGrandchildPid = 0;
        var cancelTask = runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", spawnGrandchildScript],
                Timeout = TimeSpan.FromSeconds(20),
                UseFreshEnvironment = false,
                OnOutputLine = line =>
                {
                    if (!line.IsStandardError && int.TryParse(line.Text.Trim(), out var pid))
                    {
                        grandchildPidSource.TrySetResult(pid);
                    }
                },
            },
            cancelCts.Token);

        try
        {
            var receivedPid = await grandchildPidSource.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            trackedGrandchildPid = receivedPid;

            using (var grandchild = Process.GetProcessById(trackedGrandchildPid))
            {
                Assert.False(grandchild.HasExited);
            }

            await cancelCts.CancelAsync();

            var cancelledResult = await cancelTask;
            Assert.True(cancelledResult.TryGetFailure(out var cancelFailure));
            Assert.Equal(WinRackErrorCode.Cancelled, cancelFailure.Code);

            var terminatedDeadline = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(terminatedDeadline) < TimeSpan.FromSeconds(3) && IsProcessAlive(trackedGrandchildPid))
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.False(IsProcessAlive(trackedGrandchildPid));
        }
        finally
        {
            if (trackedGrandchildPid > 0)
            {
                TryKillProcess(trackedGrandchildPid);
            }
        }

        // Verify short timeout enforcement returns ProcessTimeout.
        var timeoutResult = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 10"],
                Timeout = TimeSpan.FromMilliseconds(200),
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);

        Assert.True(timeoutResult.TryGetFailure(out var timeoutFailure));
        Assert.Equal(WinRackErrorCode.ProcessTimeout, timeoutFailure.Code);
    }

    [Fact]
    public async Task CliWrapProcessRunnerValidatesRequestsTruncatesLargeOutputAndHandlesStdin()
    {
        var runner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider());

        Assert.True((await runner.RunAsync(new ProcessExecutionRequest { FilePath = "   " }, TestContext.Current.CancellationToken))
            .TryGetFailure(out var emptyPathFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, emptyPathFailure.Code);

        Assert.True((await runner.RunAsync(
                new ProcessExecutionRequest { FilePath = "cmd.exe", Timeout = TimeSpan.Zero },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var badTimeoutFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badTimeoutFailure.Code);

        Assert.True((await runner.RunAsync(
                new ProcessExecutionRequest { FilePath = "cmd.exe", LongCommandThresholdChars = 0 },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var badThresholdFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badThresholdFailure.Code);

        Assert.True((await runner.RunAsync(
                new ProcessExecutionRequest { FilePath = "cmd.exe", MaxCapturedOutputChars = 0 },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var badCapFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badCapFailure.Code);

        using var preCancelledCts = new CancellationTokenSource();
        await preCancelledCts.CancelAsync();
        Assert.True((await runner.RunAsync(new ProcessExecutionRequest { FilePath = "cmd.exe" }, preCancelledCts.Token))
            .TryGetFailure(out var cancelledFailure));
        Assert.Equal(WinRackErrorCode.Cancelled, cancelledFailure.Code);

        Assert.True((await runner.RunAsync(
                new ProcessExecutionRequest { FilePath = @"Z:\nonexistent\missing-binary-12345.exe", UseFreshEnvironment = false },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var launchFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, launchFailure.Code);

        // Bounded output cap must set OutputTruncated without pipe deadlock.
        var truncatedResult = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "cmd.exe",
                Arguments = ["/c", "for /L %i in (1,1,15) do @echo OUTPUT-LINE-%i-PADDING"],
                MaxCapturedOutputChars = 40,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(truncatedResult.TryGetSuccess(out var truncated));
        Assert.Equal(0, truncated.ExitCode);
        Assert.True(truncated.OutputTruncated);
        Assert.True(truncated.StandardOutput.Length <= 40);

        // Explicit stdin and stderr capture (with callback + WorkingDirectory) plus non-zero exit code.
        var stderrLines = new List<string>();
        var ioResult = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments =
                [
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    "$t=[Console]::In.ReadToEnd(); [Console]::Out.WriteLine('OUT:'+$t.Trim()); [Console]::Error.WriteLine('ERR:ok'); exit 7",
                ],
                WorkingDirectory = Environment.SystemDirectory,
                StandardInputText = "hello-stdin\n",
                UseFreshEnvironment = false,
                OnOutputLine = line =>
                {
                    if (line.IsStandardError)
                    {
                        stderrLines.Add(line.Text);
                    }
                },
            },
            TestContext.Current.CancellationToken);
        Assert.True(ioResult.TryGetSuccess(out var ioSuccess));
        Assert.Equal(7, ioSuccess.ExitCode);
        Assert.Equal("OUT:hello-stdin", ioSuccess.StandardOutput.Trim());
        Assert.Equal("ERR:ok", ioSuccess.StandardError.Trim());
        Assert.Contains("ERR:ok", stderrLines);
        Assert.True(ioSuccess.Duration >= TimeSpan.Zero);

        // Exact-newline truncation boundary hits remainingBudget <= 1 guard cleanly.
        var boundaryTruncResult = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "cmd.exe",
                Arguments = ["/c", "echo 1234567890& echo SECOND"],
                MaxCapturedOutputChars = 11,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(boundaryTruncResult.TryGetSuccess(out var boundaryTrunc));
        Assert.True(boundaryTrunc.OutputTruncated);

        // Huge single-line output without newlines must be bounded strictly below MaxStreamingLineChars and MaxCapturedOutputChars.
        var noNewlineHugeResult = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", "[Console]::Out.Write(('x' * 40000))"],
                MaxCapturedOutputChars = 64,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(noNewlineHugeResult.TryGetSuccess(out var noNewlineHuge));
        Assert.Equal(0, noNewlineHuge.ExitCode);
        Assert.True(noNewlineHuge.OutputTruncated);
        Assert.InRange(noNewlineHuge.StandardOutput.Length, 1, 64);
    }

    [Fact]
    public async Task CliWrapProcessRunnerUsesStdinFallbackForLongPowerShellCommands()
    {
        var runner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider());
        const string expectedUtf8Payload = "LONG_PS_MULTILINE_OK:caf\u00E9-\u6D4B\u8BD5";
        var longScript =
            $"{new string('#', 8500)}\n" +
            "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)\n" +
            "if ($true) {\n" +
            $"  $msg = '{expectedUtf8Payload}'\n" +
            "  [Console]::Out.WriteLine($msg)\n" +
            "}";

        var result = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-Command", longScript],
                EnableLongCommandStdinFallback = true,
                LongCommandThresholdChars = 8_000,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);

        Assert.True(result.TryGetSuccess(out var execution));
        Assert.Equal(0, execution.ExitCode);
        Assert.Equal(expectedUtf8Payload, execution.StandardOutput.Trim());

        // Case-sensitive caller dictionary with colliding case keys must merge safely without ArgumentException.
        var caseCollidingExtra = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["WINRACK_CASE"] = "first",
            ["winrack_case"] = "second",
        };
        var caseResult = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", "[Console]::Out.WriteLine($env:winrack_case)"],
                UseFreshEnvironment = false,
                AdditionalEnvironmentVariables = caseCollidingExtra,
            },
            TestContext.Current.CancellationToken);
        Assert.True(caseResult.TryGetSuccess(out var caseExec));
        Assert.Equal("second", caseExec.StandardOutput.Trim());

        // Non-PowerShell executables bypass stdin fallback even when exceeding threshold.
        var nonPs = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "cmd.exe",
                Arguments = ["/c", "echo NO_FALLBACK"],
                EnableLongCommandStdinFallback = true,
                LongCommandThresholdChars = 5,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(nonPs.TryGetSuccess(out var nonPsExec));
        Assert.Equal("NO_FALLBACK", nonPsExec.StandardOutput.Trim());

        // Existing -NoProfile / -NonInteractive flags are preserved during fallback rewriting.
        var existingFlags = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", "Write-Output 'EXISTING_FLAGS_OK'"],
                EnableLongCommandStdinFallback = true,
                LongCommandThresholdChars = 5,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(existingFlags.TryGetSuccess(out var flagsExec));
        Assert.Equal("EXISTING_FLAGS_OK", flagsExec.StandardOutput.Trim());

        // Guard clauses skip rewriting when -Command is missing, not at Count - 2, or has empty script.
        var trailingArgs = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", "Write-Output 'NOT_TAIL'", "extra"],
                EnableLongCommandStdinFallback = true,
                LongCommandThresholdChars = 5,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(trailingArgs.TryGetSuccess(out var trailingExec));
        Assert.Contains("NOT_TAIL", trailingExec.StandardOutput, StringComparison.Ordinal);

        var emptyCommand = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", string.Empty],
                EnableLongCommandStdinFallback = true,
                LongCommandThresholdChars = 5,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(emptyCommand.IsSuccess);

        var versionOnly = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Version"],
                EnableLongCommandStdinFallback = true,
                LongCommandThresholdChars = 5,
                UseFreshEnvironment = false,
            },
            TestContext.Current.CancellationToken);
        Assert.True(versionOnly.IsSuccess);
    }

    [Fact]
    public async Task Win32EnvironmentAndFreshProviderEnforceWhitelistAndStripStaleVars()
    {
        var realFreshBlock = Win32EnvironmentInterop.ReadFreshUserEnvironmentBlock();
        Assert.NotEmpty(realFreshBlock);
        Assert.True(realFreshBlock.ContainsKey("Path") || realFreshBlock.ContainsKey("SystemRoot"));

        var defaultProvider = new Win32FreshEnvironmentProvider();
        Assert.NotEmpty(defaultProvider.GetFreshEnvironment());
        Assert.NotEmpty(defaultProvider.BuildChildEnvironmentOverrides());

        var parsed = Win32EnvironmentInterop.ParseEnvironmentEntries(
            "=C:=C:\\temp\0FOO=bar=baz\0EMPTY=\0MALFORMED_LINE\0\0".AsSpan());
        Assert.Equal(2, parsed.Count);
        Assert.False(parsed.ContainsKey("=C:"));
        Assert.Equal("bar=baz", parsed["FOO"]);
        Assert.Equal(string.Empty, parsed["EMPTY"]);

        Assert.Equal(ExpectedWhitelistOrder, Win32FreshEnvironmentProvider.WhitelistedProcessVariables);

        var freshRegistry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Path"] = @"C:\Registry\Path",
            ["HTTP_PROXY"] = "http://reg-proxy:8080",
            ["UNMODIFIED_SYS"] = "sys-value",
        };
        var pollutedParent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Path"] = @"C:\Polluted\Parent\Path",
            ["STALE_PARENT_VAR"] = "should-be-removed",
            ["HTTP_PROXY"] = "http://cli-proxy:3128",
            ["HTTPS_PROXY"] = "http://cli-proxy:3129",
            ["NO_PROXY"] = "localhost,127.0.0.1",
            ["NO_COLOR"] = "1",
            ["WINRACK_HOME"] = @"D:\sandbox-home",
            ["WINRACK_ALLOW_CUSTOM_HOME"] = "1",
            ["SCOOP"] = @"D:\scoop",
            ["SCOOP_GLOBAL"] = @"D:\scoop-global",
            ["VFOX_HOME"] = @"D:\vfox",
            ["XDG_CONFIG_HOME"] = @"D:\xdg",
            ["SSH_AUTH_SOCK"] = @"\\.\pipe\openssh-ssh-agent",
        };

        var fakeProvider = new Win32FreshEnvironmentProvider(() => freshRegistry, () => pollutedParent);
        var merged = fakeProvider.GetFreshEnvironment();
        Assert.Equal(@"C:\Registry\Path", merged["Path"]);
        Assert.Equal("sys-value", merged["UNMODIFIED_SYS"]);
        Assert.False(merged.ContainsKey("STALE_PARENT_VAR"));
        Assert.Equal("http://cli-proxy:3128", merged["HTTP_PROXY"]);
        Assert.Equal("1", merged["WINRACK_ALLOW_CUSTOM_HOME"]);
        Assert.Equal(@"D:\sandbox-home", merged["WINRACK_HOME"]);
        Assert.Equal(@"D:\scoop", merged["SCOOP"]);
        Assert.Equal(@"D:\vfox", merged["VFOX_HOME"]);

        var overrides = fakeProvider.BuildChildEnvironmentOverrides();
        Assert.Null(overrides["STALE_PARENT_VAR"]);
        Assert.Equal("http://cli-proxy:3128", overrides["HTTP_PROXY"]);

        // Verify UseFreshEnvironment in CliWrapProcessRunner clears stale non-whitelisted parent vars on real child launch.
        const string staleEnvKey = "WINRACK_TEST_STALE_PARENT_VAR";
        var realFreshWithFakeStaleParent = new Win32FreshEnvironmentProvider(
            Win32EnvironmentInterop.ReadFreshUserEnvironmentBlock,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [staleEnvKey] = "polluted",
                ["NO_COLOR"] = "1",
            });
        var runner = new CliWrapProcessRunner(realFreshWithFakeStaleParent);

        var childResult = await runner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = "powershell.exe",
                Arguments =
                [
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    $"\"[$($env:{staleEnvKey})|$($env:NO_COLOR)]\"",
                ],
                AdditionalEnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["WINRACK_EXTRA_TEST"] = "added",
                },
            },
            TestContext.Current.CancellationToken);

        Assert.True(childResult.TryGetSuccess(out var childExec));
        Assert.Equal("[|1]", childExec.StandardOutput.Trim());
    }

    [Fact]
    public void AnsiLogParserStripsEscapesNormalizesCarriageReturnsAndParsesSgrTones()
    {
        Assert.Equal(string.Empty, AnsiLogParser.StripAnsi(string.Empty));
        Assert.Empty(AnsiLogParser.ParseSegments(string.Empty));

        const string rawProgress = "10%\r\x1B[32;1mDone\x1B[0m\r\nNext \x1B]0;Window Title\x07line";
        Assert.Equal("Done\nNext line", AnsiLogParser.StripAnsi(rawProgress));
        Assert.Equal("alpha\nbeta", AnsiLogParser.StripAnsi("alpha\r\nbeta"));
        Assert.Equal("keep\n", AnsiLogParser.StripAnsi("discard\rkeep\r\n\r"));

        const string styledText =
            "\x1B[90mmuted \x1B[31merr \x1B[32mok \x1B[33mwarn \x1B[36minfo \x1B[1mbold \x1B[22mplain " +
            "\x1B[38;5;196mx256 \x1B[38;2;255;1;2mxrgb \x1B[38m\x1B[999m\x1B[2J\x1B[?25h\x1B[35mpurple \x1B[;0mreset \x1B[mtail";

        var segments = AnsiLogParser.ParseSegments(styledText);
        Assert.Contains(segments, s => s.Text == "muted " && s.Tone == AnsiTextTone.Muted && !s.IsBold);
        Assert.Contains(segments, s => s.Text == "err " && s.Tone == AnsiTextTone.Error);
        Assert.Contains(segments, s => s.Text == "ok " && s.Tone == AnsiTextTone.Success);
        Assert.Contains(segments, s => s.Text == "warn " && s.Tone == AnsiTextTone.Warning);
        Assert.Contains(segments, s => s.Text == "info " && s.Tone == AnsiTextTone.Info && !s.IsBold);
        Assert.Contains(segments, s => s.Text == "bold " && s.Tone == AnsiTextTone.Info && s.IsBold);
        Assert.Contains(segments, s => s.Text == "plain x256 xrgb " && s.Tone == AnsiTextTone.Info && !s.IsBold);
        Assert.Contains(segments, s => s.Text == "purple reset tail" && s.Tone == AnsiTextTone.Default && !s.IsBold);

        // SGR state must persist across \r progress overwrites, control-only trailing \r preserves text, and ESC(B is stripped.
        var overwriteSegments = AnsiLogParser.ParseSegments("\x1B[31mworking\rfailed");
        var overwriteSegment = Assert.Single(overwriteSegments);
        Assert.Equal("failed", overwriteSegment.Text);
        Assert.Equal(AnsiTextTone.Error, overwriteSegment.Tone);

        Assert.Equal("Done", AnsiLogParser.StripAnsi("Done\r\x1B[0m"));
        Assert.Equal("ab", AnsiLogParser.StripAnsi("a\x1B(Bb"));
        Assert.Equal("abc", AnsiLogParser.StripAnsi("a\u001B7b\u001B8c"));
        Assert.Equal("abc", Assert.Single(AnsiLogParser.ParseSegments("a\u001B7b\u001B8c")).Text);
        Assert.Equal("ab", AnsiLogParser.StripAnsi("a\u001BP$qm\u001B\\b"));
        Assert.Equal("ab", Assert.Single(AnsiLogParser.ParseSegments("a\u001BP$qm\u001B\\b")).Text);
        Assert.Equal("ab", AnsiLogParser.StripAnsi("a\u001BXsos\u001B\\b"));
        Assert.Equal("ab", AnsiLogParser.StripAnsi("a\u001B^pm\u001B\\b"));
        Assert.Equal("ab", AnsiLogParser.StripAnsi("a\u001B_apc\u001B\\b"));
        Assert.Equal("ab", AnsiLogParser.StripAnsi("a\u001BPfoo\u001Bbar\u001B\\b"));
        Assert.Equal("beforeafter", AnsiLogParser.StripAnsi("before\u001B]0;one\ntwo\u0007after"));
        Assert.Equal("beforeafter", Assert.Single(AnsiLogParser.ParseSegments("before\u001B]0;one\ntwo\u0007after")).Text);
    }

    [Fact]
    public void Win32ShellIconExtractorExtractsManagedBgra32PixelsAndHandlesInvalidPaths()
    {
        Assert.Null(Win32ShellIconExtractor.TryExtractIcon("   "));
        Assert.Null(Win32ShellIconExtractor.TryExtractIcon("Z:\\missing-winrack-file-99999.exe"));
        Assert.Null(Win32ShellIconExtractor.TryExtractIcon("C:\\bad\0path.exe"));

        var notepadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
        var largeIcon = Win32ShellIconExtractor.TryExtractIcon(notepadPath, smallIcon: false);
        Assert.NotNull(largeIcon);
        Assert.InRange(largeIcon.Width, 16, 256);
        Assert.InRange(largeIcon.Height, 16, 256);
        Assert.Equal(largeIcon.Width * largeIcon.Height * 4, largeIcon.Bgra32Pixels.Length);
        Assert.Contains(largeIcon.Bgra32Pixels.Where((_, idx) => idx % 4 == 3), alpha => alpha > 0);

        var smallIcon = Win32ShellIconExtractor.TryExtractIcon(notepadPath, smallIcon: true);
        Assert.NotNull(smallIcon);
        Assert.InRange(smallIcon.Width, 16, 128);
        Assert.Equal(smallIcon.Width * smallIcon.Height * 4, smallIcon.Bgra32Pixels.Length);

        using var sandbox = new IsolatedWinRackSandbox();
        var folderIcon = Win32ShellIconExtractor.TryExtractIcon(sandbox.RootDirectory, smallIcon: false);
        Assert.NotNull(folderIcon);
        Assert.Equal(folderIcon.Width * folderIcon.Height * 4, folderIcon.Bgra32Pixels.Length);

        var monoIcoPath = Path.Combine(sandbox.RootDirectory, "mono16.ico");
        WriteMonochrome16x16Icon(monoIcoPath);
        var monoIcon = Win32ShellIconExtractor.TryExtractIcon(monoIcoPath, smallIcon: true);
        Assert.NotNull(monoIcon);
        Assert.Equal(monoIcon.Width * monoIcon.Height * 4, monoIcon.Bgra32Pixels.Length);

        var color24IcoPath = Path.Combine(sandbox.RootDirectory, "color24.ico");
        WriteColor24Bit16x16Icon(color24IcoPath);
        var color24Icon = Win32ShellIconExtractor.TryExtractIcon(color24IcoPath, smallIcon: false);
        Assert.NotNull(color24Icon);
        Assert.Equal(color24Icon.Width * color24Icon.Height * 4, color24Icon.Bgra32Pixels.Length);
    }

    private static void WriteMonochrome16x16Icon(string path)
    {
        // 16x16 1bpp DIB: ICONDIR (6) + ICONDIRENTRY (16) + BITMAPINFOHEADER (40) + 2 palette (8) + XOR (64) + AND (64)
        var bytes = new byte[6 + 16 + 40 + 8 + 64 + 64];
        bytes[2] = 1; // type = icon
        bytes[4] = 1; // image count = 1
        bytes[6] = 16; // width
        bytes[7] = 16; // height
        bytes[8] = 2; // color count
        bytes[12] = 1; // planes
        bytes[14] = 1; // bit count
        BitConverter.TryWriteBytes(bytes.AsSpan(14 + 4), 40 + 8 + 64 + 64); // bytesInRes
        BitConverter.TryWriteBytes(bytes.AsSpan(18), 22); // imageOffset

        var hdr = bytes.AsSpan(22);
        BitConverter.TryWriteBytes(hdr, 40); // biSize
        BitConverter.TryWriteBytes(hdr[4..], 16); // biWidth
        BitConverter.TryWriteBytes(hdr[8..], 32); // biHeight (XOR + AND)
        BitConverter.TryWriteBytes(hdr[12..], (ushort)1); // biPlanes
        BitConverter.TryWriteBytes(hdr[14..], (ushort)1); // biBitCount
        bytes[62 + 4] = 0xFF;
        bytes[62 + 5] = 0xFF;
        bytes[62 + 6] = 0xFF; // palette[1] = white
        // Half opaque black XOR, half transparent AND mask.
        Array.Fill(bytes, (byte)0x0F, 22 + 48 + 64, 64);
        Array.Fill(bytes, (byte)0x55, 22 + 48, 64);
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteColor24Bit16x16Icon(string path)
    {
        // 16x16 24bpp DIB: ICONDIR (6) + ICONDIRENTRY (16) + BITMAPINFOHEADER (40) + XOR (16*16*3=768) + AND (64)
        const int imageSize = 40 + 768 + 64;
        var bytes = new byte[22 + imageSize];
        bytes[2] = 1;
        bytes[4] = 1;
        bytes[6] = 16;
        bytes[7] = 16;
        bytes[12] = 1;
        bytes[14] = 24;
        BitConverter.TryWriteBytes(bytes.AsSpan(14), imageSize);
        BitConverter.TryWriteBytes(bytes.AsSpan(18), 22);

        var hdr = bytes.AsSpan(22);
        BitConverter.TryWriteBytes(hdr, 40);
        BitConverter.TryWriteBytes(hdr[4..], 16);
        BitConverter.TryWriteBytes(hdr[8..], 32);
        BitConverter.TryWriteBytes(hdr[12..], (ushort)1);
        BitConverter.TryWriteBytes(hdr[14..], (ushort)24);
        Array.Fill(bytes, (byte)0x80, 22 + 40, 768);
        Array.Fill(bytes, (byte)0xF0, 22 + 40 + 768, 64);
        File.WriteAllBytes(path, bytes);
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void TryKillProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Process already terminated cleanly.
        }
    }
}
