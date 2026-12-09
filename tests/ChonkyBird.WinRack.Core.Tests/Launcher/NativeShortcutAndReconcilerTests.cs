using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Launcher;

public sealed class NativeShortcutAndReconcilerTests
{
    private static readonly string[] LegacyMultiStringValues = ["LegacyA", "LegacyB"];
    private static readonly byte[] LegacyBinaryValues = [1, 2, 3, 4];
    [Fact]
    public void CreateAndReadShellLinkPreservesScoopCurrentJunctionAcrossUpgrades()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var appDir = Path.Combine(sandbox.RootDirectory, "scoop", "apps", "demo");
        var v1Dir = Path.Combine(appDir, "1.0.0", "bin");
        var v2Dir = Path.Combine(appDir, "2.0.0", "bin");
        var v1Root = Path.Combine(appDir, "1.0.0");
        var v2Root = Path.Combine(appDir, "2.0.0");
        var currentJunction = Path.Combine(appDir, "current");

        Directory.CreateDirectory(v1Dir);
        Directory.CreateDirectory(v2Dir);
        var v1Exe = Path.Combine(v1Dir, "demo.exe");
        var v2Exe = Path.Combine(v2Dir, "demo.exe");
        File.WriteAllText(v1Exe, "v1");
        File.WriteAllText(v2Exe, "v2");
        CreateDirectoryJunction(currentJunction, v1Root);

        var junctionExe = Path.Combine(currentJunction, "bin", "demo.exe");
        var runDir = Path.Combine(sandbox.CustomHomeDirectory, "run");
        Directory.CreateDirectory(runDir);
        var lnkPath = Path.Combine(runDir, "demo.lnk");

        var service = new NativeShortcutFileService();
        var createResult = service.CreateOrUpdateShortcut(
            lnkPath,
            ShortcutTargetKind.Executable,
            junctionExe,
            arguments: "--verbose",
            workingDirectory: currentJunction,
            iconPath: junctionExe,
            iconIndex: 0,
            description: "Demo tool");

        Assert.True(createResult.IsSuccess);
        Assert.True(File.Exists(lnkPath));

        var flagsResult = NativeShortcutFileService.ReadShellLinkFlags(lnkPath);
        Assert.True(flagsResult.TryGetSuccess(out var flags));
        Assert.True((flags & ShellLinkDataOptions.ForceNoLinkInfo) != 0);
        Assert.True((flags & ShellLinkDataOptions.ForceNoLinkTrack) != 0);
        Assert.True((flags & ShellLinkDataOptions.DisableLinkPathTracking) != 0);

        var readV1 = NativeShortcutFileService.ReadShortcut(lnkPath);
        Assert.True(readV1.TryGetSuccess(out var metaV1));
        Assert.Equal(ShortcutTargetKind.Executable, metaV1.Kind);
        Assert.Equal(junctionExe, metaV1.TargetPath, ignoreCase: true);
        Assert.Equal("--verbose", metaV1.Arguments);
        Assert.Equal(currentJunction, metaV1.WorkingDirectory, ignoreCase: true);
        Assert.False(metaV1.WasNormalizedToScoopCurrent);

        // Swap NTFS junction from 1.0.0 to 2.0.0 and delete 1.0.0 to verify link did not freeze v1.
        Directory.Delete(currentJunction);
        CreateDirectoryJunction(currentJunction, v2Root);
        Directory.Delete(v1Root, recursive: true);

