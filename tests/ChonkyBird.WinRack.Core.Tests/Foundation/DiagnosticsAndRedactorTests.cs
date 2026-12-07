using System.Net;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Foundation;

public sealed partial class DiagnosticsAndRedactorTests
{
    [Fact]
    public void SensitiveDataRedactorMasksProxyCredentialsTokensAndSecrets()
    {
        const string input =
            "proxy=http://alice:SuperSecret99@127.0.0.1:7890 " +
            "bare=bob:pass123@proxy.local:8080 " +
            "Authorization: Bearer abcdef1234567890 " +
            "Authorization: Basic dXNlcjpwYXNz " +
            "{\"tokenHex\":\"deadbeef00112233\",\"password\":\"hiddenPwd\"} " +
            "api_key=key_secret_98765 " +
            "ghp_123456789012345678901234567890 " +
            "github_pat_123456789012345678901234567890 " +
            "url=https://winrack.chonkybird.com/docs";

        var redacted = SensitiveDataRedactor.Redact(input);

        Assert.DoesNotContain("SuperSecret99", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("alice:", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("bob:pass123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdef1234567890", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNz", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("deadbeef00112233", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("hiddenPwd", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("key_secret_98765", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_123456", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("github_pat_123456", redacted, StringComparison.Ordinal);

        Assert.Contains("http://***:***@127.0.0.1:7890", redacted, StringComparison.Ordinal);
        Assert.Contains("***:***@proxy.local:8080", redacted, StringComparison.Ordinal);
        Assert.Contains("https://winrack.chonkybird.com/docs", redacted, StringComparison.Ordinal);
        Assert.Null(SensitiveDataRedactor.Redact(null));
    }

    [Fact]
    public void SensitiveDataRedactorAnonymizesUserProfileWithAllSlashVariants()
    {
        const string userProfile = @"C:\Users\Alice";
        const string text = @"win=C:\Users\Alice\scoop unix=c:/users/alice/vfox json=C:\\Users\\Alice\\logs";

        var anonymized = SensitiveDataRedactor.AnonymizeUserProfile(text, userProfile);

        Assert.DoesNotContain("Alice", anonymized, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("win=<USERPROFILE>\\scoop unix=<USERPROFILE>/vfox json=<USERPROFILE>\\\\logs", anonymized);
        Assert.Equal(string.Empty, SensitiveDataRedactor.Redact(string.Empty));
        Assert.Equal("unchanged", SensitiveDataRedactor.AnonymizeUserProfile("unchanged", string.Empty));
    }

    [Fact]
    public void PerRoleRollingFileLoggerRollsOverAtSizeLimitRedactsSecretsAndPrunesOldLogs()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);

        using (var provider = new PerRoleRollingFileLoggerProvider(
            pathProvider,
            ProcessRole.Cli,
            sandbox.TimeProvider,
            minLevel: LogLevel.Information,
            maxFileSizeBytes: 180,
            retentionDays: 7))
        {
            var logger = provider.CreateLogger("WinRack.Test");
            using (logger.BeginScope("ScopeA"))
            {
                LogDebugText(logger, "Should be filtered out by minLevel");
                LogInfoText(logger, "Connecting via http://u1:p123word@127.0.0.1:8888");
                LogWarnText(logger, "Second line exceeding 180 bytes to force sequential file rollover token=topsecretvalue");
                LogErrorText(logger, new InvalidOperationException("token=exSecret"), "Failure occurred");
                LogCriticalText(logger, "Critical event");
            }

            provider.Flush(flushToDisk: true);
            Assert.NotEmpty(provider.GetActiveLogFilePath());
        }

        using (var guiProvider = new PerRoleRollingFileLoggerProvider(pathProvider, ProcessRole.Gui, sandbox.TimeProvider, minLevel: LogLevel.Trace))
        {
            var guiLogger = guiProvider.CreateLogger("WinRack.Gui");
            LogTraceText(guiLogger, "Trace event");
            Assert.Contains("winrack-gui-", guiProvider.GetActiveLogFilePath(), StringComparison.Ordinal);
        }

        var dayOneFiles = Directory.GetFiles(pathProvider.LogsDirectory, "winrack-cli-20261208*.log");
        Assert.True(dayOneFiles.Length >= 2);
        var combinedContent = string.Join('\n', dayOneFiles.Select(File.ReadAllText));
        Assert.DoesNotContain("Should be filtered", combinedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("p123word", combinedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecretvalue", combinedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("exSecret", combinedContent, StringComparison.Ordinal);
        Assert.Contains("http://***:***@127.0.0.1:8888", combinedContent, StringComparison.Ordinal);

        sandbox.TimeProvider.Advance(TimeSpan.FromDays(8));

        using (var rolledDayProvider = new PerRoleRollingFileLoggerProvider(
            pathProvider,
            ProcessRole.Cli,
            sandbox.TimeProvider,
            retentionDays: 7))
        {
            var logger = rolledDayProvider.CreateLogger("WinRack.Test");
            LogInfoText(logger, "Fresh log day");
        }

        Assert.Empty(Directory.GetFiles(pathProvider.LogsDirectory, "winrack-cli-20261208*.log"));
        Assert.Single(Directory.GetFiles(pathProvider.LogsDirectory, "winrack-cli-20261216.log"));
    }

    [Fact]
    public async Task JsonlAuditLogWriterWritesPerRoleShardsRedactsFieldsPrunesOldMonthsAndReadsMergedDescending()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);

        using var guiWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        Assert.Empty(await guiWriter.ReadMergedAsync(cancellationToken: ct));

        using var cliWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Cli, sandbox.TimeProvider);
        using var uacWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Uac, sandbox.TimeProvider);

        foreach (var role in Enum.GetValues<ProcessRole>())
        {
            var json = JsonSerializer.Serialize(role, FoundationJsonContext.Default.ProcessRole);
            Assert.Equal(role, JsonSerializer.Deserialize(json, FoundationJsonContext.Default.ProcessRole));
        }

        foreach (var outcome in Enum.GetValues<AuditOutcome>())
        {
            var json = JsonSerializer.Serialize(outcome, FoundationJsonContext.Default.AuditOutcome);
            Assert.Equal(outcome, JsonSerializer.Deserialize(json, FoundationJsonContext.Default.AuditOutcome));
        }

        var t0 = sandbox.TimeProvider.GetUtcNow();
        await Task.WhenAll(
            guiWriter.WriteAsync(new AuditLogEntry(t0, ProcessRole.Gui, "settings.save", "http://user:pw@proxy", AuditOutcome.Success, WinRackErrorCode.None, "token=abc123"), ct),
            cliWriter.WriteAsync(new AuditLogEntry(t0.AddSeconds(5), ProcessRole.Cli, "env-check", "sandbox", AuditOutcome.Success, WinRackErrorCode.None), ct),
            uacWriter.WriteAsync(new AuditLogEntry(t0.AddSeconds(10), ProcessRole.Uac, "baseline.longpaths", "HKLM", AuditOutcome.Rejected, WinRackErrorCode.ElevationDenied), ct));

        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202612.jsonl")));
        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-cli-202612.jsonl")));
        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-uac-202612.jsonl")));

        var guiRaw = await File.ReadAllTextAsync(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202612.jsonl"), ct);
        Assert.DoesNotContain("user:pw", guiRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", guiRaw, StringComparison.Ordinal);

        await File.AppendAllTextAsync(Path.Combine(pathProvider.AuditDirectory, "audit-cli-202612.jsonl"), "{truncated_partial_json\n", ct);

        var merged = await guiWriter.ReadMergedAsync(limit: 2, ct);
        Assert.Equal(2, merged.Count);
        Assert.Equal(ProcessRole.Uac, merged[0].Role);
        Assert.Equal(ProcessRole.Cli, merged[1].Role);

        sandbox.TimeProvider.Advance(TimeSpan.FromDays(400));
        await guiWriter.WriteAsync(new AuditLogEntry(sandbox.TimeProvider.GetUtcNow(), ProcessRole.Gui, "cleanup", "old-shards", AuditOutcome.Success, WinRackErrorCode.None), ct);

        Assert.False(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202612.jsonl")));
        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202801.jsonl")));
    }

    [Fact]
    public void GlobalExceptionRecorderWritesToPrimaryLogAndFallsBackToTempAndTextWriterWhenUnwritable()
    {
        using var primarySandbox = new IsolatedWinRackSandbox();
        var primaryPaths = primarySandbox.CreatePathProvider(allowCustomHome: true);
        var primaryRecorder = new GlobalExceptionRecorder(
            primaryPaths,
            ProcessRole.Gui,
            primarySandbox.TimeProvider,
            primarySandbox.FallbackTempDirectory);

        var writtenPrimary = primaryRecorder.RecordException(new InvalidOperationException("secret=mySecret1"), "App.Unhandled");
        Assert.NotNull(writtenPrimary);
        Assert.True(File.Exists(writtenPrimary));
        var primaryContent = File.ReadAllText(writtenPrimary);
        Assert.DoesNotContain("mySecret1", primaryContent, StringComparison.Ordinal);
        Assert.Contains("secret=***", primaryContent, StringComparison.Ordinal);

        using var tempSandbox = new IsolatedWinRackSandbox();
        var blockedPrimaryPaths = tempSandbox.CreatePathProvider(allowCustomHome: true);
        Directory.CreateDirectory(blockedPrimaryPaths.DataRoot);
        File.WriteAllText(blockedPrimaryPaths.LogsDirectory, "file-blocking-logs-dir");

        var tempRecorder = new GlobalExceptionRecorder(
            blockedPrimaryPaths,
            ProcessRole.Uac,
            tempSandbox.TimeProvider,
            tempSandbox.FallbackTempDirectory);

        var writtenTemp = tempRecorder.RecordException(new InvalidOperationException("token=crashSecret"), "Uac.TopLevel");
        Assert.NotNull(writtenTemp);
        Assert.StartsWith(tempSandbox.FallbackTempDirectory, writtenTemp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("crashSecret", File.ReadAllText(writtenTemp), StringComparison.Ordinal);

        Directory.Delete(tempSandbox.FallbackTempDirectory, recursive: true);
        File.WriteAllText(tempSandbox.FallbackTempDirectory, "file-blocking-temp-dir");

        using var stderrWriter = new StringWriter();
        var streamRecorder = new GlobalExceptionRecorder(
            blockedPrimaryPaths,
            ProcessRole.Cli,
            tempSandbox.TimeProvider,
            tempSandbox.FallbackTempDirectory,
            stderrWriter);

        var streamResult = streamRecorder.RecordException(new InvalidOperationException("password=lastResortSecret"), "Cli.TopLevel");
        Assert.Null(streamResult);
        var captured = stderrWriter.ToString();
        Assert.Contains("Cli.TopLevel", captured, StringComparison.Ordinal);
        Assert.DoesNotContain("lastResortSecret", captured, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitHubReleaseUpdateCheckerDetectsNewerStableVersionWithoutDeviceFingerprints()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        Uri? capturedUri = null;
        var hasCookieHeader = false;
        var hasWinRackUserAgent = false;

        using var handler = new StubHttpMessageHandler(request =>
        {
            capturedUri = request.RequestUri;
            hasCookieHeader = request.Headers.Contains("Cookie");
            hasWinRackUserAgent = request.Headers.UserAgent.Any(ua => ua.Product?.Name == "WinRack");
            const string json = """
                {
                  "tag_name": "v1.4.0",
                  "html_url": "https://github.com/liusxml/winrack/releases/tag/v1.4.0",
                  "prerelease": false,
                  "draft": false,
                  "published_at": "2026-12-08T10:00:00Z"
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        using var checker = new GitHubReleaseUpdateChecker(handler, timeProvider: sandbox.TimeProvider);
        var result = await checker.CheckForUpdatesAsync("1.0.0", ct);

        Assert.True(result.IsSuccess);
        Assert.True(result.TryGetValue(out var update));
        Assert.True(update.IsUpdateAvailable);
        Assert.Equal("1.0.0", update.CurrentVersion);
        Assert.Equal("1.4.0", update.LatestVersion);
        Assert.Equal(new Uri("https://github.com/liusxml/winrack/releases/tag/v1.4.0"), update.ReleaseUri);

        Assert.Equal(GitHubReleaseUpdateChecker.DefaultLatestReleaseUri, capturedUri);
        Assert.False(hasCookieHeader);
        Assert.True(hasWinRackUserAgent);
    }

    [Fact]
    public async Task GitHubReleaseUpdateCheckerReportsUpToDateAndHandlesPrereleaseComparison()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var dtoJson = JsonSerializer.Serialize(
            new GitHubReleaseDto("v1.4.0", new Uri("https://github.com/liusxml/winrack/releases/tag/v1.4.0"), false, false, sandbox.TimeProvider.GetUtcNow()),
            FoundationJsonContext.Default.GitHubReleaseDto);
        Assert.Contains("v1.4.0", dtoJson, StringComparison.Ordinal);

        using var defaultChecker = new GitHubReleaseUpdateChecker();
        Assert.NotNull(defaultChecker);

        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"tag_name":"v1.4.0+build.9","html_url":"https://github.com/liusxml/winrack/releases/tag/v1.4.0","prerelease":false,"draft":false}""",
                Encoding.UTF8,
                "application/json"),
        });

        using var checker = new GitHubReleaseUpdateChecker(handler, timeProvider: sandbox.TimeProvider);

        var same = await checker.CheckForUpdatesAsync("1.4.0", ct);
        Assert.True(same.TryGetValue(out var sameInfo));
        Assert.False(sameInfo.IsUpdateAvailable);

        var twoPart = await checker.CheckForUpdatesAsync("1.4", ct);
        Assert.True(twoPart.TryGetValue(out var twoPartInfo));
        Assert.False(twoPartInfo.IsUpdateAvailable);

        var newerLocal = await checker.CheckForUpdatesAsync("2.0.0", ct);
        Assert.True(newerLocal.TryGetValue(out var newerInfo));
        Assert.False(newerInfo.IsUpdateAvailable);

        var preToStable = await checker.CheckForUpdatesAsync("1.4.0-rc.1", ct);
        Assert.True(preToStable.TryGetValue(out var preInfo));
        Assert.True(preInfo.IsUpdateAvailable);

        using var preHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"tag_name":"V1.5.0-beta.2","html_url":"https://github.com/liusxml/winrack/releases/tag/v1.5.0","prerelease":false,"draft":false}""",
                Encoding.UTF8,
                "application/json"),
        });
        using var preChecker = new GitHubReleaseUpdateChecker(preHandler, timeProvider: sandbox.TimeProvider);
        var preCompare1 = await preChecker.CheckForUpdatesAsync("1.5.0-alpha.1", ct);
        Assert.True(preCompare1.TryGetValue(out var cmp1) && cmp1.IsUpdateAvailable);
        var preCompare2 = await preChecker.CheckForUpdatesAsync("1.5.0-1", ct);
        Assert.True(preCompare2.TryGetValue(out var cmp2) && cmp2.IsUpdateAvailable);
        var preCompare3 = await preChecker.CheckForUpdatesAsync("1.5.0", ct);
        Assert.True(preCompare3.TryGetValue(out var cmp3) && !cmp3.IsUpdateAvailable);
    }

    [Fact]
    public async Task GitHubReleaseUpdateCheckerHandlesInvalidInputsDraftsHttpErrorsTimeoutsAndCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();

        using (var noopHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        using (var validationChecker = new GitHubReleaseUpdateChecker(noopHandler, timeProvider: sandbox.TimeProvider))
        {
            var invalid = await validationChecker.CheckForUpdatesAsync("not-a-semver", ct);
            Assert.True(invalid.TryGetFailure(out var failure));
            Assert.Equal(WinRackErrorCode.ValidationFailed, failure.Code);
        }

        var payloads = new Queue<Func<HttpResponseMessage>>(
        [
            () => new HttpResponseMessage(HttpStatusCode.NotFound),
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tag_name":"v1.5.0","html_url":"https://github.com/liusxml/winrack/releases/tag/v1.5.0","prerelease":false,"draft":true}""", Encoding.UTF8, "application/json"),
            },
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tag_name":"v1.5.0-beta.1","html_url":"https://github.com/liusxml/winrack/releases/tag/v1.5.0-beta.1","prerelease":true,"draft":false}""", Encoding.UTF8, "application/json"),
            },
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{bad json", Encoding.UTF8, "application/json"),
            },
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tag_name":"invalid","html_url":"https://github.com/liusxml/winrack/releases/tag/v1.5.0","prerelease":false,"draft":false}""", Encoding.UTF8, "application/json"),
            },
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tag_name":"v1.5.0","html_url":"ftp://example.com/file","prerelease":false,"draft":false}""", Encoding.UTF8, "application/json"),
            },
            () => throw new HttpRequestException("Simulated network error"),
        ]);

        using (var errorHandler = new StubHttpMessageHandler(_ => payloads.Dequeue()()))
        using (var checker = new GitHubReleaseUpdateChecker(errorHandler, timeProvider: sandbox.TimeProvider))
        {
            for (var i = 0; i < 7; i++)
            {
                var res = await checker.CheckForUpdatesAsync("1.0.0", ct);
                Assert.True(res.TryGetFailure(out var failure));
                Assert.Equal(WinRackErrorCode.NetworkError, failure.Code);
            }
        }

        using var timeoutHandler = new StubHttpMessageHandler(_ =>
        {
            sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(11));
            throw new TaskCanceledException("Simulated timeout");
        });
        using (var timeoutChecker = new GitHubReleaseUpdateChecker(timeoutHandler, timeProvider: sandbox.TimeProvider))
        {
            var timeoutRes = await timeoutChecker.CheckForUpdatesAsync("1.0.0", ct);
            Assert.True(timeoutRes.TryGetFailure(out var timeoutFailure));
            Assert.Equal(WinRackErrorCode.NetworkError, timeoutFailure.Code);
        }

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var cancelHandler = new StubHttpMessageHandler(_ => throw new TaskCanceledException("Cancelled"));
        using (var cancelChecker = new GitHubReleaseUpdateChecker(cancelHandler, timeProvider: sandbox.TimeProvider))
        {
            var cancelRes = await cancelChecker.CheckForUpdatesAsync("1.0.0", cts.Token);
            Assert.True(cancelRes.TryGetFailure(out var cancelFailure));
            Assert.Equal(WinRackErrorCode.Cancelled, cancelFailure.Code);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Trace, Message = "{Message}")]
    private static partial void LogTraceText(ILogger logger, string message);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Message}")]
    private static partial void LogDebugText(ILogger logger, string message);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "{Message}")]
    private static partial void LogInfoText(ILogger logger, string message);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "{Message}")]
    private static partial void LogWarnText(ILogger logger, string message);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "{Message}")]
    private static partial void LogErrorText(ILogger logger, Exception exception, string message);

    [LoggerMessage(EventId = 6, Level = LogLevel.Critical, Message = "{Message}")]
    private static partial void LogCriticalText(ILogger logger, string message);

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }
}
