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
            "Authorization: Basic YTpi " +
            "{\"tokenHex\":\"deadbeef00112233\",\"password\":\"escaped\\\"Secret123\",\"\\u0070assword\":\"unicodeKeySecret\"} " +
            "{\"message\":\"Failed to parse \"password\":\"mixedMalformedSecret\"} " +
            "{\"\\uD800\":\"x\",\"password\":\"afterBadSurrogateSecret\"} " +
            "{\"a\\\"b\\\"c\\\"d\":\"v\",\"password\":\"afterEscapedQuotesKeySecret\"} " +
            "token=\"quoted secret value\" " +
            "api_key='single quoted secret' " +
            "api_key=key_secret_98765 " +
            "ghp_123456789012345678901234567890 " +
            "github_pat_123456789012345678901234567890 " +
            "tokenOnly=https://tokensecret@proxy.internal/path " +
            "url=https://winrack.chonkybird.com/docs";

        var redacted = SensitiveDataRedactor.Redact(input);

        Assert.DoesNotContain("SuperSecret99", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("alice:", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("bob:pass123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdef1234567890", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNz", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("YTpi", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("deadbeef00112233", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("unicodeKeySecret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("mixedMalformedSecret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("afterBadSurrogateSecret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("afterEscapedQuotesKeySecret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("quoted secret value", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("single quoted secret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("key_secret_98765", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_123456", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("github_pat_123456", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("tokensecret", redacted, StringComparison.Ordinal);

        Assert.Contains("http://***:***@127.0.0.1:7890", redacted, StringComparison.Ordinal);
        Assert.Contains("***:***@proxy.local:8080", redacted, StringComparison.Ordinal);
        Assert.Contains("https://***@proxy.internal/path", redacted, StringComparison.Ordinal);
        Assert.Contains("Authorization: Basic ***", redacted, StringComparison.Ordinal);
        Assert.Contains("\"password\":\"***\"", redacted, StringComparison.Ordinal);
        Assert.Contains("\"\\u0070assword\":\"***\"", redacted, StringComparison.Ordinal);
        Assert.Contains("\"\\uD800\":\"x\"", redacted, StringComparison.Ordinal);
        Assert.Contains("\"a\\\"b\\\"c\\\"d\":\"v\"", redacted, StringComparison.Ordinal);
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

            var activeAfterRollover = provider.GetActiveLogFilePath();
            Assert.Matches(@"-\d{3}\.log$", activeAfterRollover);
            Assert.NotEqual(Path.Combine(pathProvider.LogsDirectory, "winrack-cli-20261208.log"), activeAfterRollover);
            provider.Flush(flushToDisk: true);
            Assert.Equal(activeAfterRollover, provider.GetActiveLogFilePath());
        }

        using (var guiProvider = new PerRoleRollingFileLoggerProvider(pathProvider, ProcessRole.Gui, sandbox.TimeProvider, minLevel: LogLevel.Trace))
        {
            var guiLogger = guiProvider.CreateLogger("WinRack.Gui");
            LogTraceText(guiLogger, "Trace event");
            Assert.Contains("winrack-gui-", guiProvider.GetActiveLogFilePath(), StringComparison.Ordinal);
        }

        using (var secondCliProvider = new PerRoleRollingFileLoggerProvider(
            pathProvider,
            ProcessRole.Cli,
            sandbox.TimeProvider,
            maxFileSizeBytes: 180,
            retentionDays: 7))
        {
            var secondLogger = secondCliProvider.CreateLogger("WinRack.Second");
            LogInfoText(secondLogger, "Coordinated append entry");
            var recorder = new GlobalExceptionRecorder(pathProvider, ProcessRole.Cli, sandbox.TimeProvider, sandbox.FallbackTempDirectory);
            Assert.NotNull(recorder.RecordException(new InvalidOperationException("crash during open logger"), "Cli.Concurrent"));
            LogInfoText(secondLogger, "Post-crash coordinated append");
        }

        var dayOneFiles = Directory.GetFiles(pathProvider.LogsDirectory, "winrack-cli-20261208*.log");
        Assert.True(dayOneFiles.Length >= 2);
        var combinedContent = string.Join('\n', dayOneFiles.Select(File.ReadAllText));
        Assert.Contains("Coordinated append entry", combinedContent, StringComparison.Ordinal);
        Assert.Contains("Post-crash coordinated append", combinedContent, StringComparison.Ordinal);
        Assert.Contains("Cli.Concurrent", combinedContent, StringComparison.Ordinal);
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
        var emptyRead = await guiWriter.ReadMergedAsync(cancellationToken: ct);
        Assert.True(emptyRead.TryGetSuccess(out var emptyEntries));
        Assert.Empty(emptyEntries);

        using var cliWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Cli, sandbox.TimeProvider);
        using var cliWriterPeer = new JsonlAuditLogWriter(pathProvider, ProcessRole.Cli, sandbox.TimeProvider);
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
        var writeResults = await Task.WhenAll(
            guiWriter.WriteAsync(new AuditLogEntry(t0, ProcessRole.Gui, "settings.save", "http://user:pw@proxy", AuditOutcome.Success, WinRackErrorCode.None, "token=abc123"), ct),
            cliWriter.WriteAsync(new AuditLogEntry(t0.AddSeconds(5), ProcessRole.Cli, "env-check", "sandbox", AuditOutcome.Success, WinRackErrorCode.None), ct),
            cliWriterPeer.WriteAsync(new AuditLogEntry(t0.AddSeconds(7), ProcessRole.Cli, "env-check-peer", "sandbox", AuditOutcome.Success, WinRackErrorCode.None), ct),
            uacWriter.WriteAsync(new AuditLogEntry(t0.AddSeconds(10), ProcessRole.Uac, "baseline.longpaths", "HKLM", AuditOutcome.Rejected, WinRackErrorCode.ElevationDenied), ct));
        Assert.All(writeResults, r => Assert.True(r.IsSuccess));

        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202612.jsonl")));
        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-cli-202612.jsonl")));
        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-uac-202612.jsonl")));

        var guiRaw = await File.ReadAllTextAsync(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202612.jsonl"), ct);
        Assert.DoesNotContain("user:pw", guiRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", guiRaw, StringComparison.Ordinal);

        await File.AppendAllTextAsync(Path.Combine(pathProvider.AuditDirectory, "audit-cli-202612.jsonl"), "{truncated_without_newline", ct);
        var postInterruptedWrite = await cliWriter.WriteAsync(
            new AuditLogEntry(t0.AddSeconds(12), ProcessRole.Cli, "post-interrupted", "recovery", AuditOutcome.Success, WinRackErrorCode.None),
            ct);
        Assert.True(postInterruptedWrite.IsSuccess);

        var mergedResult = await guiWriter.ReadMergedAsync(limit: 3, ct);
        Assert.True(mergedResult.TryGetSuccess(out var merged));
        Assert.Equal(3, merged.Count);
        Assert.Equal("post-interrupted", merged[0].Operation);
        Assert.Equal(ProcessRole.Uac, merged[1].Role);
        Assert.Equal("env-check-peer", merged[2].Operation);

        sandbox.TimeProvider.Advance(TimeSpan.FromDays(400));
        var backdatedWrite = await guiWriter.WriteAsync(
            new AuditLogEntry(t0, ProcessRole.Gui, "stale", "ignored", AuditOutcome.Success, WinRackErrorCode.None),
            ct);
        Assert.True(backdatedWrite.TryGetFailure(out var backdatedFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, backdatedFailure.Code);

        var cleanupWrite = await guiWriter.WriteAsync(
            new AuditLogEntry(sandbox.TimeProvider.GetUtcNow(), ProcessRole.Gui, "cleanup", "old-shards", AuditOutcome.Success, WinRackErrorCode.None),
            ct);
        Assert.True(cleanupWrite.IsSuccess);

        Assert.False(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202612.jsonl")));
        Assert.True(File.Exists(Path.Combine(pathProvider.AuditDirectory, "audit-gui-202801.jsonl")));

        var postPruneRead = await guiWriter.ReadMergedAsync(cancellationToken: ct);
        Assert.True(postPruneRead.TryGetSuccess(out var retainedEntries));
        var retained = Assert.Single(retainedEntries);
        Assert.Equal("cleanup", retained.Operation);

        using var blockedSandbox = new IsolatedWinRackSandbox();
        var blockedPaths = blockedSandbox.CreatePathProvider(allowCustomHome: true);
        Directory.CreateDirectory(blockedPaths.DataRoot);
        await File.WriteAllTextAsync(blockedPaths.AuditDirectory, "file-blocking-audit-dir", ct);
        using var blockedWriter = new JsonlAuditLogWriter(blockedPaths, ProcessRole.Cli, blockedSandbox.TimeProvider);
        var blockedResult = await blockedWriter.WriteAsync(
            new AuditLogEntry(blockedSandbox.TimeProvider.GetUtcNow(), ProcessRole.Cli, "blocked", "target", AuditOutcome.Failed, WinRackErrorCode.GeneralError),
            ct);
        Assert.True(blockedResult.TryGetFailure(out var ioFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, ioFailure.Code);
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

        var throwingFormatted = primaryRecorder.RecordException(new ThrowingToStringException("token=safeFallbackSecret"), "App.ThrowingToString");
        Assert.NotNull(throwingFormatted);
        var throwingContent = File.ReadAllText(throwingFormatted);
        Assert.Contains("ThrowingToStringException", throwingContent, StringComparison.Ordinal);
        Assert.DoesNotContain("safeFallbackSecret", throwingContent, StringComparison.Ordinal);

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
        Assert.True(result.TryGetSuccess(out var update));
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
        Assert.True(same.TryGetSuccess(out var sameInfo));
        Assert.False(sameInfo.IsUpdateAvailable);

        var twoPart = await checker.CheckForUpdatesAsync("1.4", ct);
        Assert.True(twoPart.TryGetSuccess(out var twoPartInfo));
        Assert.False(twoPartInfo.IsUpdateAvailable);

        var newerLocal = await checker.CheckForUpdatesAsync("2.0.0", ct);
        Assert.True(newerLocal.TryGetSuccess(out var newerInfo));
        Assert.False(newerInfo.IsUpdateAvailable);

        var preToStable = await checker.CheckForUpdatesAsync("1.4.0-rc.1", ct);
        Assert.True(preToStable.TryGetSuccess(out var preInfo));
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
        Assert.True(preCompare1.TryGetSuccess(out var cmp1) && cmp1.IsUpdateAvailable);
        var preCompare2 = await preChecker.CheckForUpdatesAsync("1.5.0-1", ct);
        Assert.True(preCompare2.TryGetSuccess(out var cmp2) && cmp2.IsUpdateAvailable);
        var preCompare3 = await preChecker.CheckForUpdatesAsync("1.5.0", ct);
        Assert.True(preCompare3.TryGetSuccess(out var cmp3) && !cmp3.IsUpdateAvailable);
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
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new FailingStreamHttpContent(),
            },
        ]);

        using (var errorHandler = new StubHttpMessageHandler(_ => payloads.Dequeue()()))
        using (var checker = new GitHubReleaseUpdateChecker(errorHandler, timeProvider: sandbox.TimeProvider))
        {
            for (var i = 0; i < 8; i++)
            {
                var res = await checker.CheckForUpdatesAsync("1.0.0", ct);
                Assert.True(res.TryGetFailure(out var failure));
                Assert.Equal(WinRackErrorCode.NetworkError, failure.Code);
            }
        }

        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeoutHandler = new StubHttpMessageHandler(async (_, token) =>
        {
            handlerEntered.TrySetResult();
            var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = token.Register(() => pending.TrySetCanceled(token));
            return await pending.Task;
        });
        using (var timeoutChecker = new GitHubReleaseUpdateChecker(timeoutHandler, timeProvider: sandbox.TimeProvider))
        {
            var checkTask = timeoutChecker.CheckForUpdatesAsync("1.0.0", ct);
            await handlerEntered.Task;
            sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(9));
            Assert.False(checkTask.IsCompleted);

            sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(2));
            var timeoutRes = await checkTask;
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

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = (request, _) => Task.FromResult(responder(request));
        }

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _responder(request, cancellationToken);
        }
    }

    public sealed class ThrowingToStringException : Exception
    {
        public ThrowingToStringException()
        {
        }

        public ThrowingToStringException(string message)
            : base(message)
        {
        }

        public ThrowingToStringException(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        public override string ToString() => ThrowBrokenFormatter();

        private static string ThrowBrokenFormatter() => throw new InvalidOperationException("Broken ToString formatter");
    }

    private sealed class FailingStreamHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new FailingReadStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class FailingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush()
        {
            // No-op for read-only test stream.
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Simulated stream read failure");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("Simulated stream read failure"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
