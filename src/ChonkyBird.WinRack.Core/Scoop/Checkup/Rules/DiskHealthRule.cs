using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Captures volume filesystem format and free space telemetry for <see cref="DiskHealthRule"/>.
/// </summary>
/// <param name="RootPath">Drive root path (for example <c>C:\</c>).</param>
/// <param name="DriveFormat">Volume filesystem name (for example <c>NTFS</c>, <c>FAT32</c>, or <c>exFAT</c>).</param>
/// <param name="AvailableFreeSpaceBytes">Available free bytes on the volume.</param>
public sealed record VolumeHealthSnapshot(
    string RootPath,
    string DriveFormat,
    long AvailableFreeSpaceBytes);

/// <summary>
/// System health rule enforcing <c>NTFS</c> volumes and at least <c>2 GiB</c> free space
/// across Scoop and WinRack storage locations.
/// </summary>
public sealed class DiskHealthRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>health.disk-health</c>).
    /// </summary>
    public const string CanonicalRuleId = "health.disk-health";

    /// <summary>
    /// Minimum recommended available free disk space (<c>2 GiB</c>).
    /// </summary>
    public const long MinimumFreeSpaceBytes = 2L * 1024 * 1024 * 1024;

    private readonly Func<string, VolumeHealthSnapshot?> _volumeProbe;
    private readonly Func<string, string?> _volumeRootResolver;

    /// <summary>
    /// Initializes a new <see cref="DiskHealthRule"/>.
    /// </summary>
    /// <param name="volumeProbe">Optional injectable volume inspector defaulting to <see cref="DriveInfo"/>.</param>
    /// <param name="volumeRootResolver">Optional injectable volume root resolver defaulting to junction-aware drive root resolution.</param>
    public DiskHealthRule(
        Func<string, VolumeHealthSnapshot?>? volumeProbe = null,
        Func<string, string?>? volumeRootResolver = null)
    {
        _volumeProbe = volumeProbe ?? ProbeLocalDrive;
        _volumeRootResolver = volumeRootResolver ?? ResolveContainingVolumeRoot;
    }

    /// <inheritdoc />
    public string RuleId => CanonicalRuleId;

    /// <inheritdoc />
    public CheckupRuleCategory Category => CheckupRuleCategory.SystemHealth;

    /// <inheritdoc />
    public bool RequiresElevation => false;

    /// <inheritdoc />
    public ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var checkedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var volumes = new List<VolumeHealthSnapshot>();
        var failedRoots = new List<string>();

        var globalCandidate = context.Roots is { GlobalRootExists: true } ? context.Roots.GlobalRoot : null;
        foreach (var candidatePath in new[] { context.Roots?.UserRoot, globalCandidate, context.WinRackDataDirectory })
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(candidatePath, out var safePath))
            {
                continue;
            }

            var root = _volumeRootResolver(safePath);
            if (string.IsNullOrWhiteSpace(root) || !checkedRoots.Add(root))
            {
                continue;
            }

            var snapshot = _volumeProbe(root);
            if (snapshot is not null)
            {
                volumes.Add(snapshot);
            }
            else
            {
                failedRoots.Add(root);
            }
        }

        if (volumes.Count == 0 && failedRoots.Count == 0)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "NTFS Volume & Free Disk Space",
                "No local fixed drive path could be inspected.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false));
        }

        var nonNtfs = volumes
            .Where(v => !string.Equals(v.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nonNtfs.Count > 0)
        {
            var detail = string.Join(
                ", ",
                nonNtfs.Select(v => $"{v.RootPath} ({v.DriveFormat})"));
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "NTFS Volume & Free Disk Space",
                $"Non-NTFS volume detected ({detail}); Scoop directory junctions require NTFS.",
                CheckupSeverity.Error,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: "Move Scoop and WinRack storage to an NTFS-formatted local volume."));
        }

        var lowSpace = volumes
            .Where(v => v.AvailableFreeSpaceBytes < MinimumFreeSpaceBytes)
            .ToList();
        if (lowSpace.Count > 0)
        {
            var detail = string.Join(
                ", ",
                lowSpace.Select(v => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{v.RootPath} ({v.AvailableFreeSpaceBytes / (1024.0 * 1024 * 1024):F2} GiB free)")));
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "NTFS Volume & Free Disk Space",
                $"Low disk space below 2 GiB threshold: {detail}.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: "Run 'scoop cleanup * --cache' or free additional disk space."));
        }

        if (failedRoots.Count > 0)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "NTFS Volume & Free Disk Space",
                $"Unable to inspect volume telemetry for: {string.Join(", ", failedRoots)}.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false));
        }

        var summary = string.Join(
            ", ",
            volumes.Select(v => string.Create(
                CultureInfo.InvariantCulture,
                $"{v.RootPath} NTFS ({v.AvailableFreeSpaceBytes / (1024.0 * 1024 * 1024):F1} GiB free)")));

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "NTFS Volume & Free Disk Space",
            summary,
            CheckupSeverity.Pass,
            RequiresElevation,
            CanAutoFix: false));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail(
            WinRackErrorCode.ValidationFailed,
            "Disk health cannot be automatically modified."));

    private static string? ResolveContainingVolumeRoot(string safePath)
    {
        var probe = safePath;
        while (!string.IsNullOrWhiteSpace(probe))
        {
            if (Directory.Exists(probe))
            {
                try
                {
                    var target = new DirectoryInfo(probe).ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null && LocalPathGuard.TryNormalizeLocalPath(target.FullName, out var safeTarget))
                    {
                        return Path.GetPathRoot(safeTarget);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // Fall back to lexical drive root when link target metadata cannot be queried.
                }

                break;
            }

            var parent = Path.GetDirectoryName(probe);
            if (string.Equals(parent, probe, StringComparison.Ordinal))
            {
                break;
            }

            probe = parent;
        }

        return Path.GetPathRoot(safePath);
    }

    private static VolumeHealthSnapshot? ProbeLocalDrive(string rootPath)
    {
        try
        {
            var drive = new DriveInfo(rootPath);
            if (!drive.IsReady)
            {
                return null;
            }

            return new VolumeHealthSnapshot(
                rootPath,
                drive.DriveFormat,
                drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or DriveNotFoundException)
        {
            return null;
        }
    }
}
