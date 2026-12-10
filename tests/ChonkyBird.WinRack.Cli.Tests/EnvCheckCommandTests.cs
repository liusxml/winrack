using System.Globalization;
using System.Text.Json;
using ChonkyBird.WinRack.Cli.Commands;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Cli.Tests.Infrastructure;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Cli.Tests;

public sealed class EnvCheckCommandTests
{
    [Fact]
    public async Task EnvCheckJsonReturnsValidBomFreeEnvelopeAndExitZero()
    {
        using var fixture = new CliProcessFixture();

        var result = await fixture.RunAsync(
            ["env-check", "--json"],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.False(CliProcessFixture.HasUtf8Bom(result.StandardOutputBytes));
        Assert.Empty(result.StandardErrorBytes);

        var envelope = JsonSerializer.Deserialize(
            result.StandardOutput.Trim(),
            CliJsonContext.Default.CliJsonEnvelopeEnvCheckData);
        Assert.NotNull(envelope);
        Assert.Equal(CliEnvelopes.CurrentSchemaVersion, envelope.SchemaVersion);
        Assert.True(envelope.Ok);
        Assert.Equal("env-check", envelope.Command);
        Assert.Null(envelope.Error);
        Assert.False(envelope.Truncated);
        Assert.NotNull(envelope.Data);

        Assert.Equal(Path.GetFullPath(fixture.SandboxRoot), envelope.Data.DataRoot);
        Assert.Equal("custom", envelope.Data.HomeMode);
        Assert.True(envelope.Data.IsCustomHomeActive);
        Assert.False(envelope.Data.IsPortableMode);
        Assert.Equal(Path.Combine(fixture.SandboxRoot, "locks"), envelope.Data.LocksDirectory);
        Assert.True(envelope.Data.LocksDirectoryWritable);
        Assert.Equal("default", envelope.Data.SettingsStatus);

        Assert.Empty(Directory.GetFiles(fixture.SandboxRoot, ".winrack-probe-*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EnvCheckIgnoresWinRackHomeWithoutAllowCustomHomeGuard()
    {
        using var fixture = new CliProcessFixture();
        var hijackRoot = Path.Combine(fixture.SandboxRoot, "hijack-home");
        Directory.CreateDirectory(hijackRoot);

        var envOverrides = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["WINRACK_HOME"] = hijackRoot,
            ["WINRACK_ALLOW_CUSTOM_HOME"] = null,
        };

        var result = await fixture.RunAsync(
            ["env-check", "--json"],
            enableSandboxHome: false,
            extraEnvironmentVariables: envOverrides,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.False(CliProcessFixture.HasUtf8Bom(result.StandardOutputBytes));

        var envelope = JsonSerializer.Deserialize(
            result.StandardOutput.Trim(),
            CliJsonContext.Default.CliJsonEnvelopeEnvCheckData);
        Assert.NotNull(envelope?.Data);
        Assert.False(envelope.Data.IsCustomHomeActive);
        Assert.True(envelope.Data.IsPortableMode);
        Assert.Equal("portable", envelope.Data.HomeMode);
        Assert.Equal(Path.GetFullPath(fixture.PortableDataRoot), envelope.Data.DataRoot, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(Path.GetFullPath(hijackRoot), envelope.Data.DataRoot, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(fixture.SandboxRoot, ".winrack-probe-*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EnvCheckRespectsTriLingualSettingsAcrossZhCnEnUsZhTw()
    {
        (string Tag, string ExpectedTitle)[] cases =
        [
            ("zh-CN", "WinRack 环境检查"),
            ("en-US", "WinRack Environment Check"),
            ("zh-TW", "WinRack 環境檢查"),
        ];

        using var fixture = new CliProcessFixture();
        var settingsPath = Path.Combine(fixture.SandboxRoot, "settings.json");

        foreach (var (tag, expectedTitle) in cases)
        {
            await File.WriteAllTextAsync(
                settingsPath,
                $$"""{"schemaVersion":1,"language":"{{tag}}"}""",
                TestContext.Current.CancellationToken);

            var humanResult = await fixture.RunAsync(
                ["env-check"],
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(CliExitCodes.Success, humanResult.ExitCode);
            Assert.False(CliProcessFixture.HasUtf8Bom(humanResult.StandardOutputBytes));
            Assert.Contains(expectedTitle, humanResult.StandardOutput, StringComparison.Ordinal);

            var jsonResult = await fixture.RunAsync(
                ["env-check", "--json"],
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(CliExitCodes.Success, jsonResult.ExitCode);
            Assert.False(CliProcessFixture.HasUtf8Bom(jsonResult.StandardOutputBytes));

            var envelope = JsonSerializer.Deserialize(
                jsonResult.StandardOutput.Trim(),
                CliJsonContext.Default.CliJsonEnvelopeEnvCheckData);
            Assert.NotNull(envelope?.Data);
            Assert.Equal(tag, envelope.Data.EffectiveLanguage);
            Assert.Equal("loaded", envelope.Data.SettingsStatus);
        }
    }

    [Fact]
    public async Task EnvCheckReadOnlyHandlesCorruptAndFutureSchemaSettingsWithoutMutatingFiles()
    {
        using var fixture = new CliProcessFixture();
        var settingsPath = Path.Combine(fixture.SandboxRoot, "settings.json");

        const string corruptPayload = "{not-valid-json";
        await File.WriteAllTextAsync(settingsPath, corruptPayload, TestContext.Current.CancellationToken);

        var corruptResult = await fixture.RunAsync(
            ["env-check", "--json"],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, corruptResult.ExitCode);
        var corruptEnvelope = JsonSerializer.Deserialize(
            corruptResult.StandardOutput.Trim(),
            CliJsonContext.Default.CliJsonEnvelopeEnvCheckData);
        Assert.NotNull(corruptEnvelope?.Data);
        Assert.Equal("corrupted", corruptEnvelope.Data.SettingsStatus);
        Assert.Empty(Directory.GetFiles(fixture.SandboxRoot, "settings.corrupt-*.bak"));
        Assert.Equal(corruptPayload, await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));

        const string futurePayload = """{"schemaVersion":99,"language":"en-US"}""";
        await File.WriteAllTextAsync(settingsPath, futurePayload, TestContext.Current.CancellationToken);

        var futureResult = await fixture.RunAsync(
            ["env-check", "--json"],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, futureResult.ExitCode);
        var futureEnvelope = JsonSerializer.Deserialize(
            futureResult.StandardOutput.Trim(),
            CliJsonContext.Default.CliJsonEnvelopeEnvCheckData);
        Assert.NotNull(futureEnvelope?.Data);
        Assert.Equal("unsupported_schema", futureEnvelope.Data.SettingsStatus);
        Assert.Equal(futurePayload, await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnknownCommandAndInvalidArgsReturnExitCodeTwoAndJsonErrorEnvelope()
    {
        using var fixture = new CliProcessFixture();

        var unknownJson = await fixture.RunAsync(
            ["unknown-cmd", "--json"],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.InvalidArguments, unknownJson.ExitCode);
        Assert.False(CliProcessFixture.HasUtf8Bom(unknownJson.StandardOutputBytes));
        var unknownEnv = JsonSerializer.Deserialize(unknownJson.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope);
        Assert.NotNull(unknownEnv);
        Assert.False(unknownEnv.Ok);
        Assert.Null(unknownEnv.Data);
        Assert.Equal("unknown-cmd", unknownEnv.Command);
        Assert.Equal(WinRackErrorCode.InvalidArguments, unknownEnv.Error.Code);
        Assert.False(string.IsNullOrWhiteSpace(unknownEnv.Error.Message));

        var extraArgJson = await fixture.RunAsync(
            ["env-check", "--unexpected", "--json"],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.InvalidArguments, extraArgJson.ExitCode);
        var extraArgEnv = JsonSerializer.Deserialize(extraArgJson.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope);
        Assert.NotNull(extraArgEnv);
        Assert.Equal(WinRackErrorCode.InvalidArguments, extraArgEnv.Error.Code);

        var bareJsonFlag = await fixture.RunAsync(
            ["--json"],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.InvalidArguments, bareJsonFlag.ExitCode);
        var bareEnv = JsonSerializer.Deserialize(bareJsonFlag.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope);
        Assert.NotNull(bareEnv);
        Assert.Equal(WinRackErrorCode.InvalidArguments, bareEnv.Error.Code);

        var humanUnknown = await fixture.RunAsync(
            ["unknown-cmd"],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.InvalidArguments, humanUnknown.ExitCode);
        Assert.Empty(humanUnknown.StandardOutputBytes);
        Assert.False(CliProcessFixture.HasUtf8Bom(humanUnknown.StandardErrorBytes));
        Assert.Contains("[INVALID_ARGUMENTS]", humanUnknown.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpAndVersionFlagsWorkInHumanAndJsonModes()
    {
        using var fixture = new CliProcessFixture();

        var helpHuman = await fixture.RunAsync(["--help"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, helpHuman.ExitCode);
        Assert.Contains("env-check", helpHuman.StandardOutput, StringComparison.Ordinal);

        var emptyHuman = await fixture.RunAsync([], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, emptyHuman.ExitCode);
        Assert.Contains("env-check", emptyHuman.StandardOutput, StringComparison.Ordinal);

        var helpJson = await fixture.RunAsync(["--help", "--json"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, helpJson.ExitCode);
        var helpEnvelope = JsonSerializer.Deserialize(helpJson.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeCliHelpData);
        Assert.NotNull(helpEnvelope?.Data);
        Assert.True(helpEnvelope.Ok);
        Assert.Equal("--help", helpEnvelope.Command);
        Assert.Contains("env-check", helpEnvelope.Data.Usage, StringComparison.Ordinal);

        var versionHuman = await fixture.RunAsync(["--version"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, versionHuman.ExitCode);
        Assert.Contains("WinRack", versionHuman.StandardOutput, StringComparison.Ordinal);

        var versionJson = await fixture.RunAsync(["-v", "--json"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, versionJson.ExitCode);
        var versionEnvelope = JsonSerializer.Deserialize(versionJson.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeCliVersionData);
        Assert.NotNull(versionEnvelope?.Data);
        Assert.True(versionEnvelope.Ok);
        Assert.Equal("WinRack", versionEnvelope.Data.Product);
        Assert.False(string.IsNullOrWhiteSpace(versionEnvelope.Data.Version));

        var subcommandHelp = await fixture.RunAsync(["app", "--help"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, subcommandHelp.ExitCode);
        Assert.Contains("env-check", subcommandHelp.StandardOutput, StringComparison.Ordinal);

        var subcommandHelpJson = await fixture.RunAsync(["doctor", "--help", "--json"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.Success, subcommandHelpJson.ExitCode);
        var subHelpEnvelope = JsonSerializer.Deserialize(subcommandHelpJson.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeCliHelpData);
        Assert.NotNull(subHelpEnvelope?.Data);
        Assert.True(subHelpEnvelope.Ok);

        var badHelp = await fixture.RunAsync(["--help", "extra"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.InvalidArguments, badHelp.ExitCode);

        var badVersion = await fixture.RunAsync(["--version", "extra", "--json"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.InvalidArguments, badVersion.ExitCode);
    }

    [Fact]
    public void CliExitCodesMapsAllWinRackErrorCodesPerSpecification()
    {
        foreach (var code in Enum.GetValues<WinRackErrorCode>())
        {
            var expected = code switch
            {
                WinRackErrorCode.None => 0,
                WinRackErrorCode.ValidationFailed
                    or WinRackErrorCode.InvalidArguments
                    or WinRackErrorCode.InvalidAlias
                    or WinRackErrorCode.AmbiguousExecutableCandidate => 2,
                WinRackErrorCode.RequiresInteractiveGui
                    or WinRackErrorCode.ElevationDenied
                    or WinRackErrorCode.SdkManagedByVfox
                    or WinRackErrorCode.SelfUpdateRequiresExternalShell => 3,
                WinRackErrorCode.LockBusy => 4,
                WinRackErrorCode.Cancelled => 130,
                _ => 1,
            };

            Assert.Equal(expected, CliExitCodes.FromErrorCode(code));
        }
    }

    [Fact]
    public async Task CliCommandRouterAndProgramRunAsyncHandleUnhandledExceptionCancellationAndSuccess()
    {
        using var fixture = new CliProcessFixture();
        var paths = new WinRackPathProvider(
            name => name switch
            {
                WinRackPathProvider.AllowCustomHomeVariable => "1",
                WinRackPathProvider.CustomHomeVariable => fixture.SandboxRoot,
                _ => null,
            },
            fixture.SandboxRoot,
            fixture.SandboxRoot);

        // 1. Throwing command caught by CliCommandRouter -> JSON GENERAL_ERROR envelope + redacted crash log + exit 1.
        await using (var provider = BuildTestServiceProvider(paths, new ThrowingCommand(), out var stdout, out var stderr))
        {
            var code = await Program.RunAsync(
                ["explode", "--json"],
                stdout,
                stderr,
                provider,
                applyThreadCulture: false,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(CliExitCodes.GeneralFailure, code);
            Assert.Empty(stderr.ToString());
            var envelope = JsonSerializer.Deserialize(stdout.ToString().Trim(), CliJsonContext.Default.CliErrorEnvelope);
            Assert.NotNull(envelope);
            Assert.False(envelope.Ok);
            Assert.Equal(WinRackErrorCode.GeneralError, envelope.Error.Code);
            Assert.DoesNotContain("secret123", envelope.Error.Message, StringComparison.Ordinal);

            var logFiles = Directory.GetFiles(paths.LogsDirectory, "winrack-cli-*.log");
            Assert.NotEmpty(logFiles);
            var logText = await File.ReadAllTextAsync(logFiles[0], TestContext.Current.CancellationToken);
            Assert.DoesNotContain("secret123", logText, StringComparison.Ordinal);
        }

        // 2. Cancelled execution caught cleanly -> exit 130 + CANCELLED JSON envelope.
        await using (var cancelProvider = BuildTestServiceProvider(paths, new EnvCheckCommand(paths), out var stdout, out var stderr))
        {
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            var code = await Program.RunAsync(
                ["env-check", "--json"],
                stdout,
                stderr,
                cancelProvider,
                applyThreadCulture: false,
                cancellationToken: cts.Token);

            Assert.Equal(CliExitCodes.Cancelled, code);
            var envelope = JsonSerializer.Deserialize(stdout.ToString().Trim(), CliJsonContext.Default.CliErrorEnvelope);
            Assert.NotNull(envelope);
            Assert.Equal(WinRackErrorCode.Cancelled, envelope.Error.Code);
        }

        // 3. Outer Program.RunAsync fallback handles unexpected DI resolution failure cleanly with --json.
        await using var brokenServices = new ServiceCollection()
            .AddSingleton<IWinRackPathProvider>(paths)
            .AddSingleton(new GlobalExceptionRecorder(paths, ProcessRole.Cli))
            .BuildServiceProvider();
        using var outerStdout = new StringWriter();
        using var outerStderr = new StringWriter();
        var outerCode = await Program.RunAsync(
            ["env-check", "--json"],
            outerStdout,
            outerStderr,
            brokenServices,
            applyThreadCulture: false,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CliExitCodes.GeneralFailure, outerCode);
        var outerEnvelope = JsonSerializer.Deserialize(outerStdout.ToString().Trim(), CliJsonContext.Default.CliErrorEnvelope);
        Assert.NotNull(outerEnvelope);
        Assert.Equal(WinRackErrorCode.GeneralError, outerEnvelope.Error.Code);
    }

    [Fact]
    public void HumanOutputFormatterEnvCheckProbesAndPortableDetectionBehaveCleanly()
    {
        using var fixture = new CliProcessFixture();

        // LockHolder parsing & localized HumanOutputFormatter rendering.
        Assert.Null(CliLockHolderInfo.FromFailureParameters(null));
        Assert.Null(CliLockHolderInfo.FromFailureParameters(new Dictionary<string, string>(StringComparer.Ordinal)));

        var lockParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["domain"] = "scoop",
            ["holderPid"] = "4321",
            ["holderRole"] = "gui",
            ["holderOperation"] = "app.install",
            ["holderAcquiredAtUtc"] = "2026-12-08T12:00:00Z",
        };
        var holder = CliLockHolderInfo.FromFailureParameters(lockParams);
        Assert.NotNull(holder);
        Assert.Equal(4321, holder.Pid);

        var errorText = HumanOutputFormatter.FormatError(
            new CliErrorPayload(WinRackErrorCode.LockBusy, "Lock busy", holder),
            CultureInfo.GetCultureInfo("en-US"));
        Assert.Contains("[LOCK_BUSY] Lock busy", errorText, StringComparison.Ordinal);
        Assert.Contains("4321", errorText, StringComparison.Ordinal);

        // Portable mode detection inside EnvCheckCommand.
        var portableAppDir = Path.Combine(fixture.SandboxRoot, "portable-app");
        Directory.CreateDirectory(portableAppDir);
        File.WriteAllText(Path.Combine(portableAppDir, ".portable"), string.Empty);

        var portablePaths = new WinRackPathProvider(static _ => null, portableAppDir, fixture.SandboxRoot);
        var scoopRoot = Path.Combine(fixture.SandboxRoot, "scoop-custom");
        Directory.CreateDirectory(Path.Combine(scoopRoot, "shims"));
        var scoopCmd = Path.Combine(scoopRoot, "shims", "scoop.cmd");
        File.WriteAllText(scoopCmd, "@echo off");

        var vfoxHome = Path.Combine(fixture.SandboxRoot, "vfox-custom");
        Directory.CreateDirectory(vfoxHome);
        var vfoxExe = Path.Combine(vfoxHome, "vfox.exe");
        File.WriteAllText(vfoxExe, string.Empty);

        var envSettings = new WinRackSettings
        {
            CustomScoopRoot = scoopRoot,
            CustomVfoxHome = vfoxHome,
            Language = WinRackLanguage.ZhCn,
        };
        var fakeEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(scoopCmd, EnvCheckCommand.DetectScoopExecutable(fakeEnv, envSettings, null));
        Assert.Equal(vfoxExe, EnvCheckCommand.DetectVfoxExecutable(fakeEnv, envSettings, null));

        // ProbeLocksDirectoryWritable handles non-existent nested dir, regular-file obstruction, and whitespace.
        Assert.False(EnvCheckCommand.ProbeLocksDirectoryWritable(" "));
        Assert.True(EnvCheckCommand.ProbeLocksDirectoryWritable(portablePaths.LocksDirectory));
        Assert.False(Directory.Exists(portablePaths.LocksDirectory));

        var fileObstruction = Path.Combine(fixture.SandboxRoot, "not-a-dir");
        File.WriteAllText(fileObstruction, "block");
        Assert.False(EnvCheckCommand.ProbeLocksDirectoryWritable(fileObstruction));
        Assert.False(EnvCheckCommand.ProbeLocksDirectoryWritable(Path.Combine(fileObstruction, "locks")));

        // InspectSettingsReadOnly covers non-object JSON, null JSON, schemaVersion 0, and unsupported language normalization.
        var tempSettings = Path.Combine(fixture.SandboxRoot, "probe-settings.json");
        File.WriteAllText(tempSettings, "[]");
        Assert.Equal("corrupted", EnvCheckCommand.InspectSettingsReadOnly(tempSettings).Status);

        File.WriteAllText(tempSettings, "null");
        Assert.Equal("corrupted", EnvCheckCommand.InspectSettingsReadOnly(tempSettings).Status);

        File.WriteAllText(tempSettings, """{"schemaVersion":0}""");
        Assert.Equal("corrupted", EnvCheckCommand.InspectSettingsReadOnly(tempSettings).Status);

        File.WriteAllText(tempSettings, """{"schemaVersion":1,"language":99}""");
        var unknownLangProbe = EnvCheckCommand.InspectSettingsReadOnly(tempSettings);
        Assert.Equal("loaded", unknownLangProbe.Status);
        Assert.Equal(WinRackLanguage.System, unknownLangProbe.Settings.Language);
    }

    [Fact]
    public void DetectVfoxExecutablePrioritizesCustomHomeThenScoopThenPath()
    {
        using var fixture = new CliProcessFixture();
        var vfoxHome = Path.Combine(fixture.SandboxRoot, "custom-vfox");
        var scoopRoot = Path.Combine(fixture.SandboxRoot, "custom-scoop");
        var pathDir = Path.Combine(fixture.SandboxRoot, "path-bin");

        var vfoxCustomExe = Path.Combine(vfoxHome, "vfox.exe");
        var vfoxCustomBinExe = Path.Combine(vfoxHome, "bin", "vfox.exe");
        var scoopAppExe = Path.Combine(scoopRoot, "apps", "vfox", "current", "vfox.exe");
        var scoopShimExe = Path.Combine(scoopRoot, "shims", "vfox.exe");
        var pathExe = Path.Combine(pathDir, "vfox.exe");

        Directory.CreateDirectory(Path.Combine(vfoxHome, "bin"));
        Directory.CreateDirectory(Path.Combine(scoopRoot, "apps", "vfox", "current"));
        Directory.CreateDirectory(Path.Combine(scoopRoot, "shims"));
        Directory.CreateDirectory(pathDir);

        File.WriteAllText(vfoxCustomExe, string.Empty);
        File.WriteAllText(vfoxCustomBinExe, string.Empty);
        File.WriteAllText(scoopAppExe, string.Empty);
        File.WriteAllText(scoopShimExe, string.Empty);
        File.WriteAllText(pathExe, string.Empty);

        var settings = new WinRackSettings
        {
            CustomVfoxHome = vfoxHome,
            CustomScoopRoot = scoopRoot,
        };
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = pathDir,
        };

        Assert.Equal(vfoxCustomExe, EnvCheckCommand.DetectVfoxExecutable(env, settings, null));

        File.Delete(vfoxCustomExe);
        Assert.Equal(vfoxCustomBinExe, EnvCheckCommand.DetectVfoxExecutable(env, settings, null));

        File.Delete(vfoxCustomBinExe);
        Assert.Equal(scoopAppExe, EnvCheckCommand.DetectVfoxExecutable(env, settings, null));

        File.Delete(scoopAppExe);
        Assert.Equal(scoopShimExe, EnvCheckCommand.DetectVfoxExecutable(env, settings, null));

        File.Delete(scoopShimExe);
        Assert.Equal(pathExe, EnvCheckCommand.DetectVfoxExecutable(env, settings, null));
    }

    [Fact]
    public void EnvCheckRejectsRemoteUncDeviceAndRelativeProbePaths()
    {
        using var fixture = new CliProcessFixture();
        var localScoop = Path.Combine(fixture.SandboxRoot, "local-scoop");
        Directory.CreateDirectory(Path.Combine(localScoop, "shims"));
        var localScoopCmd = Path.Combine(localScoop, "shims", "scoop.cmd");
        File.WriteAllText(localScoopCmd, "@echo off");

        var localVfox = Path.Combine(fixture.SandboxRoot, "local-vfox");
        Directory.CreateDirectory(localVfox);
        var localVfoxExe = Path.Combine(localVfox, "vfox.exe");
        File.WriteAllText(localVfoxExe, string.Empty);

        Assert.False(EnvCheckCommand.IsSafeLocalProbePath(@"\\server\share\scoop"));
        Assert.False(EnvCheckCommand.IsSafeLocalProbePath("//server/share/vfox"));
        Assert.False(EnvCheckCommand.IsSafeLocalProbePath(@"\\?\UNC\server\share"));
        Assert.False(EnvCheckCommand.IsSafeLocalProbePath(@"\\.\pipe\test"));
        Assert.False(EnvCheckCommand.IsSafeLocalProbePath("scoop"));
        Assert.False(EnvCheckCommand.IsSafeLocalProbePath("C:relative"));
        Assert.True(EnvCheckCommand.IsSafeLocalProbePath(localScoop));

        Assert.False(EnvCheckCommand.ProbeLocksDirectoryWritable(@"\\server\share\locks"));
        Assert.False(EnvCheckCommand.ProbeLocksDirectoryWritable(@"\\.\pipe\locks"));
        Assert.False(EnvCheckCommand.ProbeLocksDirectoryWritable("relative-locks"));

        var settings = new WinRackSettings
        {
            CustomScoopRoot = @"\\server\share\scoop",
            CustomVfoxHome = @"\\?\UNC\server\share\vfox",
        };
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = "relative-scoop",
            ["VFOX_HOME"] = "C:relative-vfox",
            ["PATH"] = $@"\\server\share\bin;{Path.Combine(localScoop, "shims")};{localVfox}",
        };

        Assert.Equal(localScoopCmd, EnvCheckCommand.DetectScoopExecutable(env, settings, @"\\server\share\profile"));
        Assert.Equal(localVfoxExe, EnvCheckCommand.DetectVfoxExecutable(env, settings, @"\\server\share\profile"));
    }

    [Fact]
    public async Task InspectSettingsEnforcesByteLimitAndVersionSkipsLockedSettingsFile()
    {
        using var fixture = new CliProcessFixture();
        var paths = new WinRackPathProvider(
            name => name switch
            {
                WinRackPathProvider.AllowCustomHomeVariable => "1",
                WinRackPathProvider.CustomHomeVariable => fixture.SandboxRoot,
                _ => null,
            },
            fixture.SandboxRoot,
            fixture.SandboxRoot);

        // Oversized settings (> 2 MiB) returns "error" and default settings cleanly.
        var oversizedBytes = new byte[(2 * 1024 * 1024) + 128];
        Array.Fill(oversizedBytes, (byte)' ');
        await File.WriteAllBytesAsync(paths.SettingsFilePath, oversizedBytes, TestContext.Current.CancellationToken);

        var oversizedProbe = EnvCheckCommand.InspectSettingsReadOnly(paths.SettingsFilePath);
        Assert.Equal("error", oversizedProbe.Status);
        Assert.Equal(WinRackLanguage.System, oversizedProbe.Settings.Language);

        // Standalone metadata version requests succeed without reading settings even if exclusively locked.
        await File.WriteAllTextAsync(
            paths.SettingsFilePath,
            """{"schemaVersion":1,"language":"en-US"}""",
            TestContext.Current.CancellationToken);

        Assert.True(CliCommandRouter.IsMetadataVersionInvocation(["--version"]));
        Assert.True(CliCommandRouter.IsMetadataVersionInvocation(["-v", "--json"]));
        Assert.False(CliCommandRouter.IsMetadataVersionInvocation(["--version", "extra"]));
        Assert.False(CliCommandRouter.IsMetadataVersionInvocation(["--help"]));
        Assert.False(CliCommandRouter.IsMetadataVersionInvocation(["env-check"]));

        using (var exclusiveLock = new FileStream(
                   paths.SettingsFilePath,
                   FileMode.Open,
                   FileAccess.ReadWrite,
                   FileShare.None))
        {
            await using var jsonProvider = BuildTestServiceProvider(paths, new EnvCheckCommand(paths), out var jsonOut, out var jsonErr);
            var jsonExit = await Program.RunAsync(
                ["--version", "--json"],
                jsonOut,
                jsonErr,
                jsonProvider,
                applyThreadCulture: false,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(CliExitCodes.Success, jsonExit);
            Assert.Empty(jsonErr.ToString());
            var versionEnv = JsonSerializer.Deserialize(jsonOut.ToString().Trim(), CliJsonContext.Default.CliJsonEnvelopeCliVersionData);
            Assert.NotNull(versionEnv?.Data);
            Assert.True(versionEnv.Ok);

            await using var humanProvider = BuildTestServiceProvider(paths, new EnvCheckCommand(paths), out var humanOut, out var humanErr);
            var humanExit = await Program.RunAsync(
                ["-v"],
                humanOut,
                humanErr,
                humanProvider,
                applyThreadCulture: false,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(CliExitCodes.Success, humanExit);
            Assert.Empty(humanErr.ToString());
            Assert.Contains("WinRack", humanOut.ToString(), StringComparison.Ordinal);
        }
    }

    private static ServiceProvider BuildTestServiceProvider(
        IWinRackPathProvider pathProvider,
        ICliCommand command,
        out StringWriter stdout,
        out StringWriter stderr)
    {
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        stdout = outWriter;
        stderr = errWriter;

        var services = new ServiceCollection();
        services.AddSingleton(pathProvider);
        services.AddWinRackCoreFoundation(ProcessRole.Cli);
        services.AddSingleton(command);
        services.AddSingleton(sp => new CliCommandRouter(
            sp.GetServices<ICliCommand>(),
            sp.GetRequiredService<GlobalExceptionRecorder>(),
            outWriter,
            errWriter,
            static () => CultureInfo.GetCultureInfo("en-US")));
        return services.BuildServiceProvider();
    }

    private sealed class ThrowingCommand : ICliCommand
    {
        public string Name => "explode";

        public Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Unhandled secret token=secret123 failure");
    }
}
