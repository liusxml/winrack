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
        Assert.NotEqual(ShellLinkDataOptions.None, flags & ShellLinkDataOptions.ForceNoLinkInfo);
        Assert.NotEqual(ShellLinkDataOptions.None, flags & ShellLinkDataOptions.ForceNoLinkTrack);
        Assert.NotEqual(ShellLinkDataOptions.None, flags & ShellLinkDataOptions.DisableLinkPathTracking);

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

        // 1. Real .lnk spliced with SLDF_HAS_EXP_SZ + EXP_SZ_LINK and SLDF_HAS_EXP_ICON_SZ + EXP_SZ_ICON_SIG
        //    (clearing DisableLinkPathTracking so EnvironmentVariableDataBlock is honored per MS-SHLLINK).
        var expLnk = Path.Combine(sandbox.RootDirectory, "exp.lnk");
        Assert.True(service.CreateOrUpdateShortcut(expLnk, ShortcutTargetKind.Executable, dummyExe).IsSuccess);

        const string envTarget = @"%SystemRoot%\System32\notepad.exe";
        const string envIcon = @"%SystemRoot%\System32\shell32.dll";
        await SpliceExtraDataBlockAsync(expLnk, 0x00000200u, 0xA0000001u, envTarget, TestContext.Current.CancellationToken, clearDisableLinkPathTracking: true);
        await SpliceExtraDataBlockAsync(expLnk, 0x00004000u, 0xA0000007u, envIcon, TestContext.Current.CancellationToken, clearDisableLinkPathTracking: true);

        var expRead = NativeShortcutFileService.ReadShortcut(expLnk);
        Assert.True(expRead.TryGetSuccess(out var expMeta));
        Assert.True(expMeta.WasExpandedFromEnvVar);
        Assert.Equal(Environment.ExpandEnvironmentVariables(envTarget), expMeta.TargetPath, ignoreCase: true);
        Assert.Equal(Environment.ExpandEnvironmentVariables(envIcon), expMeta.IconPath, ignoreCase: true);

        // 1b. When SLDF_DISABLE_LINK_PATH_TRACKING is ALSO set alongside HasExpSz, MS-SHLLINK ignores EXP_SZ_LINK.
        var disabledExpLnk = Path.Combine(sandbox.RootDirectory, "exp-disabled.lnk");
        Assert.True(service.CreateOrUpdateShortcut(disabledExpLnk, ShortcutTargetKind.Executable, dummyExe).IsSuccess);
        await SpliceExtraDataBlockAsync(
            disabledExpLnk,
            0x00000200u | 0x00100000u,
            0xA0000001u,
            envTarget,
            TestContext.Current.CancellationToken,
            clearDisableLinkPathTracking: false);
        var disabledExpRead = NativeShortcutFileService.ReadShortcut(disabledExpLnk);
        Assert.True(disabledExpRead.TryGetSuccess(out var disabledExpMeta));
        Assert.Equal(dummyExe, disabledExpMeta.TargetPath, ignoreCase: true);
        Assert.False(disabledExpMeta.WasExpandedFromEnvVar);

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
            "\"C:\\WinRack --add-launch builds\\WinRack.App.exe\" --add-launch \"D:\\\"",
            out var quotedExeWithFlag));
        Assert.Equal(@"D:\", quotedExeWithFlag);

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
        var removedScoopEntry = Assert.Single(reconcile.RemovedScoopManagedEntries);
        Assert.Equal(scoopDeadEntry.AliasId, removedScoopEntry.AliasId);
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
        var dummyExe = Path.Combine(sandbox.RootDirectory, "app.exe");
        var validDir = Path.Combine(sandbox.RootDirectory, "dir");
        Directory.CreateDirectory(validDir);
        await File.WriteAllTextAsync(dummyExe, "x", TestContext.Current.CancellationToken);

        // Plain non-Scoop apps/demo/current directory (without junction or manifest.json) is NOT normalized.
        var nonScoopStable = Path.Combine(sandbox.RootDirectory, "plain", "apps", "demo", "stable");
        var nonScoopCurrent = Path.Combine(sandbox.RootDirectory, "plain", "apps", "demo", "current");
        Directory.CreateDirectory(nonScoopStable);
        Directory.CreateDirectory(nonScoopCurrent);
        var plainExe = Path.Combine(nonScoopStable, "demo.exe");
        await File.WriteAllTextAsync(plainExe, "x", TestContext.Current.CancellationToken);
        Assert.Equal(plainExe, NativeShortcutFileService.NormalizeScoopVersionedPath(plainExe, out var nonScoopNorm), ignoreCase: true);
        Assert.False(nonScoopNorm);

        // Local paths containing "AppsFolder" segment are allowed; UTF-8 BOM .url parses cleanly; URL case mismatch is detected.
        var localAppsFolderExe = Path.Combine(sandbox.RootDirectory, "Tools", "AppsFolder", "viewer.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(localAppsFolderExe)!);
        await File.WriteAllTextAsync(localAppsFolderExe, "v", TestContext.Current.CancellationToken);
        var localAppsLnk = Path.Combine(sandbox.RootDirectory, "appsfolder-local.lnk");
        Assert.True(fileService.CreateOrUpdateShortcut(localAppsLnk, ShortcutTargetKind.Executable, localAppsFolderExe).IsSuccess);
        Assert.True(NativeShortcutFileService.ReadShortcut(localAppsLnk).IsSuccess);

        var bomUrl = Path.Combine(sandbox.RootDirectory, "bom.url");
        await File.WriteAllTextAsync(
            bomUrl,
            "[InternetShortcut]\r\nURL=https://winrack.chonkybird.com/Guide\r\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            TestContext.Current.CancellationToken);
        var bomRead = NativeShortcutFileService.ReadShortcut(bomUrl);
        Assert.True(bomRead.TryGetSuccess(out var bomMeta));
        Assert.Equal("https://winrack.chonkybird.com/Guide", bomMeta.TargetPath);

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

            // Preserve existing REG_SZ Path kind without expanding literal %VAR% strings into false matches.
            var testEnvVarName = $"WINRACK_TEST_{Guid.NewGuid():N}";
            Environment.SetEnvironmentVariable(testEnvVarName, paths.DataRoot);
            try
            {
                using (var strKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(freshEnvSubKey, writable: true))
                {
                    strKey.SetValue("Path", $"%{testEnvVarName}%\\run;C:\\ExistingOnly", RegistryValueKind.String);
                }

                var literalCheck = await userPath.IsRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken);
                Assert.True(literalCheck.TryGetSuccess(out var isLiteralReg) && !isLiteralReg);
                Assert.True((await userPath.EnsureRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken)).IsSuccess);
                using (var preservedStrKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(freshEnvSubKey, writable: false))
                {
                    Assert.Equal(RegistryValueKind.String, preservedStrKey!.GetValueKind("Path"));
                    var val = preservedStrKey.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    Assert.Contains($"%{testEnvVarName}%\\run", val, StringComparison.Ordinal);
                    Assert.Contains(paths.RunDirectory, val, StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(testEnvVarName, null);
            }

            // Semicolon inside custom WINRACK_HOME / run path is rejected cleanly.
            var semicolonHome = Path.Combine(sandbox.RootDirectory, "Work;Archive", "WinRack");
            var semiPaths = sandbox.CreatePathProvider(allowCustomHome: true, customHome: semicolonHome);
            var semiUserPath = new UserPathRegistrar(semiPaths, lockManager, environmentSubKey: freshEnvSubKey, broadcastEnvironmentChange: false);
            var semiReg = await semiUserPath.EnsureRunDirectoryRegisteredAsync(TestContext.Current.CancellationToken);
            Assert.True(semiReg.TryGetFailure(out var semiFailure));
            Assert.Equal(WinRackErrorCode.ValidationFailed, semiFailure.Code);

            // Four independent DataRoots starting absent from PATH serialize shared HKCU updates concurrently without losing any entry.
            using (var resetEnvKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(freshEnvSubKey, writable: true))
            {
                resetEnvKey.SetValue("Path", @"C:\ExistingOnly", RegistryValueKind.ExpandString);
            }

            var sandboxes = new[]
            {
                new IsolatedWinRackSandbox(),
                new IsolatedWinRackSandbox(),
                new IsolatedWinRackSandbox(),
                new IsolatedWinRackSandbox(),
            };
            try
            {
                var registrars = new UserPathRegistrar[sandboxes.Length];
                var expectedDirs = new string[sandboxes.Length];
                for (var i = 0; i < sandboxes.Length; i++)
                {
                    var itemPaths = sandboxes[i].CreatePathProvider(allowCustomHome: true);
                    itemPaths.EnsureDirectoriesExist();
                    var itemLock = new FileCrossProcessLockManager(itemPaths, ProcessRole.Gui, sandboxes[i].TimeProvider);
                    registrars[i] = new UserPathRegistrar(itemPaths, itemLock, environmentSubKey: freshEnvSubKey, broadcastEnvironmentChange: false);
                    expectedDirs[i] = itemPaths.RunDirectory;
                }

                var ctSerial = TestContext.Current.CancellationToken;
                var gateStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pendingTasks = registrars.Select(r => Task.Run(async () =>
                {
                    await gateStart.Task.ConfigureAwait(false);
                    return await r.EnsureRunDirectoryRegisteredAsync(ctSerial).ConfigureAwait(false);
                }, ctSerial)).ToArray();
                gateStart.TrySetResult();

                var concurrentResults = await Task.WhenAll(pendingTasks);
                Assert.All(concurrentResults, static res =>
                    Assert.True(res.TryGetSuccess(out var delta) && delta.Changed));

                foreach (var r in registrars)
                {
                    Assert.True((await r.IsRunDirectoryRegisteredAsync(ctSerial)).TryGetSuccess(out var isReg) && isReg);
                }

                using var finalEnvKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(freshEnvSubKey, writable: false);
                var combinedRaw = finalEnvKey!.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
                foreach (var dir in expectedDirs)
                {
                    Assert.Contains(dir, combinedRaw, StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                foreach (var sb in sandboxes)
                {
                    sb.Dispose();
                }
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
                         "{\"schemaVersion\":1,\"items\":[{\"aliasId\":\"1\",\"alias\":\"C:\\\\evil\",\"owner\":\"UserCustom\",\"kind\":\"Executable\",\"targetPath\":\"C:\\\\a.exe\",\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}]}",
                         "{\"schemaVersion\":1,\"items\":[{\"aliasId\":\"1\",\"alias\":\"dup\",\"owner\":\"UserCustom\",\"kind\":\"Executable\",\"targetPath\":\"C:\\\\a.exe\",\"createdAtUtc\":\"2026-12-08T00:00:00Z\"},{\"aliasId\":\"2\",\"alias\":\"DUP\",\"owner\":\"UserCustom\",\"kind\":\"Executable\",\"targetPath\":\"C:\\\\b.exe\",\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}]}",
                     })
            {
                await File.WriteAllTextAsync(paths.ShortcutsFilePath, badPayload, TestContext.Current.CancellationToken);
                var corruptInspect = await catalog.InspectHealthAsync(TestContext.Current.CancellationToken);
                Assert.True(corruptInspect.TryGetFailure(out var ciFail));
                Assert.Equal(WinRackErrorCode.ConfigCorrupted, ciFail.Code);
                // InspectHealthAsync is read-only and leaves malformed shortcuts.json untouched until mutator/Load runs.
                Assert.True(File.Exists(paths.ShortcutsFilePath));
                var reloadWhileCorrupt = await catalog.LoadAsync(TestContext.Current.CancellationToken);
                Assert.True(reloadWhileCorrupt.TryGetSuccess(out var degradedReload) && degradedReload.IsReadOnlyDegraded);
                Assert.True((await reconciler.ReconcileAsync(TestContext.Current.CancellationToken)).IsFailure);
                Assert.True((await catalog.ResetCorruptCatalogAsync(TestContext.Current.CancellationToken)).IsSuccess);
            }

            // Do not overwrite pre-existing unmanaged file in run/ on AddAsync; do not allow Reset on valid catalog; preserve URL case sensitivity.
            var unmanagedCollisionPath = Path.Combine(paths.RunDirectory, "existingmanual.lnk");
            await File.WriteAllTextAsync(unmanagedCollisionPath, "manual-bytes", TestContext.Current.CancellationToken);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("existingmanual", ShortcutTargetKind.Executable, dummyExe), TestContext.Current.CancellationToken)).IsFailure);
            Assert.Equal("manual-bytes", await File.ReadAllTextAsync(unmanagedCollisionPath, TestContext.Current.CancellationToken));
            Assert.True((await catalog.ResetCorruptCatalogAsync(TestContext.Current.CancellationToken)).IsFailure);

            var caseUrl = await catalog.AddAsync(new ShortcutUpsertRequest("caseurl", ShortcutTargetKind.Url, "https://winrack.chonkybird.com/Guide"), TestContext.Current.CancellationToken);
            Assert.True(caseUrl.TryGetSuccess(out var caseUrlEntry));
            await File.WriteAllTextAsync(
                Path.Combine(paths.RunDirectory, "caseurl.url"),
                "[InternetShortcut]\r\nURL=https://winrack.chonkybird.com/guide\r\n",
                TestContext.Current.CancellationToken);
            var urlCaseHealth = await catalog.InspectHealthAsync(TestContext.Current.CancellationToken);
            Assert.True(urlCaseHealth.TryGetSuccess(out var urlCaseDiags));
            Assert.Equal(ShortcutHealthStatus.TargetMismatch, urlCaseDiags.Single(d => d.Entry.AliasId == caseUrlEntry.AliasId).Status);

            // Locked shortcut file prevents RemoveAsync from dropping the manifest entry.
            using (var lockShortcut = new FileStream(Path.Combine(paths.RunDirectory, "caseurl.url"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var blockedRemove = await catalog.RemoveAsync(caseUrlEntry.AliasId, false, TestContext.Current.CancellationToken);
                Assert.True(blockedRemove.TryGetFailure(out var blockedRmFail));
                Assert.Equal(WinRackErrorCode.GeneralError, blockedRmFail.Code);
            }

            Assert.True((await catalog.RemoveAsync(caseUrlEntry.AliasId, false, TestContext.Current.CancellationToken)).IsSuccess);

            // schemaVersion: 2 with null items returns UnsupportedSchemaVersion (not ConfigCorrupted).
            await File.WriteAllTextAsync(paths.ShortcutsFilePath, "{\"schemaVersion\":2,\"items\":null}", TestContext.Current.CancellationToken);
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

    [Fact]
    public async Task UserPathAndContextMenuRegistrarsCoverValidationJournalAndIoFailurePaths()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var dummyExe = Path.Combine(sandbox.AppDirectory, "WinRack.App.exe");
        await File.WriteAllTextAsync(dummyExe, "app", ct);

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var testRootSubKey = $@"Software\WinRackTests\{Guid.NewGuid():N}";
        var envSubKey = $@"{testRootSubKey}\Environment";
        var classesSubKey = $@"{testRootSubKey}\Classes";

        try
        {
            // Semicolon RunDirectory rejected by IsRunDirectoryRegisteredAsync, Ensure, and Remove.
            var semiHome = Path.Combine(sandbox.RootDirectory, "bad;home", "WinRack");
            var semiPaths = sandbox.CreatePathProvider(allowCustomHome: true, customHome: semiHome);
            var semiUserPath = new UserPathRegistrar(semiPaths, lockManager, environmentSubKey: envSubKey, broadcastEnvironmentChange: false);
            Assert.True((await semiUserPath.IsRunDirectoryRegisteredAsync(ct)).TryGetFailure(out var semiCheckFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, semiCheckFail.Code);
            Assert.True((await semiUserPath.EnsureRunDirectoryRegisteredAsync(ct)).TryGetFailure(out var semiEnsureFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, semiEnsureFail.Code);
            Assert.True((await semiUserPath.RemoveRunDirectoryAsync(ct)).TryGetFailure(out var semiRemoveFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, semiRemoveFail.Code);

            // Empty Environment key without Path value reports IsRunDirectoryRegistered == false.
            using (var emptyEnvKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(envSubKey, writable: true))
            {
                Assert.NotNull(emptyEnvKey);
            }

            var userPath = new UserPathRegistrar(paths, lockManager, environmentSubKey: envSubKey, broadcastEnvironmentChange: false);
            var emptyKeyCheck = await userPath.IsRunDirectoryRegisteredAsync(ct);
            Assert.True(emptyKeyCheck.TryGetSuccess(out var emptyRegistered));
            Assert.False(emptyRegistered);

            // Literal '%' RunDirectory is rejected when appending to REG_EXPAND_SZ, allowed literally on REG_SZ, and creates REG_SZ when absent.
            using (var expandEnvKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(envSubKey, writable: true))
            {
                expandEnvKey.SetValue("Path", @"C:\ExistingOnly", RegistryValueKind.ExpandString);
            }

            var pctHome = Path.Combine(sandbox.RootDirectory, "%PCT%Home", "WinRack");
            var pctPaths = sandbox.CreatePathProvider(allowCustomHome: true, customHome: pctHome);
            var pctUserPath = new UserPathRegistrar(pctPaths, lockManager, environmentSubKey: envSubKey, broadcastEnvironmentChange: false);
            Assert.True((await pctUserPath.EnsureRunDirectoryRegisteredAsync(ct)).TryGetFailure(out var pctExpandFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, pctExpandFail.Code);

            using (var regSzKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(envSubKey, writable: true))
            {
                regSzKey.SetValue("Path", @"C:\ExistingOnly", RegistryValueKind.String);
            }

            Assert.True((await pctUserPath.EnsureRunDirectoryRegisteredAsync(ct)).TryGetSuccess(out var pctSzDelta) && pctSzDelta.Changed);
            Assert.True((await pctUserPath.IsRunDirectoryRegisteredAsync(ct)).TryGetSuccess(out var pctSzPresent) && pctSzPresent);

            using (var freshClearKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(envSubKey, writable: true))
            {
                freshClearKey.DeleteValue("Path", throwOnMissingValue: false);
            }

            Assert.True((await pctUserPath.EnsureRunDirectoryRegisteredAsync(ct)).TryGetSuccess(out var pctFreshDelta) && pctFreshDelta.Changed);
            using (var createdPctKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(envSubKey, writable: false))
            {
                Assert.Equal(RegistryValueKind.String, createdPctKey!.GetValueKind("Path"));
            }

            Assert.True((await pctUserPath.IsRunDirectoryRegisteredAsync(ct)).TryGetSuccess(out var pctFreshPresent) && pctFreshPresent);

            // IOException during RunDirectory creation triggers audit + GeneralError without writing HKCU.
            using var ioSandbox = new IsolatedWinRackSandbox();
            var ioPaths = ioSandbox.CreatePathProvider(allowCustomHome: true);
            Directory.CreateDirectory(ioPaths.DataRoot);
            Directory.CreateDirectory(ioPaths.LocksDirectory);
            await File.WriteAllTextAsync(ioPaths.RunDirectory, "blocking-file", ct);
            var ioLockManager = new FileCrossProcessLockManager(ioPaths, ProcessRole.Gui, ioSandbox.TimeProvider);
            var ioUserPath = new UserPathRegistrar(ioPaths, ioLockManager, environmentSubKey: envSubKey, broadcastEnvironmentChange: false);
            Assert.True((await ioUserPath.EnsureRunDirectoryRegisteredAsync(ct)).TryGetFailure(out var dirIoFail));
            Assert.Equal(WinRackErrorCode.GeneralError, dirIoFail.Code);

            // Snapshot journal returning WinRackResult.Fail aborts UserPath & ContextMenu mutations cleanly.
            using var badJournalSandbox = new IsolatedWinRackSandbox();
            var badJournalPaths = badJournalSandbox.CreatePathProvider(allowCustomHome: true);
            Directory.CreateDirectory(badJournalPaths.DataRoot);
            await File.WriteAllTextAsync(badJournalPaths.SnapshotsDirectory, "block-snapshots", ct);
            var badJournal = new FileChangeJournal(badJournalPaths, AtomicFileWriter.Default, badJournalSandbox.TimeProvider, lockManager: lockManager);

            var userPathBadJournal = new UserPathRegistrar(paths, lockManager, badJournal, environmentSubKey: envSubKey, broadcastEnvironmentChange: false);
            Assert.True((await userPathBadJournal.EnsureRunDirectoryRegisteredAsync(ct)).IsFailure);

            var menuBadJournal = new ClassicContextMenuRegistrar(lockManager, badJournal, classesSubKey: classesSubKey);
            Assert.True((await menuBadJournal.RegisterAsync(dummyExe, cancellationToken: ct)).IsFailure);

            // Blocking .journal.lock with a directory triggers UnauthorizedAccessException catch handlers in registrars.
            var trapJournalLockPath = Path.Combine(paths.SnapshotsDirectory, ".journal.lock");
            Directory.CreateDirectory(trapJournalLockPath);
            try
            {
                var trapJournal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
                var trapUserPath = new UserPathRegistrar(paths, lockManager, trapJournal, environmentSubKey: envSubKey, broadcastEnvironmentChange: false);
                Assert.True((await trapUserPath.EnsureRunDirectoryRegisteredAsync(ct)).TryGetFailure(out var trapPathFail));
                Assert.Equal(WinRackErrorCode.GeneralError, trapPathFail.Code);

                var trapMenu = new ClassicContextMenuRegistrar(lockManager, trapJournal, classesSubKey: classesSubKey);
                Assert.True((await trapMenu.RegisterAsync(dummyExe, cancellationToken: ct)).TryGetFailure(out var trapRegFail));
                Assert.Equal(WinRackErrorCode.GeneralError, trapRegFail.Code);

                var goodMenuForSeed = new ClassicContextMenuRegistrar(lockManager, classesSubKey: classesSubKey);
                Assert.True((await goodMenuForSeed.RegisterAsync(dummyExe, cancellationToken: ct)).IsSuccess);
                Assert.True((await trapMenu.UnregisterAsync(ct)).TryGetFailure(out var trapUnregFail));
                Assert.Equal(WinRackErrorCode.GeneralError, trapUnregFail.Code);
            }
            finally
            {
                if (Directory.Exists(trapJournalLockPath))
                {
                    Directory.Delete(trapJournalLockPath, recursive: true);
                }
            }

            // Context menu partial registry states, missing command placeholder, and selective subkey cleanup.
            var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
            var goodMenu = new ClassicContextMenuRegistrar(lockManager, journal, classesSubKey: classesSubKey);
            Assert.True((await goodMenu.RegisterAsync(dummyExe, cancellationToken: ct)).IsSuccess);

            using (var cmdKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{classesSubKey}\*\shell\AddToWinRack\command", writable: true))
            {
                cmdKey!.SetValue(string.Empty, $"\"{dummyExe}\" --add-launch");
            }

            Assert.True((await goodMenu.IsRegisteredAsync(ct)).TryGetSuccess(out var missingPlaceholderReg));
            Assert.False(missingPlaceholderReg);

            // Unregister failure when snapshot journal fails, then remove command subkey on Directory branch and unregister cleanly.
            Assert.True((await menuBadJournal.UnregisterAsync(ct)).IsFailure);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree($@"{classesSubKey}\Directory\shell\AddToWinRack\command", throwOnMissingSubKey: false);
            Assert.True((await goodMenu.UnregisterAsync(ct)).TryGetSuccess(out var partialUnreg));
            Assert.True(partialUnreg.Changed);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRootSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task ShortcutCatalogHandlesIoErrorsReadOnlyRollbackCorruptAndLockContentionEdgePaths()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var fileService = new NativeShortcutFileService();
        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var detector = new AliasCollisionDetector(paths, environmentOverride: static () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var catalog = new ShortcutCatalogService(paths, lockManager, fileService, detector, AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);

        var dummyExe = Path.Combine(sandbox.RootDirectory, "app.exe");
        var otherExe = Path.Combine(sandbox.RootDirectory, "other.exe");
        await File.WriteAllTextAsync(dummyExe, "app", ct);
        await File.WriteAllTextAsync(otherExe, "other", ct);

        try
        {
            // Clean empty state before any file exists.
            var emptyInspect = await catalog.InspectHealthAsync(ct);
            Assert.True(emptyInspect.TryGetSuccess(out var emptyDiags));
            Assert.Empty(emptyDiags);
            Assert.True((await catalog.ResetCorruptCatalogAsync(ct)).TryGetFailure(out var noBackupResetFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, noBackupResetFail.Code);

            // ResetCorruptCatalogAsync directly on unbacked-up corrupt shortcuts.json creates backup and resets;
            // InspectHealthAsync when shortcuts.json is removed while backup exists reports ConfigCorrupted.
            await File.WriteAllTextAsync(paths.ShortcutsFilePath, "{corrupt-direct", ct);
            var directReset = await catalog.ResetCorruptCatalogAsync(ct);
            Assert.True(directReset.TryGetSuccess(out var directResetDoc));
            Assert.Empty(directResetDoc.Items);

            File.Delete(paths.ShortcutsFilePath);
            var missingWithBackupHealth = await catalog.InspectHealthAsync(ct);
            Assert.True(missingWithBackupHealth.TryGetFailure(out var backupHealthFail));
            Assert.Equal(WinRackErrorCode.ConfigCorrupted, backupHealthFail.Code);
            foreach (var bak in Directory.GetFiles(paths.DataRoot, "shortcuts.corrupt-*.bak"))
            {
                File.Delete(bak);
            }

            // schemaVersion: 2 rejected by InspectHealthAsync and ResetCorruptCatalogAsync.
            await File.WriteAllTextAsync(paths.ShortcutsFilePath, "{\"schemaVersion\":2,\"items\":[]}", ct);
            Assert.True((await catalog.InspectHealthAsync(ct)).TryGetFailure(out var v2InspectFail));
            Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, v2InspectFail.Code);
            Assert.True((await catalog.ResetCorruptCatalogAsync(ct)).TryGetFailure(out var v2EmptyResetFail));
            Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, v2EmptyResetFail.Code);
            File.Delete(paths.ShortcutsFilePath);

            // AddAsync directly on unbacked-up corrupt shortcuts.json triggers backup + ConfigCorrupted.
            await File.WriteAllTextAsync(paths.ShortcutsFilePath, "{corrupt-on-add", ct);
            var addOnCorrupt = await catalog.AddAsync(new ShortcutUpsertRequest("afterbad", ShortcutTargetKind.Executable, dummyExe), ct);
            Assert.True(addOnCorrupt.TryGetFailure(out var addCorruptFail));
            Assert.Equal(WinRackErrorCode.ConfigCorrupted, addCorruptFail.Code);
            Assert.True((await catalog.ResetCorruptCatalogAsync(ct)).IsSuccess);

            // Populate UserCustom and ScoopManaged entries and verify valid LoadAsync, validation rejections, and corrupt .lnk inspection.
            var addUser = await catalog.AddAsync(new ShortcutUpsertRequest("mytool", ShortcutTargetKind.Executable, dummyExe), ct);
            Assert.True(addUser.TryGetSuccess(out var userEntry));
            var addScoop = await catalog.AddAsync(
                new ShortcutUpsertRequest("scooptool", ShortcutTargetKind.Executable, dummyExe, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "scoopapp"),
                ct);
            Assert.True(addScoop.TryGetSuccess(out var scoopEntry));

            var validLoad = await catalog.LoadAsync(ct);
            Assert.True(validLoad.TryGetSuccess(out var loadedState));
            Assert.False(loadedState.IsReadOnlyDegraded);
            Assert.Equal(2, loadedState.Document.Items.Count);

            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("bad alias!", ShortcutTargetKind.Executable, dummyExe), ct)).IsFailure);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("mytool", ShortcutTargetKind.Executable, otherExe), ct)).IsFailure);
            Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("badenum", (ShortcutTargetKind)99, dummyExe), ct)).IsFailure);
            Assert.True((await catalog.UpdateAsync(userEntry.AliasId, new ShortcutUpsertRequest("scooptool", ShortcutTargetKind.Executable, dummyExe), ct)).IsFailure);

            var userLnkPath = Path.Combine(paths.RunDirectory, "mytool.lnk");
            await File.WriteAllBytesAsync(userLnkPath, LegacyBinaryValues, ct);
            var corruptLnkHealth = await catalog.InspectHealthAsync(ct);
            Assert.True(corruptLnkHealth.TryGetSuccess(out var corruptLnkDiags));
            Assert.Equal(ShortcutHealthStatus.ShortcutFileMissing, corruptLnkDiags.Single(d => d.Entry.AliasId == userEntry.AliasId).Status);
            Assert.True((await catalog.UpdateAsync(userEntry.AliasId, new ShortcutUpsertRequest("mytool", ShortcutTargetKind.Executable, dummyExe), ct)).IsSuccess);

            // Exclusive lock on shortcuts.json surfaces GeneralError across Load, Inspect, Reset, and mutators.
            using (new FileStream(paths.ShortcutsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True((await catalog.LoadAsync(ct)).IsFailure);
                Assert.True((await catalog.InspectHealthAsync(ct)).IsFailure);
                Assert.True((await catalog.ResetCorruptCatalogAsync(ct)).IsFailure);
                Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("locked1", ShortcutTargetKind.Executable, dummyExe), ct)).IsFailure);
                Assert.True((await catalog.UpdateAsync(userEntry.AliasId, new ShortcutUpsertRequest("mytool", ShortcutTargetKind.Executable, otherExe), ct)).IsFailure);
                Assert.True((await catalog.RemoveAsync(userEntry.AliasId, false, ct)).IsFailure);
                Assert.True((await catalog.RemoveByScoopAppAsync("scoopapp", null, ct)).IsFailure);
            }

            // Locked .lnk blocks staging during rename UpdateAsync and RemoveByScoopAppAsync.
            using (new FileStream(userLnkPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True((await catalog.UpdateAsync(userEntry.AliasId, new ShortcutUpsertRequest("mytool2", ShortcutTargetKind.Executable, otherExe), ct)).IsFailure);
            }

            var scoopLnkPath = Path.Combine(paths.RunDirectory, "scooptool.lnk");
            Assert.Equal("scoopapp", scoopEntry.ScoopAppName);
            using (new FileStream(scoopLnkPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True((await catalog.RemoveByScoopAppAsync("scoopapp", null, ct)).IsFailure);
            }

            // ReadOnly shortcuts.json triggers save failure + complete shortcut file rollback across Add, Update (same & rename), Remove, and RemoveByScoopApp.
            File.SetAttributes(paths.ShortcutsFilePath, FileAttributes.ReadOnly);
            try
            {
                Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("uncommitted", ShortcutTargetKind.Executable, dummyExe), ct)).IsFailure);
                Assert.False(File.Exists(Path.Combine(paths.RunDirectory, "uncommitted.lnk")));

                Assert.True((await catalog.UpdateAsync(userEntry.AliasId, new ShortcutUpsertRequest("mytool", ShortcutTargetKind.Executable, otherExe), ct)).IsFailure);
                Assert.True(NativeShortcutFileService.ReadShortcut(userLnkPath).TryGetSuccess(out var restoredSameMeta));
                Assert.Equal(dummyExe, restoredSameMeta.TargetPath, ignoreCase: true);

                Assert.True((await catalog.UpdateAsync(userEntry.AliasId, new ShortcutUpsertRequest("mytoolrenamed", ShortcutTargetKind.Executable, otherExe), ct)).IsFailure);
                Assert.True(File.Exists(userLnkPath));
                Assert.False(File.Exists(Path.Combine(paths.RunDirectory, "mytoolrenamed.lnk")));

                Assert.True((await catalog.RemoveAsync(userEntry.AliasId, false, ct)).IsFailure);
                Assert.True(File.Exists(userLnkPath));

                Assert.True((await catalog.RemoveByScoopAppAsync("scoopapp", null, ct)).IsFailure);
                Assert.True(File.Exists(scoopLnkPath));
            }
            finally
            {
                if (File.Exists(paths.ShortcutsFilePath))
                {
                    File.SetAttributes(paths.ShortcutsFilePath, FileAttributes.Normal);
                }
            }

            // Oversized (> 4 MiB) shortcuts.json is quarantined gracefully via ConfigCorrupted recovery.
            var oversizedPayload = new byte[(4 * 1024 * 1024) + 128];
            Array.Fill(oversizedPayload, (byte)' ');
            await File.WriteAllBytesAsync(paths.ShortcutsFilePath, oversizedPayload, ct);
            var oversizedLoad = await catalog.LoadAsync(ct);
            Assert.True(oversizedLoad.TryGetSuccess(out var oversizedDegraded));
            Assert.True(oversizedDegraded.IsReadOnlyDegraded);
            Assert.NotNull(oversizedDegraded.CorruptBackupPath);
        }
        finally
        {
            if (File.Exists(paths.ShortcutsFilePath))
            {
                File.SetAttributes(paths.ShortcutsFilePath, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public async Task HardenFixesCoverHkcuLockStoreErrorsNoJunctionManifestVersionsVerbCompensationAndOrphanedDelsafe()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var fileService = new NativeShortcutFileService();
        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var detector = new AliasCollisionDetector(paths, environmentOverride: static () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var catalog = new ShortcutCatalogService(paths, lockManager, fileService, detector, AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);
        var reconciler = new ShortcutReconciler(lockManager, catalog, timeProvider: sandbox.TimeProvider);

        // 1. HkcuRegistryLock returns structured GeneralError (not unhandled exception) when lock root path is inaccessible.
        var blockedLockRoot = Path.Combine(sandbox.RootDirectory, "blocked-lock-root");
        await File.WriteAllTextAsync(blockedLockRoot, "not-a-directory", ct);
        var blockedSingle = await HkcuRegistryLock.TryAcquireAsync("scope-a", TimeSpan.FromMilliseconds(50), ct, blockedLockRoot);
        Assert.True(blockedSingle.TryGetFailure(out var blockedSingleFail));
        Assert.Equal(WinRackErrorCode.GeneralError, blockedSingleFail.Code);

        var blockedMany = await HkcuRegistryLock.TryAcquireManyAsync(["scope-a", "scope-b"], TimeSpan.FromMilliseconds(50), ct, blockedLockRoot);
        Assert.True(blockedMany.TryGetFailure(out var blockedManyFail));
        Assert.Equal(WinRackErrorCode.GeneralError, blockedManyFail.Code);

        // Non-production test scopes clean up their lock file on dispose instead of leaking files.
        var tempLockRoot = Path.Combine(sandbox.RootDirectory, "hkcu-lock-cleanup");
        var tempLockRes = await HkcuRegistryLock.TryAcquireAsync("software\\winracktest\\temp-scope", TimeSpan.FromSeconds(1), ct, tempLockRoot);
        Assert.True(tempLockRes.TryGetSuccess(out var tempLease));
        var tempLockFile = Assert.Single(Directory.EnumerateFiles(tempLockRoot, "hkcu-*.lock"));
        Assert.True(File.Exists(tempLockFile));
        await tempLease.DisposeAsync();
        Assert.Empty(Directory.EnumerateFiles(tempLockRoot, "hkcu-*.lock"));

        // Standard production HKCU scope retains its reusable lock file after release.
        var prodLockRes = await HkcuRegistryLock.TryAcquireAsync("environment", TimeSpan.FromSeconds(1), ct, tempLockRoot);
        Assert.True(prodLockRes.TryGetSuccess(out var prodLease));
        await prodLease.DisposeAsync();
        var retainedProdLock = Assert.Single(Directory.EnumerateFiles(tempLockRoot, "hkcu-*.lock"));
        Assert.True(File.Exists(retainedProdLock));

        // 2. no_junction Scoop install verifies matching manifest.json versions, existing target under current/, and malformed surrogate safety.
        var noJuncAppDir = Path.Combine(sandbox.RootDirectory, "scoop", "apps", "njtool");
        var njV1Dir = Path.Combine(noJuncAppDir, "1.0.0");
        var njV2Dir = Path.Combine(noJuncAppDir, "2.0.0");
        var njCurrentDir = Path.Combine(noJuncAppDir, "current");
        Directory.CreateDirectory(njV1Dir);
        Directory.CreateDirectory(njV2Dir);
        Directory.CreateDirectory(njCurrentDir);
        var njV1Exe = Path.Combine(njV1Dir, "nj.exe");
        var njV2Exe = Path.Combine(njV2Dir, "nj.exe");
        var njCurrentExe = Path.Combine(njCurrentDir, "nj.exe");
        await File.WriteAllTextAsync(njV1Exe, "1", ct);
        await File.WriteAllTextAsync(njV2Exe, "2", ct);
        await File.WriteAllTextAsync(njV1Exe + ".txt", "pad", ct);
        await File.WriteAllTextAsync(Path.Combine(njV1Dir, "manifest.json"), "{\"version\":\"\\uD800\"}", ct);
        await File.WriteAllTextAsync(Path.Combine(njV2Dir, "manifest.json"), "{\"version\":\"2.0.0\"}", ct);
        await File.WriteAllTextAsync(Path.Combine(njCurrentDir, "manifest.json"), "{\"version\":\"2.0.0\"}", ct);

        Assert.Equal(njV1Exe, NativeShortcutFileService.NormalizeScoopVersionedPath(njV1Exe, out var malformedNorm), ignoreCase: true);
        Assert.False(malformedNorm);

        await File.WriteAllTextAsync(Path.Combine(njV1Dir, "manifest.json"), "{\"version\":\"1.0.0\"}", ct);
        Assert.Equal(njV1Exe, NativeShortcutFileService.NormalizeScoopVersionedPath(njV1Exe, out var mismatchNorm), ignoreCase: true);
        Assert.False(mismatchNorm);

        // Matching versions WITHOUT current\nj.exe on disk must keep original target unchanged.
        Assert.Equal(njV2Exe, NativeShortcutFileService.NormalizeScoopVersionedPath(njV2Exe, out var missingInCurrentNorm), ignoreCase: true);
        Assert.False(missingInCurrentNorm);

        // Matching versions WITH current\nj.exe on disk normalize to 'current'.
        await File.WriteAllTextAsync(njCurrentExe, "2", ct);
        Assert.Equal(njCurrentExe, NativeShortcutFileService.NormalizeScoopVersionedPath(njV2Exe, out var matchNorm), ignoreCase: true);
        Assert.True(matchNorm);

        // 3. ContextMenuRegistrar rejects embedded '%1', compensates only changed values (preserving ExtraValue),
        //    and UserPathRegistrar enforces string kinds + persisted HKCU env expansion.
        var testRootSubKey = $@"Software\WinRackTests\{Guid.NewGuid():N}";
        var classesSubKey = $@"{testRootSubKey}\Classes";
        var envSubKey = $@"{testRootSubKey}\Environment";
        var testVarName = $"WINRACK_PERSISTED_{Guid.NewGuid():N}";
        try
        {
            var appExe = Path.Combine(sandbox.AppDirectory, "WinRack.App.exe");
            await File.WriteAllTextAsync(appExe, "exe", ct);
            var menu = new ClassicContextMenuRegistrar(lockManager, classesSubKey: classesSubKey);
            Assert.True((await menu.RegisterAsync(appExe, "Add", ct)).IsSuccess);

            using (var cmdKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{classesSubKey}\*\shell\AddToWinRack\command", writable: true))
            {
                cmdKey!.SetValue(string.Empty, $"\"{appExe}\" --add-launch \"C:\\labels%1.txt\"");
            }

            Assert.True((await menu.IsRegisteredAsync(ct)).TryGetSuccess(out var embeddedPlaceholder) && !embeddedPlaceholder);

            var fileVerbKey = $@"{classesSubKey}\*\shell\AddToWinRack";
            using (var seedExtra = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(fileVerbKey, writable: true))
            {
                seedExtra!.SetValue("ExtraValue", "Extra");
            }

            var undoLog = new List<ClassicContextMenuRegistrar.RegistryUndoRecord>();
            using (var mutateKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(fileVerbKey, writable: true))
            {
                ClassicContextMenuRegistrar.SetValueWithUndo(mutateKey!, fileVerbKey, true, string.Empty, "TamperedLabel", RegistryValueKind.String, undoLog);
            }

            ClassicContextMenuRegistrar.ReplayUndoLogBestEffort(undoLog);
            using (var restoredKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(fileVerbKey, writable: false))
            {
                Assert.Equal("Add", restoredKey!.GetValue(string.Empty) as string);
                Assert.Equal("Extra", restoredKey.GetValue("ExtraValue") as string);
            }

            // Non-string HKCU Path kind rejected with ValidationFailed.
            var userPathRegistrar = new UserPathRegistrar(paths, lockManager, environmentSubKey: envSubKey, broadcastEnvironmentChange: false);
            using (var dwordKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(envSubKey, writable: true))
            {
                dwordKey.SetValue("Path", 7, RegistryValueKind.DWord);
            }

            Assert.True((await userPathRegistrar.IsRunDirectoryRegisteredAsync(ct)).TryGetFailure(out var dwordCheckFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, dwordCheckFail.Code);
            Assert.True((await userPathRegistrar.EnsureRunDirectoryRegisteredAsync(ct)).TryGetFailure(out var dwordWriteFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, dwordWriteFail.Code);

            // REG_EXPAND_SZ matching uses HKCU persisted env value rather than stale process env overrides.
            try
            {
                using (var persistedEnvKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(envSubKey, writable: true))
                {
                    persistedEnvKey.SetValue(testVarName, paths.DataRoot, RegistryValueKind.String);
                    persistedEnvKey.SetValue("Path", $"%{testVarName}%\\run", RegistryValueKind.ExpandString);
                }

                Environment.SetEnvironmentVariable(testVarName, @"C:\StaleProcessOverride");
                Assert.True((await userPathRegistrar.IsRunDirectoryRegisteredAsync(ct)).TryGetSuccess(out var matchPersisted) && matchPersisted);

                using (var persistedEnvKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(envSubKey, writable: true))
                {
                    persistedEnvKey!.SetValue(testVarName, @"C:\MovedUserEnvDir", RegistryValueKind.String);
                }

                Environment.SetEnvironmentVariable(testVarName, paths.DataRoot);
                Assert.True((await userPathRegistrar.IsRunDirectoryRegisteredAsync(ct)).TryGetSuccess(out var staleProcessIgnored) && !staleProcessIgnored);
            }
            finally
            {
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRootSubKey, throwOnMissingSubKey: false);
        }

        // 4. Persisted ScoopManaged entry without ScoopAppName/ScoopScope is rejected as ConfigCorrupted on Load/Inspect.
        await File.WriteAllTextAsync(
            paths.ShortcutsFilePath,
            "{\"schemaVersion\":1,\"items\":[{\"aliasId\":\"abc1\",\"alias\":\"badscoop\",\"owner\":\"ScoopManaged\",\"kind\":\"Executable\",\"targetPath\":\"C:\\\\a.exe\",\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}]}",
            ct);
        var badScoopInspect = await catalog.InspectHealthAsync(ct);
        Assert.True(badScoopInspect.TryGetFailure(out var badScoopFail));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, badScoopFail.Code);
        Assert.True((await catalog.ResetCorruptCatalogAsync(ct)).IsSuccess);

        // 5. Explicit shortcuts.staged crash recovery preserves unmanaged run/notes.deltmp,
        //    and Reconciler distinguishes dead Scoop directories, absent files, corrupt files, and arg-modified manual replacements.
        var liveTarget = Path.Combine(sandbox.RootDirectory, "live.exe");
        var deadTarget = Path.Combine(sandbox.RootDirectory, "dead.exe");
        var deadArgTarget = Path.Combine(sandbox.RootDirectory, "deadarg.exe");
        var deadAbsentTarget = Path.Combine(sandbox.RootDirectory, "deadabsent.exe");
        var deadDirTarget = Path.Combine(sandbox.RootDirectory, "dead-scoop-dir");
        var manualReplacementTarget = Path.Combine(sandbox.RootDirectory, "manual-other.exe");
        await File.WriteAllTextAsync(liveTarget, "l", ct);
        await File.WriteAllTextAsync(deadTarget, "d", ct);
        await File.WriteAllTextAsync(deadArgTarget, "da", ct);
        await File.WriteAllTextAsync(deadAbsentTarget, "dx", ct);
        Directory.CreateDirectory(deadDirTarget);
        await File.WriteAllTextAsync(manualReplacementTarget, "m", ct);

        Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("livetool", ShortcutTargetKind.Executable, liveTarget), ct)).IsSuccess);
        Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("replacedscoop", ShortcutTargetKind.Executable, deadTarget, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "deadpkg"), ct)).IsSuccess);
        Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("corruptscoop", ShortcutTargetKind.Executable, deadTarget, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "deadpkg"), ct)).IsSuccess);
        Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("argscoop", ShortcutTargetKind.Executable, deadArgTarget, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "deadpkg", Arguments: "--orig"), ct)).IsSuccess);
        Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("absentscoop", ShortcutTargetKind.Executable, deadAbsentTarget, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "deadpkg"), ct)).IsSuccess);
        Assert.True((await catalog.AddAsync(new ShortcutUpsertRequest("scoopdir", ShortcutTargetKind.Directory, deadDirTarget, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "deadpkg"), ct)).IsSuccess);

        var liveLnk = Path.Combine(paths.RunDirectory, "livetool.lnk");
        var stagedDir = Path.Combine(paths.DataRoot, "staged");
        Directory.CreateDirectory(stagedDir);
        var recoveredStaged = Path.Combine(stagedDir, $"{Guid.NewGuid():N}.lnk");
        File.Move(liveLnk, recoveredStaged);
        var unreferencedStaged = Path.Combine(stagedDir, $"{Guid.NewGuid():N}.lnk");
        await File.WriteAllTextAsync(unreferencedStaged, "stale", ct);
        var unmanagedUserDeltmp = Path.Combine(paths.RunDirectory, "notes.deltmp");
        await File.WriteAllTextAsync(unmanagedUserDeltmp, "keep-me", ct);
        var trackerPath = Path.Combine(paths.DataRoot, "shortcuts.staged");
        await File.WriteAllTextAsync(
            trackerPath,
            $"{liveLnk}|{recoveredStaged}\n{Path.Combine(paths.RunDirectory, "stale.lnk")}|{unreferencedStaged}",
            ct);

        var recoveredLoad = await catalog.LoadAsync(ct);
        Assert.True(recoveredLoad.TryGetSuccess(out var recDoc) && recDoc.Document.Items.Count == 6);
        Assert.True(File.Exists(liveLnk));
        Assert.False(File.Exists(recoveredStaged));
        Assert.False(File.Exists(unreferencedStaged));
        Assert.False(File.Exists(trackerPath));
        Assert.True(File.Exists(unmanagedUserDeltmp));

        var scoopLnk = Path.Combine(paths.RunDirectory, "replacedscoop.lnk");
        var corruptScoopLnk = Path.Combine(paths.RunDirectory, "corruptscoop.lnk");
        var argScoopLnk = Path.Combine(paths.RunDirectory, "argscoop.lnk");
        var absentScoopLnk = Path.Combine(paths.RunDirectory, "absentscoop.lnk");
        var dirScoopLnk = Path.Combine(paths.RunDirectory, "scoopdir.lnk");

        Assert.True(fileService.CreateOrUpdateShortcut(scoopLnk, ShortcutTargetKind.Executable, manualReplacementTarget).IsSuccess);
        await File.WriteAllBytesAsync(corruptScoopLnk, LegacyBinaryValues, ct);
        Assert.True(fileService.CreateOrUpdateShortcut(argScoopLnk, ShortcutTargetKind.Executable, deadArgTarget, arguments: "--manual").IsSuccess);
        File.Delete(absentScoopLnk);
        File.Delete(deadTarget);
        File.Delete(deadArgTarget);
        File.Delete(deadAbsentTarget);
        Directory.Delete(deadDirTarget);

        var reconcileResult = await reconciler.ReconcileAsync(ct);
        Assert.True(reconcileResult.TryGetSuccess(out var recSummary));
        var removedAliases = recSummary.RemovedScoopManagedEntries.Select(static e => e.Alias).OrderBy(static a => a, StringComparer.Ordinal).ToArray();
        Assert.Equal(["absentscoop", "scoopdir"], removedAliases);
        Assert.False(File.Exists(dirScoopLnk));

        Assert.NotNull(recSummary.PreservedManagedDiscrepancies);
        Assert.Equal(3, recSummary.PreservedManagedDiscrepancies.Count);
        Assert.Contains(recSummary.PreservedManagedDiscrepancies, d => d.Entry.Alias == "replacedscoop" && d.Status == ShortcutHealthStatus.TargetMismatch);
        Assert.Contains(recSummary.PreservedManagedDiscrepancies, d => d.Entry.Alias == "argscoop" && d.Status == ShortcutHealthStatus.TargetMismatch);
        Assert.Contains(recSummary.PreservedManagedDiscrepancies, d => d.Entry.Alias == "corruptscoop" && d.Status == ShortcutHealthStatus.ShortcutFileMissing);
        Assert.True(File.Exists(scoopLnk));
        Assert.True(File.Exists(argScoopLnk));
        Assert.True(File.Exists(corruptScoopLnk));
    }

    private static async Task SpliceExtraDataBlockAsync(
        string lnkPath,
        uint flagBit,
        uint signature,
        string payloadText,
        CancellationToken cancellationToken,
        bool clearDisableLinkPathTracking = false)
    {
        var origBytes = await File.ReadAllBytesAsync(lnkPath, cancellationToken);
        var origFlags = BinaryPrimitives.ReadUInt32LittleEndian(origBytes.AsSpan(0x14, 4));
        var updatedFlags = origFlags | flagBit;
        if (clearDisableLinkPathTracking)
        {
            updatedFlags &= ~0x00100000u;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(origBytes.AsSpan(0x14, 4), updatedFlags);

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
