using System.Diagnostics;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Scoop;

public sealed class ScoopScannerAndIndexTests
{
    [Fact]
    public void LocalPathGuardAndBoundedReadRejectUnsafeInputsAndOversizedFiles()
    {
        using var sandbox = new IsolatedWinRackSandbox();

        Assert.False(LocalPathGuard.IsSafeLocalPath(null));
        Assert.False(LocalPathGuard.IsSafeLocalPath("   "));
        Assert.False(LocalPathGuard.IsSafeLocalPath(@"\\server\share\scoop"));
        Assert.False(LocalPathGuard.IsSafeLocalPath("//server/share/scoop"));
        Assert.False(LocalPathGuard.IsSafeLocalPath(@"\\?\C:\scoop"));
        Assert.False(LocalPathGuard.IsSafeLocalPath(@"\\.\pipe\test"));
        Assert.False(LocalPathGuard.IsSafeLocalPath("relative\\scoop"));
        Assert.False(LocalPathGuard.IsSafeLocalPath("C:relative"));
        Assert.False(LocalPathGuard.IsSafeLocalPath("C:\\invalid\0path"));
        Assert.False(LocalPathGuard.IsSafeLocalPath("C:\\" + new string('a', 32800)));

        Assert.True(LocalPathGuard.TryNormalizeLocalPath($"  \"{sandbox.CustomHomeDirectory}\"  ", out var normalized));
        Assert.Equal(Path.GetFullPath(sandbox.CustomHomeDirectory), normalized);

        var testFile = Path.Combine(sandbox.RootDirectory, "bounded-sync.json");
        File.WriteAllBytes(testFile, new byte[256]);

        Assert.True(AtomicFileWriter.TryReadBoundedBytesShared(testFile, 256, out var okBytes));
        Assert.Equal(256, okBytes.Length);

        Assert.False(AtomicFileWriter.TryReadBoundedBytesShared(testFile, 128, out var oversizedBytes));
        Assert.Empty(oversizedBytes);
    }

    [Fact]
    public async Task AtomicFileWriterTryReadBoundedBytesSharedAsyncEnforcesCapAndReadsExactBytes()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var filePath = Path.Combine(sandbox.RootDirectory, "bounded-async.dat");
        var payload = Encoding.UTF8.GetBytes("hello-scoop-catalog");
        await File.WriteAllBytesAsync(filePath, payload, TestContext.Current.CancellationToken);

        var (ok, readBytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
            filePath,
            payload.Length,
            TestContext.Current.CancellationToken);
        Assert.True(ok);
        Assert.Equal(payload, readBytes);