        var readV2 = NativeShortcutFileService.ReadShortcut(lnkPath);
        Assert.True(readV2.TryGetSuccess(out var metaV2));
        Assert.Equal(junctionExe, metaV2.TargetPath, ignoreCase: true);
        Assert.True(File.Exists(metaV2.TargetPath));
        Assert.Equal("v2", File.ReadAllText(metaV2.TargetPath));
    }

    [Fact]
    public async Task ReadShortcutNormalizesVersionedScoopTargetSupportsDirectoriesAndUrlShortcuts()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var appDir = Path.Combine(sandbox.RootDirectory, "scoop", "apps", "tool");
        var verRoot = Path.Combine(appDir, "2.5.0");
        var currentJunction = Path.Combine(appDir, "current");
        Directory.CreateDirectory(verRoot);
        var verExe = Path.Combine(verRoot, "tool.exe");
        await File.WriteAllTextAsync(verExe, "binary", TestContext.Current.CancellationToken);
        CreateDirectoryJunction(currentJunction, verRoot);

        var service = new NativeShortcutFileService();

        // 1. Versioned target in .lnk is normalized back to sibling 'current' junction.
        var versionedLnk = Path.Combine(sandbox.RootDirectory, "tool-ver.lnk");
        Assert.True(service.CreateOrUpdateShortcut(versionedLnk, ShortcutTargetKind.Executable, verExe).IsSuccess);
        var normalizedRead = NativeShortcutFileService.ReadShortcut(versionedLnk);
        Assert.True(normalizedRead.TryGetSuccess(out var normalizedMeta));
        Assert.True(normalizedMeta.WasNormalizedToScoopCurrent);
        Assert.Equal(Path.Combine(currentJunction, "tool.exe"), normalizedMeta.TargetPath, ignoreCase: true);

        // 2. Directory .lnk round-trip.
        var targetDir = Path.Combine(sandbox.RootDirectory, "workspace");
        Directory.CreateDirectory(targetDir);
        var dirLnk = Path.Combine(sandbox.RootDirectory, "work.lnk");
        Assert.True(service.CreateOrUpdateShortcut(dirLnk, ShortcutTargetKind.Directory, targetDir).IsSuccess);
        var dirRead = NativeShortcutFileService.ReadShortcut(dirLnk);
        Assert.True(dirRead.TryGetSuccess(out var dirMeta));
        Assert.Equal(ShortcutTargetKind.Directory, dirMeta.Kind);
        Assert.Equal(targetDir, dirMeta.TargetPath, ignoreCase: true);

        // 3. Valid .url round-trip with icon + unsafe URL / oversized / unsupported extension rejections.
        var urlFile = Path.Combine(sandbox.RootDirectory, "docs.url");
        var iconFile = Path.Combine(sandbox.RootDirectory, "app.ico");
        await File.WriteAllTextAsync(iconFile, "ico", TestContext.Current.CancellationToken);

        Assert.True(service.CreateOrUpdateShortcut(
            urlFile,
            ShortcutTargetKind.Url,
            "https://winrack.chonkybird.com/docs",
            iconPath: iconFile,
            iconIndex: 2).IsSuccess);

        var urlRead = NativeShortcutFileService.ReadShortcut(urlFile);
        Assert.True(urlRead.TryGetSuccess(out var urlMeta));
        Assert.Equal(ShortcutTargetKind.Url, urlMeta.Kind);
        Assert.Equal("https://winrack.chonkybird.com/docs", urlMeta.TargetPath);
        Assert.Equal(iconFile, urlMeta.IconPath, ignoreCase: true);
        Assert.Equal(2, urlMeta.IconIndex);

        var jsReject = service.CreateOrUpdateShortcut(
            Path.Combine(sandbox.RootDirectory, "bad1.url"),
            ShortcutTargetKind.Url,
            "javascript:alert(1)");
        Assert.True(jsReject.TryGetFailure(out var jsFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, jsFailure.Code);

        var crlfReject = service.CreateOrUpdateShortcut(
            Path.Combine(sandbox.RootDirectory, "bad2.url"),
            ShortcutTargetKind.Url,
            "https://example.com/\r\nBad=1");
        Assert.True(crlfReject.TryGetFailure(out var crlfFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, crlfFailure.Code);

        var fileUrlPath = Path.Combine(sandbox.RootDirectory, "file-scheme.url");
        await File.WriteAllTextAsync(
            fileUrlPath,
            "[InternetShortcut]\r\nURL=file:///C:/Windows/win.ini\r\n",
            TestContext.Current.CancellationToken);
        var fileSchemeRead = NativeShortcutFileService.ReadShortcut(fileUrlPath);
        Assert.True(fileSchemeRead.TryGetFailure(out var fileSchemeFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, fileSchemeFailure.Code);

        var oversizedUrlPath = Path.Combine(sandbox.RootDirectory, "huge.url");
        await File.WriteAllTextAsync(
            oversizedUrlPath,
            "[InternetShortcut]\r\nURL=https://example.com/" + new string('a', 70_000),
            TestContext.Current.CancellationToken);
        var oversizedRead = NativeShortcutFileService.ReadShortcut(oversizedUrlPath);
        Assert.True(oversizedRead.TryGetFailure(out var oversizedFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, oversizedFailure.Code);

        var txtPath = Path.Combine(sandbox.RootDirectory, "plain.txt");
        await File.WriteAllTextAsync(txtPath, "hello", TestContext.Current.CancellationToken);
        var extReject = NativeShortcutFileService.ReadShortcut(txtPath);
        Assert.True(extReject.TryGetFailure(out var extFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, extFailure.Code);
    }

    [Fact]
    public async Task ReadShortcutExpandsExpSzBlockAndRejectsDarwinMsiAndAppsFolderTargets()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var dummyExe = Path.Combine(sandbox.RootDirectory, "placeholder.exe");
        await File.WriteAllTextAsync(dummyExe, "stub", TestContext.Current.CancellationToken);

        var service = new NativeShortcutFileService();

        // 1. Real .lnk spliced with SLDF_HAS_EXP_SZ + EXP_SZ_LINK and SLDF_HAS_EXP_ICON_SZ + EXP_SZ_ICON_SIG.
        var expLnk = Path.Combine(sandbox.RootDirectory, "exp.lnk");
        Assert.True(service.CreateOrUpdateShortcut(expLnk, ShortcutTargetKind.Executable, dummyExe).IsSuccess);

        const string envTarget = @"%SystemRoot%\System32\notepad.exe";
        const string envIcon = @"%SystemRoot%\System32\shell32.dll";
        await SpliceExtraDataBlockAsync(expLnk, 0x00000200u, 0xA0000001u, envTarget, TestContext.Current.CancellationToken);
        await SpliceExtraDataBlockAsync(expLnk, 0x00004000u, 0xA0000007u, envIcon, TestContext.Current.CancellationToken);

        var expRead = NativeShortcutFileService.ReadShortcut(expLnk);
        Assert.True(expRead.TryGetSuccess(out var expMeta));
        Assert.True(expMeta.WasExpandedFromEnvVar);
        Assert.Equal(Environment.ExpandEnvironmentVariables(envTarget), expMeta.TargetPath, ignoreCase: true);
        Assert.Equal(Environment.ExpandEnvironmentVariables(envIcon), expMeta.IconPath, ignoreCase: true);

        // 2. MSI Advertised (SLDF_HAS_DARWINID + EXP_DARWIN_LINK block) rejected.
        var msiLnk = Path.Combine(sandbox.RootDirectory, "msi.lnk");
        Assert.True(service.CreateOrUpdateShortcut(msiLnk, ShortcutTargetKind.Executable, dummyExe).IsSuccess);
        await SpliceExtraDataBlockAsync(
            msiLnk,
            0x00001000u,
            0xA0000006u,
            "[{00000000-0000-0000-C000-000000000001}]Feature>Component",
            TestContext.Current.CancellationToken);

        var msiRead = NativeShortcutFileService.ReadShortcut(msiLnk);
        Assert.True(msiRead.TryGetFailure(out var msiFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, msiFailure.Code);

        // 3. Real shell:AppsFolder PIDL-only .lnk rejected + direct CreateOrUpdateShortcut target rejected.
        var uwpLnk = Path.Combine(sandbox.RootDirectory, "uwp.lnk");
        WriteShellAppsFolderLnk(uwpLnk);

        var uwpRead = NativeShortcutFileService.ReadShortcut(uwpLnk);
        Assert.True(uwpRead.TryGetFailure(out var uwpFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, uwpFailure.Code);

        var directShellCreate = service.CreateOrUpdateShortcut(
            Path.Combine(sandbox.RootDirectory, "direct-uwp.lnk"),
            ShortcutTargetKind.Executable,
            @"shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App");
        Assert.True(directShellCreate.TryGetFailure(out var directShellFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, directShellFailure.Code);
    }

    [Fact]
    public void ExtractAddLaunchTargetHandlesDriveRootTrailingBackslashEscaping()
    {
        Assert.True(NativeShortcutFileService.TryExtractAddLaunchTarget(
            "\"C:\\Program Files\\WinRack\\WinRack.App.exe\" --add-launch \"D:\\\"",
            out var driveRoot));
        Assert.Equal(@"D:\", driveRoot);

        Assert.True(NativeShortcutFileService.TryExtractAddLaunchTarget(
            "\"C:\\WinRack.App.exe\" --add-launch \"E:\\My Projects\\\"",
            out var spacedFolder));
        Assert.Equal(@"E:\My Projects\", spacedFolder);

        Assert.True(NativeShortcutFileService.TryExtractAddLaunchTarget(
            "WinRack.App.exe --add-launch C:\\Tools\\demo.exe",
            out var unquotedExe));
        Assert.Equal(@"C:\Tools\demo.exe", unquotedExe);

        Assert.False(NativeShortcutFileService.TryExtractAddLaunchTarget(
            "WinRack.App.exe --add-launch",
            out _));

        Assert.False(NativeShortcutFileService.TryExtractAddLaunchTarget(
            "WinRack.App.exe --other-flag",
            out _));

        Assert.Equal(@"D:\", NativeShortcutFileService.NormalizeAddLaunchTarget("D:\""));
        Assert.Equal(@"E:\Work", NativeShortcutFileService.NormalizeAddLaunchTarget("\"E:\\Work\""));
        Assert.Equal(string.Empty, NativeShortcutFileService.NormalizeAddLaunchTarget("   "));
    }

    [Fact]
    public async Task UserPathRegistrarPreservesExpandStringAndPathextSupportsRollbackAndCleanupHost()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var testRootSubKey = $@"Software\WinRackTests\{Guid.NewGuid():N}";
        var envSubKey = $@"{testRootSubKey}\Environment";

        try
        {
            using (var envKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(envSubKey, writable: true))
            {
                envKey.SetValue("Path", @"%USERPROFILE%\tools;C:\Existing\bin", RegistryValueKind.ExpandString);
                envKey.SetValue("PATHEXT", ".COM;.EXE;.BAT", RegistryValueKind.String);
            }

            var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);
            var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
            var auditWriter = new JsonlAuditLogWriter(paths, ProcessRole.Cli, sandbox.TimeProvider);

            var registrar = new UserPathRegistrar(
                paths,
                lockManager,
                journal,
                auditWriter,
                sandbox.TimeProvider,
                environmentSubKey: envSubKey,
                broadcastEnvironmentChange: false);

            var preCheck = await registrar.IsRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken);
            Assert.True(preCheck.TryGetSuccess(out var preRegistered) && !preRegistered);

            var addResult = await registrar.EnsureRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken);
            Assert.True(addResult.TryGetSuccess(out var added));
            Assert.True(added.Changed);
            Assert.NotNull(added.SnapshotId);
            Assert.False(added.BroadcastSucceeded);

            // Idempotent repeat does not duplicate path or create another snapshot.
            var repeatAdd = await registrar.EnsureRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken);
            Assert.True(repeatAdd.TryGetSuccess(out var repeated));
            Assert.False(repeated.Changed);
            Assert.Null(repeated.SnapshotId);

            using (var verifyKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(envSubKey, writable: false))
            {
                Assert.NotNull(verifyKey);
                Assert.Equal(RegistryValueKind.ExpandString, verifyKey.GetValueKind("Path"));
                var rawPath = verifyKey.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                Assert.Contains(@"%USERPROFILE%\tools", rawPath, StringComparison.Ordinal);
                Assert.Contains(paths.RunDirectory, rawPath, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(".COM;.EXE;.BAT", verifyKey.GetValue("PATHEXT"));
            }

            // Rollback restores exact pre-change Path.
            var rollbackResult = await journal.RollbackAsync(added.SnapshotId, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(rollbackResult.IsSuccess);

            using (var afterRollback = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(envSubKey, writable: false))
            {
                Assert.Equal(
                    @"%USERPROFILE%\tools;C:\Existing\bin",
                    afterRollback!.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                Assert.Equal(".COM;.EXE;.BAT", afterRollback.GetValue("PATHEXT"));
            }

            // Re-register then cleanup-host removal.
            Assert.True((await registrar.EnsureRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken)).IsSuccess);
            var removeResult = await registrar.RemoveRunDirectoryAsync(TestContext.Current.CancellationToken);
            Assert.True(removeResult.TryGetSuccess(out var removed));
            Assert.True(removed.Changed);

            var repeatRemove = await registrar.RemoveRunDirectoryAsync(TestContext.Current.CancellationToken);
            Assert.True(repeatRemove.TryGetSuccess(out var repeatedRemove));
            Assert.False(repeatedRemove.Changed);

            using (var afterRemove = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(envSubKey, writable: false))
            {
                Assert.Equal(
                    @"%USERPROFILE%\tools;C:\Existing\bin",
                    afterRemove!.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                Assert.Equal(".COM;.EXE;.BAT", afterRemove.GetValue("PATHEXT"));
            }

            var audits = await auditWriter.ReadMergedAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(audits.TryGetSuccess(out var auditList));
            Assert.Contains(auditList, static a => a.Operation == "launcher.path.register");
            Assert.Contains(auditList, static a => a.Operation == "launcher.path.remove");
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRootSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task ClassicContextMenuRegistrarWritesSingleSelectOnVerbKeySupportsRollbackAndCleanup()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var fakeAppExe = Path.Combine(sandbox.AppDirectory, "WinRack.App.exe");
        await File.WriteAllTextAsync(fakeAppExe, "exe", TestContext.Current.CancellationToken);

        var testRootSubKey = $@"Software\WinRackTests\{Guid.NewGuid():N}";
        var classesSubKey = $@"{testRootSubKey}\Classes";

        try
        {
            var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
            var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
            var auditWriter = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);

            var registrar = new ClassicContextMenuRegistrar(
                lockManager,
                journal,
                auditWriter,
                sandbox.TimeProvider,
                classesSubKey: classesSubKey);

            var initialCheck = await registrar.IsRegisteredAsync(TestContext.Current.CancellationToken);
            Assert.True(initialCheck.TryGetSuccess(out var isInitReg) && !isInitReg);

            var invalidExe = await registrar.RegisterAsync(@"\\server\share\WinRack.App.exe", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(invalidExe.TryGetFailure(out var invalidFailure));
            Assert.Equal(WinRackErrorCode.ValidationFailed, invalidFailure.Code);

            var regResult = await registrar.RegisterAsync(fakeAppExe, "添加到 WinRack", TestContext.Current.CancellationToken);
            Assert.True(regResult.TryGetSuccess(out var regMutation));
            Assert.True(regMutation.Changed);
            Assert.NotNull(regMutation.SnapshotId);

            // Idempotent re-register.
            var repeatReg = await registrar.RegisterAsync(fakeAppExe, "添加到 WinRack", TestContext.Current.CancellationToken);
            Assert.True(repeatReg.TryGetSuccess(out var repeatMutation));
            Assert.False(repeatMutation.Changed);

            var activeCheck = await registrar.IsRegisteredAsync(TestContext.Current.CancellationToken);
            Assert.True(activeCheck.TryGetSuccess(out var isNowReg) && isNowReg);

            foreach (var targetRoot in new[] { "*", "Directory" })
            {
                var verbPath = $@"{classesSubKey}\{targetRoot}\shell\AddToWinRack";
                using var verbKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(verbPath, writable: false);
                Assert.NotNull(verbKey);
                Assert.Equal("添加到 WinRack", verbKey.GetValue(string.Empty));
                Assert.Equal("Single", verbKey.GetValue("MultiSelectModel"));
                Assert.Equal($"{fakeAppExe},0", verbKey.GetValue("Icon"));

                using var commandKey = verbKey.OpenSubKey("command", writable: false);
                Assert.NotNull(commandKey);
                Assert.Null(commandKey.GetValue("MultiSelectModel"));
                Assert.Equal($"\"{fakeAppExe}\" --add-launch \"%1\"", commandKey.GetValue(string.Empty));
            }

            // Rollback deletes values and prunes empty AddToWinRack subkeys.
            var rollbackResult = await journal.RollbackAsync(regMutation.SnapshotId, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(rollbackResult.IsSuccess);

            foreach (var targetRoot in new[] { "*", "Directory" })
            {
                Assert.Null(Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{classesSubKey}\{targetRoot}\shell\AddToWinRack", writable: false));
            }

            // Re-register and test explicit UnregisterAsync cleanup-host path.
            Assert.True((await registrar.RegisterAsync(fakeAppExe, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            var unregResult = await registrar.UnregisterAsync(TestContext.Current.CancellationToken);
            Assert.True(unregResult.TryGetSuccess(out var unregMutation));
            Assert.True(unregMutation.Changed);

            var repeatUnreg = await registrar.UnregisterAsync(TestContext.Current.CancellationToken);
            Assert.True(repeatUnreg.TryGetSuccess(out var repeatUnregMutation));
            Assert.False(repeatUnregMutation.Changed);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRootSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task AliasCollisionDetectorValidatesSyntaxReservedWordsDuplicatesAndPathShadowing()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var externalBin = Path.Combine(sandbox.RootDirectory, "external-bin");
        Directory.CreateDirectory(externalBin);
        await File.WriteAllTextAsync(Path.Combine(externalBin, "mytool.cmd"), "@echo off", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(paths.RunDirectory, "selfonly.lnk"), "x", TestContext.Current.CancellationToken);

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = $@"{paths.RunDirectory};\\unc\share\bin;{externalBin}",
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
        };

        var detector = new AliasCollisionDetector(paths, environmentOverride: () => env);

        Assert.Equal(WinRackErrorCode.InvalidAlias, detector.CheckAlias(string.Empty).ErrorCode);
        Assert.Equal(WinRackErrorCode.InvalidAlias, detector.CheckAlias("bad space").ErrorCode);
        Assert.Equal(WinRackErrorCode.InvalidAlias, detector.CheckAlias("-leading").ErrorCode);
        Assert.Equal(WinRackErrorCode.InvalidAlias, detector.CheckAlias("trailing.").ErrorCode);
        Assert.Equal(WinRackErrorCode.InvalidAlias, detector.CheckAlias(new string('a', 33)).ErrorCode);

        foreach (var reserved in new[] { "cmd", "powershell", "winrack", "scoop", "vfox", "con", "nul.txt", "com1", "cmd.exe" })
        {
            var report = detector.CheckAlias(reserved);
            Assert.True(report.HasCollision);
            Assert.True(report.IsHardBlock);
            Assert.Equal(WinRackErrorCode.ReservedCommandConflict, report.ErrorCode);
        }

        var existing = new[]
        {
            new ShortcutEntry(
                "0123456789abcdef0123456789abcdef",
                "DemoApp",
                ShortcutOwner.UserCustom,
                null,
                null,
                ShortcutTargetKind.Executable,
                @"C:\Tools\demo.exe",
                null,
                null,
                null,
                sandbox.TimeProvider.GetUtcNow()),
        };

        var dupReport = detector.CheckAlias("demoapp", existing);
        Assert.Equal(AliasCollisionKind.DuplicateCatalogAlias, dupReport.Kind);
        Assert.Equal(WinRackErrorCode.ValidationFailed, dupReport.ErrorCode);
        Assert.False(detector.CheckAlias("demoapp", existing, excludeAliasId: "0123456789abcdef0123456789abcdef").HasCollision);

        var shadowed = detector.CheckAlias("mytool");
        Assert.Equal(AliasCollisionKind.ShadowedByPath, shadowed.Kind);
        Assert.Equal(WinRackErrorCode.AliasShadowed, shadowed.ErrorCode);
        Assert.False(shadowed.IsHardBlock);
        Assert.Contains(Path.Combine(externalBin, "mytool.cmd"), shadowed.ShadowingPaths, StringComparer.OrdinalIgnoreCase);

        // Files inside RunDirectory itself must NOT trigger shadowing.
        var selfOnly = detector.CheckAlias("selfonly");
        Assert.Equal(AliasCollisionKind.None, selfOnly.Kind);
        Assert.Equal(WinRackErrorCode.None, selfOnly.ErrorCode);
    }

    [Fact]
    public async Task ShortcutCatalogAndReconcilerHandleCrudCorruptionAndOnlyCleanBrokenScoopManagedEntries()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var externalBin = Path.Combine(sandbox.RootDirectory, "ext-path");
        Directory.CreateDirectory(externalBin);
        await File.WriteAllTextAsync(Path.Combine(externalBin, "shadowed.exe"), "ext", TestContext.Current.CancellationToken);

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = externalBin,
            ["PATHEXT"] = ".EXE;.CMD",
        };

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var auditWriter = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var fileService = new NativeShortcutFileService();
        Assert.True(Win32EnvironmentInterop.BroadcastEnvironmentChange(500));
        var detector = new AliasCollisionDetector(paths, environmentOverride: () => env);
        var catalog = new ShortcutCatalogService(paths, lockManager, fileService, detector, AtomicFileWriter.Default, auditWriter, sandbox.TimeProvider);
        var reconciler = new ShortcutReconciler(lockManager, catalog, auditWriter, sandbox.TimeProvider);

        var scoopOkExe = Path.Combine(sandbox.RootDirectory, "scoop", "apps", "okapp", "1.0", "ok.exe");
        var scoopDeadExe = Path.Combine(sandbox.RootDirectory, "scoop", "apps", "deadapp", "1.0", "dead.exe");
        var userOkExe = Path.Combine(sandbox.RootDirectory, "user", "keep.exe");
        var userBrokenExe = Path.Combine(sandbox.RootDirectory, "user", "missing.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(scoopOkExe)!);
        Directory.CreateDirectory(Path.GetDirectoryName(scoopDeadExe)!);
        Directory.CreateDirectory(Path.GetDirectoryName(userOkExe)!);
        Directory.CreateDirectory(Path.GetDirectoryName(userBrokenExe)!);
        await File.WriteAllTextAsync(scoopOkExe, "ok", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(scoopDeadExe, "dead", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(userOkExe, "keep", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(userBrokenExe, "broken", TestContext.Current.CancellationToken);

        // Shadowed alias fails unless AllowShadowedAlias is enabled.
        var shadowFail = await catalog.AddAsync(
            new ShortcutUpsertRequest("shadowed", ShortcutTargetKind.Executable, userOkExe),
            TestContext.Current.CancellationToken);
        Assert.True(shadowFail.TryGetFailure(out var shadowFailure));
        Assert.Equal(WinRackErrorCode.AliasShadowed, shadowFailure.Code);

        var shadowOk = await catalog.AddAsync(
            new ShortcutUpsertRequest("shadowed", ShortcutTargetKind.Executable, userOkExe, AllowShadowedAlias: true),
            TestContext.Current.CancellationToken);
        Assert.True(shadowOk.TryGetSuccess(out var shadowedEntry));
        Assert.True((await catalog.RemoveAsync(shadowedEntry.AliasId, requireScoopManaged: false, TestContext.Current.CancellationToken)).IsSuccess);

        // Populate catalog with ScoopManaged (ok + dead), UserCustom (ok + broken), URL, and unmanaged run/manual.lnk.
        var addScoopOk = await catalog.AddAsync(
            new ShortcutUpsertRequest("okapp", ShortcutTargetKind.Executable, scoopOkExe, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "okapp"),
            TestContext.Current.CancellationToken);
        var addScoopDead = await catalog.AddAsync(
            new ShortcutUpsertRequest("deadapp", ShortcutTargetKind.Executable, scoopDeadExe, ShortcutOwner.ScoopManaged, ShortcutScoopScope.Global, "deadapp"),
            TestContext.Current.CancellationToken);
        var addUserOk = await catalog.AddAsync(
            new ShortcutUpsertRequest("userok", ShortcutTargetKind.Executable, userOkExe, ShortcutOwner.UserCustom),
            TestContext.Current.CancellationToken);
        var addUserBroken = await catalog.AddAsync(
            new ShortcutUpsertRequest("userbroken", ShortcutTargetKind.Executable, userBrokenExe, ShortcutOwner.UserCustom),
            TestContext.Current.CancellationToken);
        var addUrl = await catalog.AddAsync(
            new ShortcutUpsertRequest("winrackweb", ShortcutTargetKind.Url, "https://winrack.chonkybird.com/"),
            TestContext.Current.CancellationToken);

        var addUserDrift = await catalog.AddAsync(
            new ShortcutUpsertRequest("userdrift", ShortcutTargetKind.Executable, userOkExe, ShortcutOwner.UserCustom),
            TestContext.Current.CancellationToken);

        Assert.True(addScoopOk.TryGetSuccess(out _));
        Assert.True(addScoopDead.TryGetSuccess(out var scoopDeadEntry));
        Assert.True(addUserOk.TryGetSuccess(out var userOkEntry));
        Assert.True(addUserBroken.TryGetSuccess(out _));
        Assert.True(addUserDrift.IsSuccess);
        Assert.True(addUrl.TryGetSuccess(out var urlEntry));

        var manualLnkPath = Path.Combine(paths.RunDirectory, "manual.lnk");
        Assert.True(fileService.CreateOrUpdateShortcut(manualLnkPath, ShortcutTargetKind.Executable, userOkExe).IsSuccess);

        // Overwrite userdrift.lnk externally to trigger TargetMismatch detection.
        Assert.True(fileService.CreateOrUpdateShortcut(
            Path.Combine(paths.RunDirectory, "userdrift.lnk"),
            ShortcutTargetKind.Executable,
            scoopOkExe).IsSuccess);

        // Headless remove requirement blocks UserCustom removal.
        var headlessBlock = await catalog.RemoveAsync(userOkEntry.AliasId, requireScoopManaged: true, TestContext.Current.CancellationToken);
        Assert.True(headlessBlock.TryGetFailure(out var headlessFailure));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, headlessFailure.Code);

        // UpdateAsync renames URL entry cleanly and removes old .url file.
        var updateUrl = await catalog.UpdateAsync(
            urlEntry.AliasId,
            new ShortcutUpsertRequest("winrackdocs", ShortcutTargetKind.Url, "https://winrack.chonkybird.com/guide"),
            TestContext.Current.CancellationToken);
        Assert.True(updateUrl.IsSuccess);
        Assert.False(File.Exists(Path.Combine(paths.RunDirectory, "winrackweb.url")));
        Assert.True(File.Exists(Path.Combine(paths.RunDirectory, "winrackdocs.url")));

        // Delete targets for scoopDead and userBroken, and remove userOk's .lnk to exercise ShortcutFileMissing.
        File.Delete(scoopDeadExe);
        File.Delete(userBrokenExe);
        File.Delete(Path.Combine(paths.RunDirectory, "userok.lnk"));

        var healthBefore = await catalog.InspectHealthAsync(TestContext.Current.CancellationToken);
        Assert.True(healthBefore.TryGetSuccess(out var diagnosticsBefore));
        Assert.Equal(ShortcutHealthStatus.Healthy, diagnosticsBefore.Single(d => d.Entry.Alias == "okapp").Status);
        Assert.Equal(ShortcutHealthStatus.TargetMissing, diagnosticsBefore.Single(d => d.Entry.Alias == "deadapp").Status);
        Assert.Equal(ShortcutHealthStatus.ShortcutFileMissing, diagnosticsBefore.Single(d => d.Entry.Alias == "userok").Status);
        Assert.Equal(ShortcutHealthStatus.TargetMissing, diagnosticsBefore.Single(d => d.Entry.Alias == "userbroken").Status);
        Assert.Equal(ShortcutHealthStatus.TargetMismatch, diagnosticsBefore.Single(d => d.Entry.Alias == "userdrift").Status);
        Assert.True(File.Exists(Path.Combine(paths.RunDirectory, "deadapp.lnk"))); // InspectHealthAsync is read-only.

        // ReconcileAsync cleans ONLY broken ScoopManaged; preserves UserCustom & manual.lnk.
        var reconcileResult = await reconciler.ReconcileAsync(TestContext.Current.CancellationToken);
        Assert.True(reconcileResult.TryGetSuccess(out var reconcile));
        Assert.Single(reconcile.RemovedScoopManagedEntries);
        Assert.Equal(scoopDeadEntry.AliasId, reconcile.RemovedScoopManagedEntries[0].AliasId);
        Assert.False(File.Exists(Path.Combine(paths.RunDirectory, "deadapp.lnk")));
        Assert.Equal(3, reconcile.PreservedBrokenUserEntries.Count); // userok + userbroken + userdrift
        Assert.Equal(2, reconcile.HealthyCount); // okapp + winrackdocs
        Assert.True(File.Exists(Path.Combine(paths.RunDirectory, "userbroken.lnk")));
        Assert.True(File.Exists(manualLnkPath));

        // RemoveByScoopAppAsync removes remaining ScoopManaged okapp.
        var removeByApp = await catalog.RemoveByScoopAppAsync("okapp", ShortcutScoopScope.User, TestContext.Current.CancellationToken);
        Assert.True(removeByApp.TryGetSuccess(out var removedAppEntries));
        Assert.Single(removedAppEntries);
        Assert.False(File.Exists(Path.Combine(paths.RunDirectory, "okapp.lnk")));

        // Corrupt shortcuts.json triggers backup + read-only degraded state blocking writes until explicit reset.
        await File.WriteAllTextAsync(paths.ShortcutsFilePath, "{broken-json", TestContext.Current.CancellationToken);
        var corruptLoad = await catalog.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(corruptLoad.TryGetSuccess(out var degraded));
        Assert.True(degraded.IsReadOnlyDegraded);
        Assert.NotNull(degraded.CorruptBackupPath);
        Assert.True(File.Exists(degraded.CorruptBackupPath));

        var blockedWrite = await catalog.AddAsync(
            new ShortcutUpsertRequest("aftercorrupt", ShortcutTargetKind.Executable, userOkExe),
            TestContext.Current.CancellationToken);
        Assert.True(blockedWrite.TryGetFailure(out var degradedFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, degradedFailure.Code);

        var resetResult = await catalog.ResetCorruptCatalogAsync(TestContext.Current.CancellationToken);
        Assert.True(resetResult.TryGetSuccess(out var resetDoc));
        Assert.Empty(resetDoc.Items);
        Assert.True(File.Exists(degraded.CorruptBackupPath));

        // schemaVersion > 1 blocks both LoadAsync and AddAsync without touching disk.
        const string futureJson = "{\"schemaVersion\":2,\"items\":[]}";
        await File.WriteAllTextAsync(paths.ShortcutsFilePath, futureJson, TestContext.Current.CancellationToken);
        var futureLoad = await catalog.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(futureLoad.TryGetFailure(out var futureLoadFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, futureLoadFailure.Code);

        var futureWrite = await catalog.AddAsync(
            new ShortcutUpsertRequest("blockedv2", ShortcutTargetKind.Executable, userOkExe),
            TestContext.Current.CancellationToken);
        Assert.True(futureWrite.TryGetFailure(out var futureWriteFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, futureWriteFailure.Code);
        Assert.Equal(futureJson, await File.ReadAllTextAsync(paths.ShortcutsFilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ServiceCollectionRegistersAllCoreLauncherServicesCleanly()
    {
        var services = new ServiceCollection();
        services.AddWinRackCoreFoundation(ProcessRole.Cli);
        services.AddWinRackCoreLauncher();

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<NativeShortcutFileService>());
        Assert.NotNull(provider.GetRequiredService<IUserPathRegistrar>());
        Assert.NotNull(provider.GetRequiredService<IContextMenuRegistrar>());
        Assert.NotNull(provider.GetRequiredService<AliasCollisionDetector>());
        Assert.Same(
            provider.GetRequiredService<ShortcutCatalogService>(),
            provider.GetRequiredService<IShortcutCatalogService>());
        Assert.NotNull(provider.GetRequiredService<ShortcutReconciler>());

        // Source-generated JSON round-trip with camelCase wire format for all Launcher DTOs.
        var entry = new ShortcutEntry(
            "0123456789abcdef0123456789abcdef",
            "demo",
            ShortcutOwner.UserCustom,
            null,
            null,
            ShortcutTargetKind.Executable,
            @"C:\Tools\demo.exe",
            "--flag",
            @"C:\Tools",
            null,
            new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var doc = new ShortcutsDocument(ShortcutsDocument.CurrentSchemaVersion, [entry]);
        var collision = new ShortcutCollisionReport("demo", AliasCollisionKind.ShadowedByPath, WinRackErrorCode.AliasShadowed, [@"C:\Win\demo.exe"], "shadow");
        var diag = new ShortcutDiagnosticItem(entry, ShortcutHealthStatus.Healthy, @"C:\run\demo.lnk", entry.TargetPath);
        var rec = new ShortcutReconcileResult([entry], [diag], 1);

        var entryJson = JsonSerializer.Serialize(entry, LauncherJsonContext.Default.ShortcutEntry);
        Assert.Contains("\"aliasId\":", entryJson, StringComparison.Ordinal);
        Assert.Equal(entry, JsonSerializer.Deserialize(entryJson, LauncherJsonContext.Default.ShortcutEntry));

        var docJson = JsonSerializer.Serialize(doc, LauncherJsonContext.Default.ShortcutsDocument);
        Assert.Equal(doc.SchemaVersion, JsonSerializer.Deserialize(docJson, LauncherJsonContext.Default.ShortcutsDocument)!.SchemaVersion);

        var colJson = JsonSerializer.Serialize(collision, LauncherJsonContext.Default.ShortcutCollisionReport);
        Assert.Equal(collision.Alias, JsonSerializer.Deserialize(colJson, LauncherJsonContext.Default.ShortcutCollisionReport)!.Alias);

        var diagJson = JsonSerializer.Serialize(diag, LauncherJsonContext.Default.ShortcutDiagnosticItem);
        Assert.Equal(diag.Status, JsonSerializer.Deserialize(diagJson, LauncherJsonContext.Default.ShortcutDiagnosticItem)!.Status);

        var recJson = JsonSerializer.Serialize(rec, LauncherJsonContext.Default.ShortcutReconcileResult);
        Assert.Equal(rec.HealthyCount, JsonSerializer.Deserialize(recJson, LauncherJsonContext.Default.ShortcutReconcileResult)!.HealthyCount);
    }

    [Fact]
    public async Task LauncherHandlesEdgeValidationCorruptModesFreshPathAndLockBusyContention()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var fileService = new NativeShortcutFileService();
        Assert.True(Win32EnvironmentInterop.BroadcastEnvironmentChange(500));
        var dummyExe = Path.Combine(sandbox.RootDirectory, "app.exe");
        var validDir = Path.Combine(sandbox.RootDirectory, "dir");
        Directory.CreateDirectory(validDir);
        await File.WriteAllTextAsync(dummyExe, "x", TestContext.Current.CancellationToken);

        // NativeShortcutFileService negative paths and corrupt .lnk/.url inputs.
        Assert.True(fileService.CreateOrUpdateShortcut(@"\\server\share\x.lnk", ShortcutTargetKind.Executable, dummyExe).IsFailure);
        Assert.True(fileService.CreateOrUpdateShortcut(Path.Combine(sandbox.RootDirectory, "b1.lnk"), (ShortcutTargetKind)99, dummyExe).IsFailure);
        Assert.True(fileService.CreateOrUpdateShortcut(Path.Combine(sandbox.RootDirectory, "b2.lnk"), ShortcutTargetKind.Executable, @"\\server\share\x.exe").IsFailure);
        Assert.True(fileService.CreateOrUpdateShortcut(Path.Combine(sandbox.RootDirectory, "b3.lnk"), ShortcutTargetKind.Executable, dummyExe, workingDirectory: @"relative\dir").IsFailure);
        Assert.True(fileService.CreateOrUpdateShortcut(Path.Combine(sandbox.RootDirectory, "b4.lnk"), ShortcutTargetKind.Executable, dummyExe, iconPath: @"\\unc\x.ico").IsFailure);
        Assert.True(fileService.CreateOrUpdateShortcut(Path.Combine(sandbox.RootDirectory, "b5.url"), ShortcutTargetKind.Url, "https://winrack.chonkybird.com/", iconPath: @"\\unc\x.ico").IsFailure);

        var missingLnk = Path.Combine(sandbox.RootDirectory, "missing.lnk");
        Assert.True(NativeShortcutFileService.ReadShortcut(missingLnk).IsFailure);
        Assert.True(NativeShortcutFileService.ReadShortcut(@"\\unc\share\x.lnk").IsFailure);
        Assert.True(NativeShortcutFileService.ReadShellLinkFlags(missingLnk).IsFailure);

        var corruptLnk = Path.Combine(sandbox.RootDirectory, "corrupt.lnk");
        await File.WriteAllBytesAsync(corruptLnk, [1, 2, 3, 4], TestContext.Current.CancellationToken);
        Assert.True(NativeShortcutFileService.ReadShortcut(corruptLnk).IsFailure);
        Assert.True(NativeShortcutFileService.ReadShellLinkFlags(corruptLnk).IsFailure);

        var emptyUrl = Path.Combine(sandbox.RootDirectory, "empty.url");
        await File.WriteAllTextAsync(emptyUrl, "[Other]\r\nFoo=Bar\r\n", TestContext.Current.CancellationToken);
        Assert.True(NativeShortcutFileService.ReadShortcut(emptyUrl).IsFailure);

        Assert.Equal("relative\\foo.exe", NativeShortcutFileService.NormalizeScoopVersionedPath("relative\\foo.exe", out var relNorm));
        Assert.False(relNorm);

        // Fresh UserPathRegistrar creation when Path does not exist initially -> complete deletion on remove.
        var testRootSubKey = $@"Software\WinRackTests\{Guid.NewGuid():N}";
        var freshEnvSubKey = $@"{testRootSubKey}\Environment";
        var classesSubKey = $@"{testRootSubKey}\Classes";
        try
        {
            var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
            var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
            var userPath = new UserPathRegistrar(paths, lockManager, journal, timeProvider: sandbox.TimeProvider, environmentSubKey: freshEnvSubKey, broadcastEnvironmentChange: false);
            Assert.True((await userPath.RemoveRunDirectoryAsync(TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await userPath.EnsureRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken)).IsSuccess);
            using (var createdKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(freshEnvSubKey, writable: false))
            {
                Assert.Equal(RegistryValueKind.ExpandString, createdKey!.GetValueKind("Path"));
            }

            Assert.True((await userPath.RemoveRunDirectoryAsync(TestContext.Current.CancellationToken)).IsSuccess);
            using (var cleanedKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(freshEnvSubKey, writable: false))
            {
                Assert.Null(cleanedKey!.GetValue("Path"));
            }

            // Preserve existing REG_SZ Path kind when no '%' variables are present.
            using (var strKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(freshEnvSubKey, writable: true))
            {
                strKey.SetValue("Path", @"C:\ExistingOnly", RegistryValueKind.String);
            }

            Assert.True((await userPath.EnsureRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken)).IsSuccess);
            using (var preservedStrKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(freshEnvSubKey, writable: false))
            {
                Assert.Equal(RegistryValueKind.String, preservedStrKey!.GetValueKind("Path"));
            }

            // ClassicContextMenuRegistrar overwrites misplaced MultiSelectModel under command and updates exe path.
            var exeV1 = Path.Combine(sandbox.AppDirectory, "v1.exe");
            var exeV2 = Path.Combine(sandbox.AppDirectory, "v2.exe");
            await File.WriteAllTextAsync(exeV1, "1", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(exeV2, "2", TestContext.Current.CancellationToken);

            var menu = new ClassicContextMenuRegistrar(lockManager, journal, timeProvider: sandbox.TimeProvider, classesSubKey: classesSubKey);
            Assert.True((await menu.UnregisterAsync(TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await menu.RegisterAsync(exeV1, "Old", TestContext.Current.CancellationToken)).IsSuccess);
            using (var misplacedCmd = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{classesSubKey}\*\shell\AddToWinRack\command", writable: true))
            {
                misplacedCmd.SetValue("MultiSelectModel", "Single", RegistryValueKind.String);
            }

            var updatedMenu = await menu.RegisterAsync(exeV2, "New", TestContext.Current.CancellationToken);
            Assert.True(updatedMenu.TryGetSuccess(out var menuDelta) && menuDelta.Changed);

            // Partial verb key without command subkey or MultiSelectModel reports IsRegisteredAsync == false.
            using (var partialKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{classesSubKey}\Directory\shell\AddToWinRack", writable: true))
            {
                partialKey!.DeleteValue("MultiSelectModel", throwOnMissingValue: false);
                partialKey.DeleteSubKeyTree("command", throwOnMissingSubKey: false);
            }

            Assert.True((await menu.IsRegisteredAsync(TestContext.Current.CancellationToken)).TryGetSuccess(out var partialReg) && !partialReg);
            Assert.True((await menu.RegisterAsync(exeV2, "New", TestContext.Current.CancellationToken)).IsSuccess);

            // Seed non-string legacy values before overwrite so snapshot serialization preserves and restores them.
            using (var legacyVerb = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{classesSubKey}\Directory\shell\AddToWinRack", writable: true))
            {
                legacyVerb.SetValue(string.Empty, LegacyMultiStringValues, RegistryValueKind.MultiString);
                legacyVerb.SetValue("Icon", LegacyBinaryValues, RegistryValueKind.Binary);
                legacyVerb.SetValue("MultiSelectModel", 42, RegistryValueKind.DWord);
            }

            var overwriteLegacy = await menu.RegisterAsync(exeV2, "Restored", TestContext.Current.CancellationToken);
            Assert.True(overwriteLegacy.TryGetSuccess(out var legacyDelta) && legacyDelta.Changed);
            Assert.True((await journal.RollbackAsync(legacyDelta.SnapshotId!, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);

            var menuNoJournal = new ClassicContextMenuRegistrar(lockManager, classesSubKey: classesSubKey);
            Assert.True((await menuNoJournal.RegisterAsync(exeV2, null, TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await menuNoJournal.UnregisterAsync(TestContext.Current.CancellationToken)).IsSuccess);

            // ShortcutCatalogService edge validations, clean initial load, and corrupt shapes.
            var detector = new AliasCollisionDetector(paths, environmentOverride: static () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            var catalog = new ShortcutCatalogService(paths, lockManager, fileService, detector, AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);
            var reconciler = new ShortcutReconciler(lockManager, catalog, timeProvider: sandbox.TimeProvider);

            var initialLoad = await catalog.LoadAsync(TestContext.Current.CancellationToken);
            Assert.True(initialLoad.TryGetSuccess(out var initState) && !initState.IsReadOnlyDegraded && initState.Document.Items.Count == 0);

            // Add Directory and Url-with-IconPath entries + same-path UpdateAsync + validation failures.
            var dirAdd = await catalog.AddAsync(new ShortcutUpsertRequest("workfolder", ShortcutTargetKind.Directory, validDir, Arguments: "--ignored"), TestContext.Current.CancellationToken);
            Assert.True(dirAdd.TryGetSuccess(out var dirEntry));
            Assert.Null(dirEntry.Arguments);
            var dirUpdateSamePath = await catalog.UpdateAsync(
                dirEntry.AliasId,
                new ShortcutUpsertRequest("workfolder", ShortcutTargetKind.Directory, validDir, IconPath: dummyExe),
                TestContext.Current.CancellationToken);
            Assert.True(dirUpdateSamePath.IsSuccess);
            Assert.True((await catalog.UpdateAsync(
                dirEntry.AliasId,
                new ShortcutUpsertRequest("badupd", ShortcutTargetKind.Url, "ftp://invalid"),
                TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.RemoveAsync(dirEntry.AliasId, false, TestContext.Current.CancellationToken)).IsSuccess);

            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("badscoop", ShortcutTargetKind.Executable, dummyExe, ShortcutOwner.ScoopManaged), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("baduwp", ShortcutTargetKind.Executable, @"shell:AppsFolder\x"), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("badwd", ShortcutTargetKind.Executable, dummyExe, WorkingDirectory: @"\\unc\share"), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("badico", ShortcutTargetKind.Executable, dummyExe, IconPath: @"relative\a.ico"), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("badurl", ShortcutTargetKind.Url, "not-a-url"), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("badurlico", ShortcutTargetKind.Url, "https://winrack.chonkybird.com/", IconPath: @"\\unc\bad.ico"), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.UpdateAsync(" ", new ShortcutUpsertRequest("x", ShortcutTargetKind.Executable, dummyExe), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.UpdateAsync("missingid", new ShortcutUpsertRequest("x", ShortcutTargetKind.Executable, dummyExe), TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.RemoveAsync(" ", false, TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.RemoveAsync("missingid", false, TestContext.Current.CancellationToken)).IsFailure);
            Assert.True((await catalog.RemoveByScoopAppAsync(" ", null, TestContext.Current.CancellationToken)).IsFailure);
            var noneRemoved = await catalog.RemoveByScoopAppAsync("nonexistent", null, TestContext.Current.CancellationToken);
            Assert.True(noneRemoved.TryGetSuccess(out var zeroRemoved) && zeroRemoved.Count == 0);

            foreach (var badPayload in new[]
                     {
                         string.Empty,
                         "[]",
                         "{\"schemaVersion\":0,\"items\":[]}",
                         "{\"schemaVersion\":1,\"items\":[{\"aliasId\":\"1\",\"alias\":\"ok\",\"owner\":\"UserCustom\",\"kind\":\"Executable\",\"targetPath\":\"\",\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}]}",
                     })
            {
                await File.WriteAllTextAsync(paths.ShortcutsFilePath, badPayload, TestContext.Current.CancellationToken);
                var corruptInspect = await catalog.InspectHealthAsync(TestContext.Current.CancellationToken);
                Assert.True(corruptInspect.TryGetFailure(out var ciFail));
                Assert.Equal(WinRackErrorCode.ConfigCorrupted, ciFail.Code);
                var reloadWhileDegraded = await catalog.LoadAsync(TestContext.Current.CancellationToken);
                Assert.True(reloadWhileDegraded.TryGetSuccess(out var degradedReload) && degradedReload.IsReadOnlyDegraded);
                Assert.True((await reconciler.ReconcileAsync(TestContext.Current.CancellationToken)).IsFailure);
                Assert.True((await catalog.ResetCorruptCatalogAsync(TestContext.Current.CancellationToken)).IsSuccess);
            }

            // Directly test ResetCorruptCatalogAsync when a corrupt shortcuts.json is still on disk.
            await File.WriteAllTextAsync(paths.ShortcutsFilePath, "{still-bad", TestContext.Current.CancellationToken);
            Assert.True((await catalog.ResetCorruptCatalogAsync(TestContext.Current.CancellationToken)).IsSuccess);

            await File.WriteAllTextAsync(paths.ShortcutsFilePath, "{\"schemaVersion\":2,\"items\":[]}", TestContext.Current.CancellationToken);
            Assert.True((await catalog.ResetCorruptCatalogAsync(TestContext.Current.CancellationToken)).TryGetFailure(out var v2ResetFail));
            Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, v2ResetFail.Code);
            File.Delete(paths.ShortcutsFilePath);

            // LockBusy contention across Launcher services using external exclusive file handle + CLI lock manager (2s timeout).
            using var busySandbox = new IsolatedWinRackSandbox();
            var busyPaths = busySandbox.CreatePathProvider(allowCustomHome: true);
            busyPaths.EnsureDirectoriesExist();
            using var lockHold = new FileStream(busyPaths.GetLockFilePath(LockDomain.Launcher), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            var cliLockManager = new FileCrossProcessLockManager(busyPaths, ProcessRole.Cli, busySandbox.TimeProvider);
            var busyUserPath = new UserPathRegistrar(busyPaths, cliLockManager, environmentSubKey: freshEnvSubKey, broadcastEnvironmentChange: false);
            var busyMenu = new ClassicContextMenuRegistrar(cliLockManager, classesSubKey: classesSubKey);
            var busyCatalog = new ShortcutCatalogService(busyPaths, cliLockManager, fileService, detector);
            var busyReconciler = new ShortcutReconciler(cliLockManager, busyCatalog);

            var ct = TestContext.Current.CancellationToken;
            var busyCodes = await Task.WhenAll(
                Task.Run(async () => { var r = await busyUserPath.EnsureRunDirectoryRegisteredAsync(ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyMenu.RegisterAsync(exeV1, cancellationToken: ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyMenu.UnregisterAsync(ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyCatalog.AddAsync(new ShortcutUpsertRequest("busy1", ShortcutTargetKind.Executable, dummyExe), ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyCatalog.UpdateAsync("busy1", new ShortcutUpsertRequest("busy1", ShortcutTargetKind.Executable, dummyExe), ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyCatalog.RemoveAsync("busy1", false, ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyCatalog.RemoveByScoopAppAsync("demo", null, ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyCatalog.ResetCorruptCatalogAsync(ct); r.TryGetFailure(out var f); return f.Code; }, ct),
                Task.Run(async () => { var r = await busyReconciler.ReconcileAsync(ct); r.TryGetFailure(out var f); return f.Code; }, ct));

            Assert.All(busyCodes, static code => Assert.Equal(WinRackErrorCode.LockBusy, code));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRootSubKey, throwOnMissingSubKey: false);
        }
    }

    private static async Task SpliceExtraDataBlockAsync(
        string lnkPath,
        uint flagBit,
        uint signature,
        string payloadText,
        CancellationToken cancellationToken)
    {
        var origBytes = await File.ReadAllBytesAsync(lnkPath, cancellationToken);
        var origFlags = BinaryPrimitives.ReadUInt32LittleEndian(origBytes.AsSpan(0x14, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(origBytes.AsSpan(0x14, 4), origFlags | flagBit);

        var block = new byte[788];
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(0, 4), 788u);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4, 4), signature);
        Encoding.ASCII.GetBytes(payloadText).CopyTo(block.AsSpan(8));
        Encoding.Unicode.GetBytes(payloadText).CopyTo(block.AsSpan(268));

        var splicedBytes = new byte[origBytes.Length - 4 + block.Length + 4];
        origBytes.AsSpan(0, origBytes.Length - 4).CopyTo(splicedBytes);
        block.AsSpan().CopyTo(splicedBytes.AsSpan(origBytes.Length - 4));
        await File.WriteAllBytesAsync(lnkPath, splicedBytes, cancellationToken);
    }

    private static void CreateDirectoryJunction(string linkPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        process.WaitForExit(10_000);
        Assert.Equal(0, process.ExitCode);
    }

    private static void WriteShellAppsFolderLnk(string outputPath)
    {
        // Standard MS-SHLLINK RootFolder SHITEMID for FOLDERID_AppsFolder ({4234D49B-0245-4DF3-B780-3893943456E1}).
        byte[] appsFolderPidl = new byte[22];
        appsFolderPidl[0] = 0x14;
        appsFolderPidl[1] = 0x00;
        appsFolderPidl[2] = 0x1F;
        appsFolderPidl[3] = 0x80;
        new Guid("4234D49B-0245-4DF3-B780-3893943456E1").TryWriteBytes(appsFolderPidl.AsSpan(4, 16));

        var totalLength = 76 + 2 + appsFolderPidl.Length + 4;
        var lnkBytes = new byte[totalLength];
        BinaryPrimitives.WriteUInt32LittleEndian(lnkBytes.AsSpan(0, 4), 0x4Cu);
        new Guid("00021401-0000-0000-C000-000000000046").TryWriteBytes(lnkBytes.AsSpan(4, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(lnkBytes.AsSpan(0x14, 4), 0x00000001u); // HasLinkTargetIDList
        BinaryPrimitives.WriteUInt16LittleEndian(lnkBytes.AsSpan(76, 2), (ushort)appsFolderPidl.Length);
        appsFolderPidl.CopyTo(lnkBytes.AsSpan(78));

        File.WriteAllBytes(outputPath, lnkBytes);
    }
}