        var (tooLarge, rejectedBytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
            filePath,
            payload.Length - 1,
            TestContext.Current.CancellationToken);
        Assert.False(tooLarge);
        Assert.Empty(rejectedBytes);
    }

    [Fact]
    public void ScoopPathResolverFollowsFiveTiersAndBlocksInvalidCustomRoot()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var profileDir = sandbox.UserProfileDirectory;
        var programDataDir = Path.Combine(sandbox.RootDirectory, "program-data");
        var xdgConfigDir = Path.Combine(sandbox.RootDirectory, "xdg-config");

        var tier1Root = Path.Combine(sandbox.RootDirectory, "tier1-custom");
        var tier2Root = Path.Combine(sandbox.RootDirectory, "tier2-env");
        var tier3Root = Path.Combine(sandbox.RootDirectory, "tier3-config");
        var tier4Root = Path.Combine(sandbox.RootDirectory, "tier4-path");
        var tier4Shims = Path.Combine(tier4Root, "shims");
        var globalRoot = Path.Combine(sandbox.RootDirectory, "global-scoop");

        Directory.CreateDirectory(Path.Combine(tier1Root, "apps", "scoop", "current"));
        Directory.CreateDirectory(Path.Combine(tier2Root, "apps", "scoop", "current"));
        Directory.CreateDirectory(tier4Shims);
        File.WriteAllText(Path.Combine(tier4Shims, "scoop.cmd"), "@echo off");
        Directory.CreateDirectory(Path.Combine(globalRoot, "apps"));

        var scoopConfigFile = Path.Combine(xdgConfigDir, "scoop", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(scoopConfigFile)!);
        File.WriteAllText(scoopConfigFile, $$"""{"root_path":"{{tier3Root.Replace(@"\", @"\\")}}"}""");

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["XDG_CONFIG_HOME"] = xdgConfigDir,
            ["SCOOP"] = tier2Root,
            ["SCOOP_GLOBAL"] = globalRoot,
            ["PATH"] = tier4Shims,
        };

        var resolver = new ScoopPathResolver(
            key => env.TryGetValue(key, out var val) ? val : null,
            profileDir,
            programDataDir);

        Assert.Equal(scoopConfigFile, resolver.GetScoopConfigFilePath());

        // Tier 1 valid custom root wins.
        var customSettings = new WinRackSettings { CustomScoopRoot = tier1Root };
        var r1 = resolver.Resolve(customSettings);
        Assert.True(r1.TryGetSuccess(out var res1));
        Assert.Equal(tier1Root, res1.UserRoot);
        Assert.Equal(ScoopRootSource.CustomSetting, res1.UserRootSource);
        Assert.True(res1.UserRootExists);
        Assert.Equal(globalRoot, res1.GlobalRoot);
        Assert.True(res1.GlobalRootExists);

        // Tier 1 invalid custom root must block with ValidationFailed rather than falling back to SCOOP.
        var brokenCustom = Path.Combine(sandbox.RootDirectory, "empty-custom");
        Directory.CreateDirectory(brokenCustom);
        var blocked = resolver.Resolve(new WinRackSettings { CustomScoopRoot = brokenCustom });
        Assert.True(blocked.TryGetFailure(out var blockedFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, blockedFail.Code);

        var uncBlocked = resolver.Resolve(new WinRackSettings { CustomScoopRoot = @"\\server\share\scoop" });
        Assert.True(uncBlocked.IsFailure);

        // Tier 2 SCOOP env.
        var r2 = resolver.Resolve();
        Assert.True(r2.TryGetSuccess(out var res2));
        Assert.Equal(tier2Root, res2.UserRoot);
        Assert.Equal(ScoopRootSource.EnvironmentVariable, res2.UserRootSource);

        // Tier 3 config.json when SCOOP is UNC / invalid.
        env["SCOOP"] = @"\\server\share\scoop";
        var r3 = resolver.Resolve();
        Assert.True(r3.TryGetSuccess(out var res3));
        Assert.Equal(tier3Root, res3.UserRoot);
        Assert.Equal(ScoopRootSource.ScoopConfigFile, res3.UserRootSource);
        Assert.False(res3.UserRootExists);

        // Tier 4 PATH shims inference when config.json points to relative path or is deleted.
        File.WriteAllText(scoopConfigFile, """{"root_path":"relative-path"}""");
        var r4 = resolver.Resolve();
        Assert.True(r4.TryGetSuccess(out var res4));
        Assert.Equal(tier4Root, res4.UserRoot);
        Assert.Equal(ScoopRootSource.PathInference, res4.UserRootSource);

        // Tier 5 default %USERPROFILE%\scoop.
        env["PATH"] = @"\\server\share\shims";
        env.Remove("SCOOP_GLOBAL");
        var r5 = resolver.Resolve();
        Assert.True(r5.TryGetSuccess(out var res5));
        Assert.Equal(Path.Combine(profileDir, "scoop"), res5.UserRoot);
        Assert.Equal(ScoopRootSource.DefaultUserProfile, res5.UserRootSource);
        Assert.Equal(Path.Combine(programDataDir, "scoop"), res5.GlobalRoot);
    }

    [Fact]
    public void ManifestReaderJunctionResolverAndVersionComparerCoverFormatsAndExecutables()
    {
        using var sandbox = new IsolatedWinRackSandbox();

        Assert.True(ScoopVersionComparer.Instance.Compare("1.0.10", "1.0.2") > 0);
        Assert.True(ScoopVersionComparer.Instance.Compare("2.0.0", "2.0.0-rc.1") > 0);
        Assert.True(ScoopVersionComparer.Instance.Compare("2026.01.02", "2026.01.01") > 0);
        Assert.Equal(0, ScoopVersionComparer.Instance.Compare("01.2.3+build9", "1.2.3+build1"));
        Assert.True(ScoopVersionComparer.Instance.Compare(null, "1.0.0") < 0);

        // Real NTFS junction for current -> 2.4.1.
        var appDir = Path.Combine(sandbox.RootDirectory, "apps", "demo");
        var versionDir = Path.Combine(appDir, "2.4.1");
        var currentDir = Path.Combine(appDir, "current");
        Directory.CreateDirectory(Path.Combine(versionDir, "bin"));
        CreateDirectoryJunction(currentDir, versionDir);

        Assert.Equal("2.4.1", JunctionVersionResolver.ResolveCurrentVersion(appDir));

        // Legacy + architecture shortcuts + traversal rejection.
        var manifestPath = Path.Combine(currentDir, "manifest.json");
        var appExe = Path.Combine(versionDir, "bin", "demo.exe");
        var setupExe = Path.Combine(versionDir, "bin", "setup.exe");
        var uninstallExe = Path.Combine(versionDir, "unins000.exe");
        var fallbackExe = Path.Combine(versionDir, "extra.exe");
        File.WriteAllText(appExe, string.Empty);
        File.WriteAllText(setupExe, string.Empty);
        File.WriteAllText(uninstallExe, string.Empty);
        File.WriteAllText(fallbackExe, string.Empty);

        File.WriteAllText(
            manifestPath,
            """
            {
              "version": "2.4.1",
              "description": "Demo Scoop app",
              "homepage": "https://example.org",
              "license": { "identifier": "Apache-2.0" },
              "architecture": {
                "64bit": {
                  "shortcuts": [
                    ["..\\escaped.exe", "BadTraversal"],
                    ["bin\\demo.exe", "Demo App", "--flag", "icon.ico"]
                  ]
                }
              },
              "bin": ["shim-only", ["bin\\setup.exe", "setup"], ["bin\\demo.exe", "demo"]],
              "notes": ["Install note 1 for $app at $dir", "Version $version ($architecture)"]
            }
            """);

        var parsed = ManifestReader.TryReadManifest(manifestPath, "64bit");
        Assert.NotNull(parsed);
        Assert.Equal("Apache-2.0", parsed.License);
        Assert.Equal(2, parsed.Notes.Count);

        var tier1Exe = ManifestReader.ResolvePrimaryExecutable(currentDir, parsed);
        Assert.False(tier1Exe.IsAmbiguous);
        Assert.Equal(Path.Combine(currentDir, "bin", "demo.exe"), tier1Exe.PrimaryExecutablePath);

        // Tier 2 bin fallback skipping shims and setup/uninstall stubs when shortcuts removed.
        var binOnlyManifest = parsed with { Shortcuts = [] };
        var tier2Exe = ManifestReader.ResolvePrimaryExecutable(currentDir, binOnlyManifest);
        Assert.False(tier2Exe.IsAmbiguous);
        Assert.Equal(Path.Combine(currentDir, "bin", "demo.exe"), tier2Exe.PrimaryExecutablePath);

        // Tier 3 multiple non-uninstall executables -> IsAmbiguous = true with sorted candidates (excluding unins/setup).
        var scanOnlyManifest = parsed with { Shortcuts = [], BinEntries = [] };
        var tier3Ambiguous = ManifestReader.ResolvePrimaryExecutable(currentDir, scanOnlyManifest);
        Assert.True(tier3Ambiguous.IsAmbiguous);
        Assert.Null(tier3Ambiguous.PrimaryExecutablePath);
        Assert.Equal(2, tier3Ambiguous.CandidateRelativePaths.Count);
        Assert.DoesNotContain(tier3Ambiguous.CandidateRelativePaths, p => p.Contains("unins", StringComparison.OrdinalIgnoreCase));

        // Removing extra.exe collapses Tier 3 to single unambiguous match.
        File.Delete(fallbackExe);
        var tier3Unique = ManifestReader.ResolvePrimaryExecutable(currentDir, scanOnlyManifest);
        Assert.False(tier3Unique.IsAmbiguous);
        Assert.Equal(Path.Combine(currentDir, "bin", "demo.exe"), tier3Unique.PrimaryExecutablePath);

        // Plain directory fallback + highest sibling fallback.
        var plainAppDir = Path.Combine(sandbox.RootDirectory, "apps", "plain");
        Directory.CreateDirectory(Path.Combine(plainAppDir, "current"));
        File.WriteAllText(Path.Combine(plainAppDir, "current", "manifest.json"), """{"version":"3.1.0"}""");
        Assert.Equal("3.1.0", JunctionVersionResolver.ResolveCurrentVersion(plainAppDir));

        var unlinkedAppDir = Path.Combine(sandbox.RootDirectory, "apps", "unlinked");
        Directory.CreateDirectory(Path.Combine(unlinkedAppDir, "1.2.0"));
        Directory.CreateDirectory(Path.Combine(unlinkedAppDir, "1.10.0"));
        Assert.Equal("1.10.0", JunctionVersionResolver.ResolveCurrentVersion(unlinkedAppDir));
    }

    [Fact]
    public void BucketFingerprintResolverHandlesBranchesPackedRefsWorktreeDirtyAndLocalBuckets()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var sha1 = "0123456789abcdef0123456789abcdef01234567";
        var sha2 = "fedcba9876543210fedcba9876543210fedcba98";

        // 1. Standard .git dir with HEAD -> refs/heads/master + origin URL.
        var mainBucket = Path.Combine(sandbox.RootDirectory, "buckets", "main");
        Directory.CreateDirectory(Path.Combine(mainBucket, "bucket"));
        var mainManifest = Path.Combine(mainBucket, "bucket", "git.json");
        File.WriteAllText(mainManifest, """{"version":"2.47.1"}""");
        File.SetLastWriteTimeUtc(mainManifest, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));

        var mainGit = Path.Combine(mainBucket, ".git");
        Directory.CreateDirectory(Path.Combine(mainGit, "refs", "heads"));
        File.WriteAllText(Path.Combine(mainGit, "HEAD"), "ref: refs/heads/master\n");
        File.WriteAllText(Path.Combine(mainGit, "refs", "heads", "master"), sha1 + "\n");
        File.WriteAllText(Path.Combine(mainGit, "config"), "[remote \"origin\"]\n\turl = https://github.com/ScoopInstaller/Main\n");
        var mainIndex = Path.Combine(mainGit, "index");
        File.WriteAllBytes(mainIndex, [1, 2, 3]);
        File.SetLastWriteTimeUtc(mainIndex, new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));

        var mainInfo = BucketFingerprintResolver.Resolve(mainBucket);
        Assert.NotNull(mainInfo);
        Assert.True(mainInfo.IsGitRepository);
        Assert.Equal("https://github.com/ScoopInstaller/Main", mainInfo.OriginUrl);
        Assert.StartsWith($"git:{sha1}:", mainInfo.Fingerprint, StringComparison.Ordinal);
        Assert.Equal(1, mainInfo.ManifestCount);

        // Staged uncommitted manifest edit where .git/index is newer than manifest must still change fingerprint.
        File.WriteAllText(mainManifest, """{"version":"2.48.0","description":"Updated"}""");
        File.SetLastWriteTimeUtc(mainManifest, new DateTime(2026, 12, 1, 10, 5, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(mainIndex, new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc));
        var stagedEditInfo = BucketFingerprintResolver.Resolve(mainBucket);
        Assert.NotNull(stagedEditInfo);
        Assert.StartsWith($"git:{sha1}:", stagedEditInfo.Fingerprint, StringComparison.Ordinal);
        Assert.NotEqual(mainInfo.Fingerprint, stagedEditInfo.Fingerprint);

        // Dirty manifest newer than .git/index -> dir:<count>:<ticks>:<hash>.
        File.SetLastWriteTimeUtc(mainManifest, new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc));
        var dirtyInfo = BucketFingerprintResolver.Resolve(mainBucket);
        Assert.NotNull(dirtyInfo);
        Assert.StartsWith("dir:1:", dirtyInfo.Fingerprint, StringComparison.Ordinal);

        // 2. Worktree .git file + commondir + packed-refs fallback.
        var worktreeBucket = Path.Combine(sandbox.RootDirectory, "buckets", "extras");
        var wtGitDir = Path.Combine(sandbox.RootDirectory, "git-wt", "extras-wt");
        var commonGitDir = Path.Combine(sandbox.RootDirectory, "git-wt", "common");
        Directory.CreateDirectory(Path.Combine(worktreeBucket, "bucket"));
        Directory.CreateDirectory(wtGitDir);
        Directory.CreateDirectory(commonGitDir);

        var wtManifest = Path.Combine(worktreeBucket, "bucket", "pwsh.json");
        File.WriteAllText(wtManifest, """{"version":"7.5.0"}""");
        File.SetLastWriteTimeUtc(wtManifest, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));

        File.WriteAllText(Path.Combine(worktreeBucket, ".git"), $"gitdir: {wtGitDir}\n");
        File.WriteAllText(Path.Combine(wtGitDir, "commondir"), "../common\n");
        File.WriteAllText(Path.Combine(wtGitDir, "HEAD"), "ref: refs/heads/main\n");
        var wtIndex = Path.Combine(wtGitDir, "index");
        File.WriteAllBytes(wtIndex, [1]);
        File.SetLastWriteTimeUtc(wtIndex, new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));

        File.WriteAllText(Path.Combine(commonGitDir, "config"), "[remote \"origin\"]\n\turl = https://github.com/ScoopInstaller/Extras\n");
        File.WriteAllText(Path.Combine(commonGitDir, "packed-refs"), $"# comment\n{sha2} refs/heads/main\n^0000000000000000000000000000000000000000\n");

        var wtInfo = BucketFingerprintResolver.Resolve(worktreeBucket);
        Assert.NotNull(wtInfo);
        Assert.StartsWith($"git:{sha2}:", wtInfo.Fingerprint, StringComparison.Ordinal);
        Assert.Equal("https://github.com/ScoopInstaller/Extras", wtInfo.OriginUrl);

        // 3. Detached HEAD & non-Git local bucket (including rename with identical timestamp).
        File.WriteAllText(Path.Combine(wtGitDir, "HEAD"), sha1);
        var detachedInfo = BucketFingerprintResolver.Resolve(worktreeBucket);
        Assert.NotNull(detachedInfo);
        Assert.StartsWith($"git:{sha1}:", detachedInfo.Fingerprint, StringComparison.Ordinal);

        var localBucket = Path.Combine(sandbox.RootDirectory, "buckets", "local");
        Directory.CreateDirectory(localBucket);
        var localManifest = Path.Combine(localBucket, "mytool.json");
        File.WriteAllText(localManifest, """{"version":"1.0"}""");
        var fixedTime = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(localManifest, fixedTime);

        var localInfo = BucketFingerprintResolver.Resolve(localBucket);
        Assert.NotNull(localInfo);
        Assert.False(localInfo.IsGitRepository);
        Assert.StartsWith("dir:1:", localInfo.Fingerprint, StringComparison.Ordinal);

        var renamedManifest = Path.Combine(localBucket, "renamed-tool.json");
        File.Move(localManifest, renamedManifest);
        File.SetLastWriteTimeUtc(renamedManifest, fixedTime);
        var renamedLocalInfo = BucketFingerprintResolver.Resolve(localBucket);
        Assert.NotNull(renamedLocalInfo);
        Assert.NotEqual(localInfo.Fingerprint, renamedLocalInfo.Fingerprint);
    }

    [Fact]
    public async Task CatalogIndexStoreSupportsIncrementalRefreshCorruptionRebuildAnd5000ManifestSearchUnder50Ms()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var store = new CatalogIndexStore(paths, timeProvider: sandbox.TimeProvider);
        var bucketA = Path.Combine(sandbox.RootDirectory, "buckets", "alpha");
        var bucketB = Path.Combine(sandbox.RootDirectory, "buckets", "beta");
        Directory.CreateDirectory(Path.Combine(bucketA, "bucket"));
        Directory.CreateDirectory(Path.Combine(bucketB, "bucket"));

        await File.WriteAllTextAsync(
            Path.Combine(bucketA, "bucket", "curl.json"),
            """{"version":"8.10.0","description":"Transfer data from servers","homepage":"https://curl.se","license":"curl"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(bucketB, "bucket", "vscode.json"),
            """{"version":"1.95.0","description":"Code editor","shortcuts":[["Code.exe","VS Code"]],"architecture":{"64bit":{}}}""",
            TestContext.Current.CancellationToken);

        var live1 = new[]
        {
            BucketFingerprintResolver.Resolve(bucketA)!,
            BucketFingerprintResolver.Resolve(bucketB)!,
        };

        var snap1 = await store.BuildOrRefreshAsync(live1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(snap1.WasRebuiltFromCorruption);
        Assert.Equal(2, snap1.Entries.Count);
        Assert.True(File.Exists(paths.CatalogIndexFilePath));

        var lookup = CatalogIndexStore.BuildLookupMap(snap1);
        Assert.True(lookup["beta/vscode"].HasShortcuts);

        // Modify index magic/CRC byte -> TryLoad reports cache miss & corruption without clobbering concurrent writers;
        // BuildOrRefreshAsync self-heals by rebuilding and replacing the file cleanly.
        var rawIndex = await File.ReadAllBytesAsync(paths.CatalogIndexFilePath, TestContext.Current.CancellationToken);
        rawIndex[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(paths.CatalogIndexFilePath, rawIndex, TestContext.Current.CancellationToken);

        Assert.False(store.TryLoad(out var corruptSnap, out var wasCorrupted));
        Assert.Null(corruptSnap);
        Assert.True(wasCorrupted);
        Assert.True(File.Exists(paths.CatalogIndexFilePath));

        var snapRebuilt = await store.BuildOrRefreshAsync(live1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(snapRebuilt.WasRebuiltFromCorruption);
        Assert.Equal(2, snapRebuilt.Entries.Count);

        // Corrupt again without prior TryLoad so BuildOrRefreshAsync performs self-healing rebuild.
        await File.WriteAllBytesAsync(paths.CatalogIndexFilePath, Encoding.UTF8.GetBytes("BAD1_DATA"), TestContext.Current.CancellationToken);
        var snapSelfHealed = await store.BuildOrRefreshAsync(live1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(snapSelfHealed.WasRebuiltFromCorruption);
        Assert.Equal(2, snapSelfHealed.Entries.Count);

        // Lone UTF-16 surrogate in one manifest is skipped rather than aborting bucket indexing.
        var badSurrogateFile = Path.Combine(bucketA, "bucket", "broken-surrogate.json");
        await File.WriteAllTextAsync(
            badSurrogateFile,
            """{"version":"1.0","description":"\uD800"}""",
            TestContext.Current.CancellationToken);
        var snapAfterBadManifest = await store.BuildOrRefreshAsync(
            [BucketFingerprintResolver.Resolve(bucketA)!, BucketFingerprintResolver.Resolve(bucketB)!],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, snapAfterBadManifest.Entries.Count);
        File.Delete(badSurrogateFile);

        // Switching Scoop roots with a single-bucket cache & identical fingerprint must check directory identity (whole-cache & per-bucket).
        var root1SingleBucket = BucketFingerprintResolver.Resolve(bucketA)!;
        var root1SingleSnap = await store.BuildOrRefreshAsync([root1SingleBucket], cancellationToken: TestContext.Current.CancellationToken);
        var root1AlphaFp = Assert.Single(root1SingleSnap.Buckets).Fingerprint;

        var root2BucketA = Path.Combine(sandbox.RootDirectory, "root2", "buckets", "alpha");
        Directory.CreateDirectory(Path.Combine(root2BucketA, "bucket"));
        await File.WriteAllTextAsync(
            Path.Combine(root2BucketA, "bucket", "root2only.json"),
            """{"version":"2.0.0","description":"Root 2 package"}""",
            TestContext.Current.CancellationToken);
        var root2BucketInfo = BucketFingerprintResolver.Resolve(root2BucketA)! with { Fingerprint = root1AlphaFp };
        var root2Snap = await store.BuildOrRefreshAsync([root2BucketInfo], cancellationToken: TestContext.Current.CancellationToken);
        var root2Entry = Assert.Single(root2Snap.Entries);
        Assert.Equal("root2only", root2Entry.PackageName);
        Assert.Equal(root2BucketA, Assert.Single(root2Snap.Buckets).RootDirectory);

        // Switching back via per-bucket reuse path (alpha + changed beta) also scopes by directory.
        var root1AgainSnap = await store.BuildOrRefreshAsync(
            [root1SingleBucket, BucketFingerprintResolver.Resolve(bucketB)!],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, root1AgainSnap.Entries.Count);
        Assert.DoesNotContain(root1AgainSnap.Entries, e => string.Equals(e.PackageName, "root2only", StringComparison.OrdinalIgnoreCase));

        // Restore live1 cache cleanly.
        await store.BuildOrRefreshAsync(live1, forceRebuild: true, cancellationToken: TestContext.Current.CancellationToken);

        // Reload clean index with unchanged fingerprints -> reuses cached snapshot without error.
        Assert.True(store.TryLoad(out var validReloaded, out var corruptedFlag));
        Assert.False(corruptedFlag);
        Assert.NotNull(validReloaded);
        var cachedReuse = await store.BuildOrRefreshAsync(live1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, cachedReuse.Entries.Count);

        // Incremental refresh removing bucketB and changing bucketA.
        await File.WriteAllTextAsync(
            Path.Combine(bucketA, "bucket", "jq.json"),
            """{"version":"1.7.1","description":"JSON processor"}""",
            TestContext.Current.CancellationToken);
        var live2 = new[] { BucketFingerprintResolver.Resolve(bucketA)! };
        var snap2 = await store.BuildOrRefreshAsync(live2, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, snap2.Entries.Count);
        Assert.DoesNotContain(snap2.Entries, e => string.Equals(e.PackageName, "vscode", StringComparison.OrdinalIgnoreCase));

        // 5,000-manifest catalog search benchmark (< 50 ms budget) + ranking / filter checks.
        var benchEntries = new List<ScoopCatalogEntry>(5000);
        for (var i = 0; i < 5000; i++)
        {
            benchEntries.Add(new ScoopCatalogEntry(
                BucketName: i % 5 == 0 ? "extras" : "main",
                PackageName: $"pkg-{i:D4}",
                Version: "1.0.0",
                Description: $"Sample catalog description number {i}",
                Homepage: "https://example.org",
                License: "MIT",
                Architecture: "64bit",
                HasShortcuts: i % 10 == 0));
        }

        var benchSnapshot = new ScoopCatalogSnapshot(sandbox.TimeProvider.GetUtcNow(), [], benchEntries, WasRebuiltFromCorruption: false);
        var startTicks = Stopwatch.GetTimestamp();
        var matches = CatalogIndexStore.Search(benchSnapshot, "pkg-424", limit: 25);
        var elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;

        Assert.NotEmpty(matches);
        Assert.Equal("pkg-4240", matches[0].PackageName);
        Assert.True(elapsedMs < 50.0, $"Expected 5,000-manifest catalog search < 50 ms, but measured {elapsedMs:F2} ms.");

        Assert.Equal(10, CatalogIndexStore.Search(benchSnapshot, null, bucketFilter: "extras", limit: 10).Count);
        Assert.Equal("pkg-0042", CatalogIndexStore.Search(benchSnapshot, "pkg-0042")[0].PackageName);
        Assert.NotEmpty(CatalogIndexStore.Search(benchSnapshot, "number 4240"));
    }

    [Fact]
    public async Task ScoopScannerWorkspaceStoreAndFileWatcherCoordinateCleanly()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-user");
        var scoopGlobal = Path.Combine(sandbox.RootDirectory, "scoop-global");

        // User installed valid app + broken app.
        var okVerDir = Path.Combine(scoopUser, "apps", "ripgrep", "14.1.0");
        var okCurrent = Path.Combine(scoopUser, "apps", "ripgrep", "current");
        Directory.CreateDirectory(okVerDir);
        var scoopSelfDir = Path.Combine(scoopUser, "apps", "scoop", "current");
        Directory.CreateDirectory(scoopSelfDir);
        await File.WriteAllTextAsync(
            Path.Combine(scoopSelfDir, "manifest.json"),
            """{"version":"0.6.0","description":"A command-line installer for Windows"}""",
            TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(scoopUser, "apps", "broken-app"));
        CreateDirectoryJunction(okCurrent, okVerDir);

        await File.WriteAllTextAsync(Path.Combine(okVerDir, "rg.exe"), string.Empty, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(okVerDir, "manifest.json"),
            """{"version":"14.1.0","description":"Fast search","bin":"rg.exe"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(okVerDir, "install.json"),
            """{"bucket":"main","architecture":"64bit"}""",
            TestContext.Current.CancellationToken);

        // Global installed app.
        var globalVer = Path.Combine(scoopGlobal, "apps", "7zip", "24.08");
        var globalCurrent = Path.Combine(scoopGlobal, "apps", "7zip", "current");
        Directory.CreateDirectory(globalVer);
        CreateDirectoryJunction(globalCurrent, globalVer);
        await File.WriteAllTextAsync(Path.Combine(globalVer, "7z.exe"), string.Empty, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(globalVer, "manifest.json"),
            """{"version":"24.08","description":"Archiver","bin":"7z.exe"}""",
            TestContext.Current.CancellationToken);

        // Bucket manifest.
        var bucketDir = Path.Combine(scoopUser, "buckets", "main", "bucket");
        Directory.CreateDirectory(bucketDir);
        await File.WriteAllTextAsync(
            Path.Combine(bucketDir, "ripgrep.json"),
            """{"version":"14.1.0","description":"Fast search"}""",
            TestContext.Current.CancellationToken);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopUser,
            ["SCOOP_GLOBAL"] = scoopGlobal,
        };
        var pathResolver = new ScoopPathResolver(
            k => env.TryGetValue(k, out var v) ? v : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var catalogStore = new CatalogIndexStore(paths, timeProvider: sandbox.TimeProvider);
        var scanner = new ScoopScanner(pathResolver, catalogStore, timeProvider: sandbox.TimeProvider);
        var store = new ScoopWorkspaceStore(scanner);

        Assert.Empty(store.SearchCatalog("ripgrep"));

        ScoopWorkspaceSnapshot? notified = null;
        store.WorkspaceUpdated += (_, snap) => notified = snap;

        var snapshot = await store.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Same(snapshot, notified);
        Assert.Null(snapshot.RootResolutionFailure);
        Assert.Equal(4, snapshot.InstalledApps.Count); // broken-app, ripgrep, scoop (User), 7zip (Global)
        Assert.Contains(snapshot.InstalledApps, a => a.Name == "scoop" && a.Scope == ScoopScope.User && !a.IsBroken);
        Assert.Contains(snapshot.InstalledApps, a => a.Name == "ripgrep" && a.Scope == ScoopScope.User && !a.IsBroken && a.Bucket == "main");
        Assert.Contains(snapshot.InstalledApps, a => a.Name == "broken-app" && a.IsBroken);
        Assert.Contains(snapshot.InstalledApps, a => a.Name == "7zip" && a.Scope == ScoopScope.Global && !a.IsBroken);

        var found = store.SearchCatalog("ripgrep");
        Assert.Single(found);

        // Blocking customScoopRoot returns RootResolutionFailure cleanly.
        var failedSnap = await store.RefreshAsync(
            new WinRackSettings { CustomScoopRoot = Path.Combine(sandbox.RootDirectory, "missing") },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(failedSnap.Roots);
        Assert.NotNull(failedSnap.RootResolutionFailure);
        Assert.Equal(WinRackErrorCode.ValidationFailed, failedSnap.RootResolutionFailure.Value.Code);

        // ScoopFileWatcher: suppression blocks internal write; external write triggers event after settle.
        using var watcher = new ScoopFileWatcher(TimeSpan.FromMilliseconds(50), sandbox.TimeProvider);
        Assert.False(watcher.IsWatching);

        var changeTcs = new TaskCompletionSource<ScoopExternalChangeEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.ExternalChangeDetected += (_, args) => changeTcs.TrySetResult(args);

        watcher.Start(scoopUser);
        Assert.True(watcher.IsWatching);

        using (watcher.EnterWriteSuppression())
        {
            await File.WriteAllTextAsync(Path.Combine(scoopUser, "internal.tmp"), "suppressed", TestContext.Current.CancellationToken);
            await Task.Delay(120, TestContext.Current.CancellationToken);
        }

        Assert.False(changeTcs.Task.IsCompleted);

        var externalFile = Path.Combine(scoopUser, "external-trigger.txt");
        await File.WriteAllTextAsync(externalFile, "external", TestContext.Current.CancellationToken);

        var completedTask = await Task.WhenAny(
            changeTcs.Task,
            Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Same(changeTcs.Task, completedTask);

        watcher.Stop();
        Assert.False(watcher.IsWatching);
    }

    [Fact]
    public async Task ScoopReviewRegressionsCoverBomV060MetadataArchFallbackJunctionSafetyAndGenerationOrdering()
    {
        using var sandbox = new IsolatedWinRackSandbox();

        // 1. UTF-8 BOM config.json is accepted cleanly by ScoopPathResolver.
        var profileDir = Path.Combine(sandbox.RootDirectory, "bom-profile");
        var bomConfigPath = Path.Combine(profileDir, ".config", "scoop", "config.json");
        var bomScoopRoot = Path.Combine(sandbox.RootDirectory, "bom-scoop");
        Directory.CreateDirectory(Path.GetDirectoryName(bomConfigPath)!);
        Directory.CreateDirectory(Path.Combine(bomScoopRoot, "apps", "scoop", "current"));
        var bomBytes = new byte[] { 0xEF, 0xBB, 0xBF };
        var configJsonBytes = Encoding.UTF8.GetBytes($"{{\"root_path\":\"{bomScoopRoot.Replace("\\", "\\\\")}\"}}");
        await File.WriteAllBytesAsync(bomConfigPath, [.. bomBytes, .. configJsonBytes], TestContext.Current.CancellationToken);

        var resolver = new ScoopPathResolver(_ => null, profileDir, sandbox.RootDirectory);
        var bomResolution = resolver.Resolve();
        Assert.True(bomResolution.TryGetSuccess(out var bomRoots));
        Assert.Equal(bomScoopRoot, bomRoots.UserRoot);
        Assert.Equal(ScoopRootSource.ScoopConfigFile, bomRoots.UserRootSource);

        // 2. Selected architecture omits shortcuts -> falls back to top-level shortcuts, not unrelated 32bit.
        var archAppDir = Path.Combine(bomScoopRoot, "apps", "archapp", "current");
        Directory.CreateDirectory(Path.Combine(archAppDir, "bin"));
        await File.WriteAllTextAsync(Path.Combine(archAppDir, "bin", "app.exe"), string.Empty, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(archAppDir, "bin", "helper32.exe"), string.Empty, TestContext.Current.CancellationToken);
        var archManifestJson = """
            {
              "version": "1.2.3",
              "shortcuts": [["bin\\app.exe", "Main App"]],
              "architecture": {
                "64bit": {},
                "32bit": { "shortcuts": [["bin\\helper32.exe", "Helper32"]] }
              }
            }
            """;
        var archManifestPath = Path.Combine(archAppDir, "scoop-manifest.json");
        await File.WriteAllBytesAsync(archManifestPath, [.. bomBytes, .. Encoding.UTF8.GetBytes(archManifestJson)], TestContext.Current.CancellationToken);

        var archManifest = ManifestReader.TryReadManifest(archManifestPath, "64bit");
        Assert.NotNull(archManifest);
        var archPrimary = ManifestReader.ResolvePrimaryExecutable(archAppDir, archManifest);
        Assert.Equal(Path.Combine(archAppDir, "bin", "app.exe"), archPrimary.PrimaryExecutablePath);

        // 3. v0.6.0 scoop-manifest.json & scoop-install.json precedence + plain current without version omits sibling guess.
        await File.WriteAllTextAsync(
            Path.Combine(archAppDir, "manifest.json"),
            """{"version":"0.0.1-stale"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(archAppDir, "scoop-install.json"),
            """{"bucket":"extras","architecture":"64bit"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(archAppDir, "install.json"),
            """{"bucket":"stale-bucket"}""",
            TestContext.Current.CancellationToken);

        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();
        var scanner = new ScoopScanner(resolver, new CatalogIndexStore(paths, timeProvider: sandbox.TimeProvider), sandbox.TimeProvider);
        var apps = scanner.ScanInstalledApps(bomRoots);
        var archApp = Assert.Single(apps, a => a.Name == "archapp");
        Assert.False(archApp.IsBroken);
        Assert.Equal("1.2.3", archApp.Version);
        Assert.Equal("extras", archApp.Bucket);

        var plainNoVersion = Path.Combine(bomScoopRoot, "apps", "noversion");
        Directory.CreateDirectory(Path.Combine(plainNoVersion, "current"));
        Directory.CreateDirectory(Path.Combine(plainNoVersion, "2.0"));
        await File.WriteAllTextAsync(
            Path.Combine(plainNoVersion, "current", "manifest.json"),
            """{"description":"Versionless"}""",
            TestContext.Current.CancellationToken);
        Assert.Null(JunctionVersionResolver.ResolveCurrentVersion(plainNoVersion));

        // 4. Descendant cyclic junction is skipped safely during fallback .exe discovery.
        var cycApp = Path.Combine(sandbox.RootDirectory, "cyc-app");
        Directory.CreateDirectory(cycApp);
        await File.WriteAllTextAsync(Path.Combine(cycApp, "only.exe"), string.Empty, TestContext.Current.CancellationToken);
        CreateDirectoryJunction(Path.Combine(cycApp, "loop"), cycApp);
        var cycExe = ManifestReader.ResolvePrimaryExecutable(cycApp, null);
        Assert.Equal(Path.Combine(cycApp, "only.exe"), cycExe.PrimaryExecutablePath);

        // 5. ScoopWorkspaceStore generation guard prevents slow older refresh from overwriting newer refresh.
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSlowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubScanner = new ControlledOrderingScanner(
            slowStarted,
            allowSlowFinish,
            bomRoots,
            sandbox.TimeProvider.GetUtcNow());
        var wsStore = new ScoopWorkspaceStore(stubScanner);
        var notifiedCount = 0;
        wsStore.WorkspaceUpdated += (_, _) => Interlocked.Increment(ref notifiedCount);

        var slowTask = wsStore.RefreshAsync(new WinRackSettings { CustomScoopRoot = bomScoopRoot }, cancellationToken: TestContext.Current.CancellationToken);
        await slowStarted.Task;
        var fastSnap = await wsStore.RefreshAsync(new WinRackSettings { CustomScoopRoot = Path.Combine(sandbox.RootDirectory, "invalid") }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(fastSnap.RootResolutionFailure);

        allowSlowFinish.SetResult();
        var returnedFromSlow = await slowTask;
        Assert.NotNull(returnedFromSlow.RootResolutionFailure);
        Assert.NotNull(wsStore.CurrentSnapshot?.RootResolutionFailure);
        Assert.Equal(1, notifiedCount);

        // 6. int.MaxValue bounded read does not overflow, multi-hop local junction chain passes,
        // and selected arch missing shortcut falls back to top-level shortcut.
        var sampleFile = Path.Combine(sandbox.RootDirectory, "maxint-read.txt");
        await File.WriteAllTextAsync(sampleFile, "ok", TestContext.Current.CancellationToken);
        Assert.True(AtomicFileWriter.TryReadBoundedBytesShared(sampleFile, int.MaxValue, out var maxIntBytes));
        Assert.Equal("ok", Encoding.UTF8.GetString(maxIntBytes));

        var hopTarget = Path.Combine(sandbox.RootDirectory, "hop-target");
        var hop1 = Path.Combine(sandbox.RootDirectory, "hop-1");
        var hop2 = Path.Combine(sandbox.RootDirectory, "hop-2");
        Directory.CreateDirectory(hopTarget);
        CreateDirectoryJunction(hop1, hopTarget);
        CreateDirectoryJunction(hop2, hop1);
        Assert.True(LocalPathGuard.IsSafeLocalDirectoryTarget(hop2));

        var fallbackShortcutManifest = Path.Combine(archAppDir, "fallback-shortcut.json");
        await File.WriteAllTextAsync(
            fallbackShortcutManifest,
            """
            {
              "version": "1.2.4",
              "shortcuts": [["bin\\app.exe", "Fallback Top-Level"]],
              "architecture": {
                "64bit": { "shortcuts": [["bin\\missing64.exe", "Missing64"]] }
              }
            }
            """,
            TestContext.Current.CancellationToken);
        var fallbackParsed = ManifestReader.TryReadManifest(fallbackShortcutManifest, "64bit");
        var fallbackExe = ManifestReader.ResolvePrimaryExecutable(archAppDir, fallbackParsed);
        Assert.Equal(Path.Combine(archAppDir, "bin", "app.exe"), fallbackExe.PrimaryExecutablePath);
    }

    [Fact]
    public async Task ScoopScannerEnrichesHoldLatestVersionHasUpdateAndStorageMetrics()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-user");
        var scoopGlobal = Path.Combine(sandbox.RootDirectory, "scoop-global");

        // Scoop self directory so resolver marks user root as existing.
        var scoopSelfDir = Path.Combine(scoopUser, "apps", "scoop", "current");
        Directory.CreateDirectory(scoopSelfDir);
        await File.WriteAllTextAsync(
            Path.Combine(scoopSelfDir, "manifest.json"),
            """{"version":"0.6.0","description":"Scoop"}""",
            ct);

        // 1. Held outdated app with 2 old version directories (LatestVersion populated, HasUpdate suppressed by hold).
        var rgCurrentTarget = Path.Combine(scoopUser, "apps", "ripgrep", "14.0.0");
        Directory.CreateDirectory(rgCurrentTarget);
        Directory.CreateDirectory(Path.Combine(scoopUser, "apps", "ripgrep", "13.0.0"));
        Directory.CreateDirectory(Path.Combine(scoopUser, "apps", "ripgrep", "13.5.0"));
        CreateDirectoryJunction(Path.Combine(scoopUser, "apps", "ripgrep", "current"), rgCurrentTarget);
        await File.WriteAllTextAsync(
            Path.Combine(rgCurrentTarget, "manifest.json"),
            """{"version":"14.0.0","description":"Fast search"}""",
            ct);
        await File.WriteAllTextAsync(
            Path.Combine(rgCurrentTarget, "install.json"),
            """{"bucket":"main","architecture":"64bit","hold":true}""",
            ct);

        // 1b. Unheld outdated app matched by explicit bucket.
        var batCurrentTarget = Path.Combine(scoopUser, "apps", "bat", "0.24.0");
        Directory.CreateDirectory(batCurrentTarget);
        CreateDirectoryJunction(Path.Combine(scoopUser, "apps", "bat", "current"), batCurrentTarget);
        await File.WriteAllTextAsync(
            Path.Combine(batCurrentTarget, "manifest.json"),
            """{"version":"0.24.0","description":"Cat clone"}""",
            ct);
        await File.WriteAllTextAsync(
            Path.Combine(batCurrentTarget, "install.json"),
            """{"bucket":"main","architecture":"64bit","hold":false}""",
            ct);

        // 2. Up-to-date unheld app.
        var jqCurrentTarget = Path.Combine(scoopUser, "apps", "jq", "1.7.1");
        Directory.CreateDirectory(jqCurrentTarget);
        CreateDirectoryJunction(Path.Combine(scoopUser, "apps", "jq", "current"), jqCurrentTarget);
        await File.WriteAllTextAsync(
            Path.Combine(jqCurrentTarget, "manifest.json"),
            """{"version":"1.7.1","description":"JSON processor"}""",
            ct);
        await File.WriteAllTextAsync(
            Path.Combine(jqCurrentTarget, "install.json"),
            """{"bucket":"main","architecture":"64bit","hold":false}""",
            ct);

        // 3. Bucketless app uniquely matched in extras bucket.
        var fdCurrentTarget = Path.Combine(scoopUser, "apps", "fd", "9.0.0");
        Directory.CreateDirectory(fdCurrentTarget);
        CreateDirectoryJunction(Path.Combine(scoopUser, "apps", "fd", "current"), fdCurrentTarget);
        await File.WriteAllTextAsync(
            Path.Combine(fdCurrentTarget, "manifest.json"),
            """{"version":"9.0.0","description":"Find alternative"}""",
            ct);

        // 4. Bucketless app present in multiple buckets (ambiguous -> LatestVersion stays null).
        var dupCurrentTarget = Path.Combine(scoopUser, "apps", "dup", "1.0.0");
        Directory.CreateDirectory(dupCurrentTarget);
        CreateDirectoryJunction(Path.Combine(scoopUser, "apps", "dup", "current"), dupCurrentTarget);
        await File.WriteAllTextAsync(
            Path.Combine(dupCurrentTarget, "manifest.json"),
            """{"version":"1.0.0","description":"Ambiguous"}""",
            ct);

        // 5. Broken app (no current directory).
        Directory.CreateDirectory(Path.Combine(scoopUser, "apps", "broken-app"));

        // 6. Global app with 1 old version directory.
        var globalCurrentTarget = Path.Combine(scoopGlobal, "apps", "7zip", "24.08");
        Directory.CreateDirectory(globalCurrentTarget);
        Directory.CreateDirectory(Path.Combine(scoopGlobal, "apps", "7zip", "23.00"));
        CreateDirectoryJunction(Path.Combine(scoopGlobal, "apps", "7zip", "current"), globalCurrentTarget);
        await File.WriteAllTextAsync(
            Path.Combine(globalCurrentTarget, "manifest.json"),
            """{"version":"24.08","description":"Archiver"}""",
            ct);

        // 7. Cache files + junction inside cache (junction target must be skipped to prevent double counting).
        var cacheDir = Path.Combine(scoopUser, "cache");
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllBytesAsync(Path.Combine(cacheDir, "ripgrep#14.0.0#a.zip"), new byte[128], ct);
        await File.WriteAllBytesAsync(Path.Combine(cacheDir, "jq#1.7.1#b.zip"), new byte[256], ct);
        var externalCacheTarget = Path.Combine(sandbox.RootDirectory, "external-cache-target");
        Directory.CreateDirectory(externalCacheTarget);
        await File.WriteAllBytesAsync(Path.Combine(externalCacheTarget, "ignored.bin"), new byte[1024], ct);
        CreateDirectoryJunction(Path.Combine(cacheDir, "linked-dir"), externalCacheTarget);

        // 8. Buckets (main + extras).
        var mainBucketDir = Path.Combine(scoopUser, "buckets", "main", "bucket");
        var extrasBucketDir = Path.Combine(scoopUser, "buckets", "extras", "bucket");
        Directory.CreateDirectory(mainBucketDir);
        Directory.CreateDirectory(extrasBucketDir);
        await File.WriteAllTextAsync(Path.Combine(mainBucketDir, "ripgrep.json"), """{"version":"14.1.0","description":"Fast search"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(mainBucketDir, "bat.json"), """{"version":"0.25.0","description":"Cat clone"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(mainBucketDir, "jq.json"), """{"version":"1.7.1","description":"JSON processor"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(mainBucketDir, "dup.json"), """{"version":"2.0.0","description":"Dup main"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(extrasBucketDir, "fd.json"), """{"version":"10.2.0","description":"Find alternative"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(extrasBucketDir, "dup.json"), """{"version":"3.0.0","description":"Dup extras"}""", ct);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopUser,
            ["SCOOP_GLOBAL"] = scoopGlobal,
        };
        var pathResolver = new ScoopPathResolver(
            k => env.TryGetValue(k, out var v) ? v : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var catalogStore = new CatalogIndexStore(paths, timeProvider: sandbox.TimeProvider);
        var scanner = new ScoopScanner(pathResolver, catalogStore, timeProvider: sandbox.TimeProvider);

        var snapshot = await scanner.ScanWorkspaceAsync(forceRefreshCatalog: true, cancellationToken: ct);
        Assert.Null(snapshot.RootResolutionFailure);

        var rg = Assert.Single(snapshot.InstalledApps, static a => a.Name == "ripgrep");
        Assert.True(rg.IsHeld);
        Assert.Equal("14.1.0", rg.LatestVersion);
        Assert.False(rg.HasUpdate);

        var bat = Assert.Single(snapshot.InstalledApps, static a => a.Name == "bat");
        Assert.False(bat.IsHeld);
        Assert.Equal("0.25.0", bat.LatestVersion);
        Assert.True(bat.HasUpdate);

        var jq = Assert.Single(snapshot.InstalledApps, static a => a.Name == "jq");
        Assert.False(jq.IsHeld);
        Assert.Equal("1.7.1", jq.LatestVersion);
        Assert.False(jq.HasUpdate);

        var fd = Assert.Single(snapshot.InstalledApps, static a => a.Name == "fd");
        Assert.False(fd.IsHeld);
        Assert.Equal("10.2.0", fd.LatestVersion);
        Assert.True(fd.HasUpdate);

        var dup = Assert.Single(snapshot.InstalledApps, static a => a.Name == "dup");
        Assert.Null(dup.LatestVersion);
        Assert.False(dup.HasUpdate);

        var broken = Assert.Single(snapshot.InstalledApps, static a => a.Name == "broken-app");
        Assert.True(broken.IsBroken);
        Assert.False(broken.IsHeld);
        Assert.Null(broken.LatestVersion);
        Assert.False(broken.HasUpdate);

        Assert.NotNull(snapshot.StorageMetrics);
        Assert.Equal(384L, snapshot.StorageMetrics.CacheBytes);
        Assert.Equal(2, snapshot.StorageMetrics.CacheFileCount);
        Assert.Equal(3, snapshot.StorageMetrics.OldVersionDirectoryCount);
        Assert.Equal(2, snapshot.StorageMetrics.AppsWithOldVersionsCount);
    }

    private sealed class ControlledOrderingScanner(
        TaskCompletionSource slowStarted,
        TaskCompletionSource allowSlowFinish,
        ScoopRootResolution okRoots,
        DateTimeOffset now) : IScoopScanner
    {
        private int _callCount;

        public IReadOnlyList<ScoopInstalledApp> ScanInstalledApps(ScoopRootResolution roots) => [];

        public IReadOnlyList<ScoopBucketInfo> ScanBuckets(ScoopRootResolution roots) => [];

        public ScoopStorageMetrics ScanStorageMetrics(ScoopRootResolution roots) => ScoopStorageMetrics.Empty;

        public Task<ScoopCatalogSnapshot> ScanCatalogAsync(
            ScoopRootResolution roots,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ScoopCatalogSnapshot(now, [], [], WasRebuiltFromCorruption: false));

        public async Task<ScoopWorkspaceSnapshot> ScanWorkspaceAsync(
            WinRackSettings? settings = null,
            bool forceRefreshCatalog = false,
            CancellationToken cancellationToken = default)
        {
            var seq = Interlocked.Increment(ref _callCount);
            if (seq == 1)
            {
                slowStarted.TrySetResult();
                await allowSlowFinish.Task.WaitAsync(cancellationToken);
                return new ScoopWorkspaceSnapshot(
                    now,
                    okRoots,
                    RootResolutionFailure: null,
                    [],
                    new ScoopCatalogSnapshot(now, [], [], WasRebuiltFromCorruption: false));
            }

            return new ScoopWorkspaceSnapshot(
                now,
                null,
                new WinRackFailure(WinRackErrorCode.ValidationFailed, "Invalid customScoopRoot"),
                [],
                new ScoopCatalogSnapshot(now, [], [], WasRebuiltFromCorruption: false));
        }
    }

    [Fact]
    public async Task ScoopScannerSkipsCoreScoopRepositoryDirectoryInsteadOfReportingBrokenApp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-user");
        var scoopCoreBin = Path.Combine(scoopUser, "apps", "scoop", "current", "bin");
        Directory.CreateDirectory(scoopCoreBin);
        await File.WriteAllTextAsync(Path.Combine(scoopCoreBin, "scoop.ps1"), "# scoop core", ct);

        var okAppDir = Path.Combine(scoopUser, "apps", "7zip", "26.06");
        var okCurrent = Path.Combine(scoopUser, "apps", "7zip", "current");
        Directory.CreateDirectory(okAppDir);
        CreateDirectoryJunction(okCurrent, okAppDir);
        await File.WriteAllTextAsync(Path.Combine(okAppDir, "scoop-manifest.json"), """{"version":"26.06","description":"Archiver"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(okAppDir, "scoop-install.json"), """{"bucket":"main","architecture":"64bit"}""", ct);

        var resolver = new ScoopPathResolver(
            k => string.Equals(k, "SCOOP", StringComparison.OrdinalIgnoreCase) ? scoopUser : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var logger = new CapturingLogger<ScoopScanner>();
        var scanner = new ScoopScanner(
            resolver,
            new CatalogIndexStore(paths, timeProvider: sandbox.TimeProvider),
            sandbox.TimeProvider,
            logger);

        var snapshot = await scanner.ScanWorkspaceAsync(cancellationToken: ct);
        var onlyApp = Assert.Single(snapshot.InstalledApps);
        Assert.Equal("7zip", onlyApp.Name);
        Assert.False(onlyApp.IsBroken);
        Assert.Contains(logger.Entries, static e => e.EventId.Id == 1001 && e.Message.Contains("1 apps (0 broken)", StringComparison.Ordinal));

        // Verify ScoopFileWatcher filters deep runtime app/persist churn while keeping real Scoop mutations.
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(string.Empty, Path.Combine(scoopUser, "apps", "7zip")));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, string.Empty));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, scoopUser));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(sandbox.RootDirectory, "outside.txt")));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "apps", "7zip", "current")));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "apps", "7zip", "current", "scoop-manifest.json")));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "buckets", "main", ".git", "HEAD")));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "persist", "rider")));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "shims", "7z.exe")));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "cache", "7zip#26.06.7z")));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "apps", "rider", "current", "profile", "system", "tmp", "run.log")));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "apps", "chrome", "current", "debug.log")));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "persist", "googlechrome", "User Data", "Default", "History")));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "persist", "rider", "system", "caches", "index.dat")));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "other", "nested.tmp")));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "apps"), WatcherChangeTypes.Changed));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "cache"), WatcherChangeTypes.Changed));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "apps", "mobaxterm", "26.7"), WatcherChangeTypes.Changed));
        Assert.False(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "persist", "rider"), WatcherChangeTypes.Changed));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "cache", "7zip#26.06.7z"), WatcherChangeTypes.Changed));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "apps", "7zip", "current", "scoop-install.json"), WatcherChangeTypes.Changed));
        Assert.True(ScoopFileWatcher.IsRelevantScoopPath(scoopUser, Path.Combine(scoopUser, "shims", "7z.shim"), WatcherChangeTypes.Changed));

        // Verify ScoopPathResolver honors config.json global_path when SCOOP_GLOBAL is unset while preferring SCOOP_GLOBAL.
        var configuredGlobalDir = Path.Combine(sandbox.RootDirectory, "configured-global");
        var scoopConfigPath = resolver.GetScoopConfigFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(scoopConfigPath)!);
        await File.WriteAllTextAsync(
            scoopConfigPath,
            $$"""{"global_path":"{{configuredGlobalDir.Replace("\\", "\\\\", StringComparison.Ordinal)}}"}""",
            ct);
        var resolvedWithConfigGlobal = resolver.Resolve();
        Assert.True(resolvedWithConfigGlobal.TryGetSuccess(out var rootsWithConfigGlobal));
        Assert.Equal(configuredGlobalDir, rootsWithConfigGlobal.GlobalRoot);

        var envGlobalDir = Path.Combine(sandbox.RootDirectory, "env-global");
        var envOverrideResolver = new ScoopPathResolver(
            k => k.ToUpperInvariant() switch
            {
                "SCOOP" => scoopUser,
                "SCOOP_GLOBAL" => envGlobalDir,
                _ => null,
            },
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        Assert.True(envOverrideResolver.Resolve().TryGetSuccess(out var rootsWithEnvGlobal));
        Assert.Equal(envGlobalDir, rootsWithEnvGlobal.GlobalRoot);

        // Live ScoopFileWatcher ignores runtime app/persist churn (including direct INI/backup writes inside
        // apps/<app>/<version> and persist/<app> that update parent directory LastWrite) while still firing
        // for genuine Scoop metadata updates.
        var persistAppDir = Path.Combine(scoopUser, "persist", "rider");
        var persistNestedDir = Path.Combine(persistAppDir, "system");
        var portableAppVersionDir = Path.Combine(scoopUser, "apps", "mobaxterm", "26.7");
        var shimsDir = Path.Combine(scoopUser, "shims");
        Directory.CreateDirectory(persistNestedDir);
        Directory.CreateDirectory(portableAppVersionDir);
        Directory.CreateDirectory(shimsDir);
        using var liveWatcher = new ScoopFileWatcher(TimeSpan.FromMilliseconds(40), sandbox.TimeProvider);
        var observedEvents = new System.Collections.Concurrent.ConcurrentQueue<ScoopExternalChangeEventArgs>();
        var probeTcs = new TaskCompletionSource<ScoopExternalChangeEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadataTcs = new TaskCompletionSource<ScoopExternalChangeEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        liveWatcher.ExternalChangeDetected += (_, args) =>
        {
            observedEvents.Enqueue(args);
            if (args.ChangedPath.EndsWith("watcher-ready.shim", StringComparison.OrdinalIgnoreCase))
            {
                probeTcs.TrySetResult(args);
            }
            else if (args.ChangedPath.EndsWith("scoop-install.json", StringComparison.OrdinalIgnoreCase))
            {
                metadataTcs.TrySetResult(args);
            }
        };
        liveWatcher.Start(scoopUser);

        // Establish watcher readiness with an observed shim probe event, then verify runtime writes produce no event
        // before a real Scoop metadata update triggers a notification explicitly identifying scoop-install.json.
        await File.WriteAllTextAsync(Path.Combine(shimsDir, "watcher-ready.shim"), "ready", ct);
        Assert.Same(probeTcs.Task, await Task.WhenAny(probeTcs.Task, Task.Delay(TimeSpan.FromSeconds(5), ct)));
        while (observedEvents.TryDequeue(out _))
        {
            // Drain initial readiness probe event.
        }

        await File.WriteAllTextAsync(Path.Combine(persistNestedDir, "cache.tmp"), "idle-churn", ct);
        await File.WriteAllTextAsync(Path.Combine(persistAppDir, "settings.ini"), "runtime-settings", ct);
        await File.WriteAllTextAsync(Path.Combine(portableAppVersionDir, "MobaXterm.ini"), "autosave", ct);
        await File.WriteAllTextAsync(Path.Combine(portableAppVersionDir, "MobaXterm backup.zip"), "backup", ct);
        await File.WriteAllTextAsync(Path.Combine(okCurrent, "scoop-install.json"), """{"bucket":"main","architecture":"64bit","hold":true}""", ct);

        var winner = await Task.WhenAny(metadataTcs.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
        Assert.Same(metadataTcs.Task, winner);
        var metadataEvent = await metadataTcs.Task;
        Assert.EndsWith("scoop-install.json", metadataEvent.ChangedPath, StringComparison.OrdinalIgnoreCase);
        Assert.All(
            observedEvents,
            static ev =>
            {
                Assert.DoesNotContain("MobaXterm", ev.ChangedPath, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("cache.tmp", ev.ChangedPath, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("settings.ini", ev.ChangedPath, StringComparison.OrdinalIgnoreCase);
            });
        liveWatcher.Stop();
    }

    [Fact]
    public async Task ScoopScannerReportsMissingManifestUsingV060DiagnosticMessage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-user");
        var missingManifestVer = Path.Combine(scoopUser, "apps", "corrupt-app", "1.0.0");
        var missingManifestCurrent = Path.Combine(scoopUser, "apps", "corrupt-app", "current");
        Directory.CreateDirectory(missingManifestVer);
        CreateDirectoryJunction(missingManifestCurrent, missingManifestVer);

        var resolver = new ScoopPathResolver(
            k => string.Equals(k, "SCOOP", StringComparison.OrdinalIgnoreCase) ? scoopUser : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scanner = new ScoopScanner(
            resolver,
            new CatalogIndexStore(paths, timeProvider: sandbox.TimeProvider),
            sandbox.TimeProvider);

        var snapshot = await scanner.ScanWorkspaceAsync(cancellationToken: ct);
        var broken = Assert.Single(snapshot.InstalledApps);
        Assert.Equal("corrupt-app", broken.Name);
        Assert.True(broken.IsBroken);
        Assert.Equal("Missing or invalid scoop-manifest.json / manifest.json.", broken.BrokenReason);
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
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.True(Directory.Exists(linkPath));
    }
}
