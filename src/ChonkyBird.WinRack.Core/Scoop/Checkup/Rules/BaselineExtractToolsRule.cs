using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Baseline checkup rule verifying core archive extractors (<c>7zip</c>, <c>lessmsi</c>, <c>innounp</c>, <c>dark</c>)
/// and <c>use_lessmsi=true</c> / <c>use_external_7zip=false</c>, while surfacing an optional hint if an external <c>7z.exe</c> exists.
/// </summary>
public sealed class BaselineExtractToolsRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>baseline.extract-tools</c>).
    /// </summary>
    public const string CanonicalRuleId = "baseline.extract-tools";

    private static readonly (string AppName, string PackageSpec)[] RequiredExtractors =
    [
        ("7zip", "main/7zip"),
        ("lessmsi", "main/lessmsi"),
        ("innounp", "main/innounp"),
        ("dark", "main/dark"),
    ];

    private readonly IScoopCommandExecutor _commandExecutor;
    private readonly ScoopConfigStore _configStore;
    private readonly Func<string, string?> _environmentReader;

    /// <summary>
    /// Initializes a new <see cref="BaselineExtractToolsRule"/>.
    /// </summary>
    /// <param name="commandExecutor">Scoop CLI executor for installing extractors.</param>
    /// <param name="configStore">Scoop config store updating <c>use_lessmsi</c> and <c>use_external_7zip</c>.</param>
    /// <param name="environmentReader">Optional environment reader for testing <c>PATH</c> probing.</param>
    public BaselineExtractToolsRule(
        IScoopCommandExecutor commandExecutor,
        ScoopConfigStore configStore,
        Func<string, string?>? environmentReader = null)
    {
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(configStore);

        _commandExecutor = commandExecutor;
        _configStore = configStore;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
    }

    /// <inheritdoc />
    public string RuleId => CanonicalRuleId;

    /// <inheritdoc />
    public CheckupRuleCategory Category => CheckupRuleCategory.Baseline;

    /// <inheritdoc />
    public bool RequiresElevation => false;

    /// <inheritdoc />
    public ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Roots is null || !context.Roots.UserRootExists)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Archive Extractors (7zip / lessmsi / innounp / dark)",
                "Scoop user installation is unavailable.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false));
        }

        if (context.ScoopConfigLoadFailure is { } cfgFailure)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Archive Extractors (7zip / lessmsi / innounp / dark)",
                $"Scoop config.json could not be parsed ({cfgFailure.Code}); repair it before configuring extractors.",
                CheckupSeverity.Error,
                RequiresElevation,
                CanAutoFix: false));
        }

        var missing = RequiredExtractors
            .Where(item => !CheckupRuleHelpers.HasActiveApp(context.InstalledApps, item.AppName))
            .Select(item => item.AppName)
            .ToList();

        var lessMsiEnabled = context.ScoopConfig?.UseLessMsi == true;
        var external7ZipEnabled = context.ScoopConfig?.UseExternal7Zip == true;

        var has7Zip = !missing.Contains("7zip", StringComparer.OrdinalIgnoreCase);
        var external7zPath = !has7Zip ? FindExternalSevenZipOnPath(context.Roots.UserRoot, context.Roots.GlobalRoot) : null;

        if (missing.Count == 0 && lessMsiEnabled && !external7ZipEnabled)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Archive Extractors (7zip / lessmsi / innounp / dark)",
                "All archive extractors are installed and use_lessmsi=true is active.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        var issues = new List<string>();
        if (missing.Count > 0)
        {
            issues.Add($"Missing tools: {string.Join(", ", missing)}.");
        }

        if (!lessMsiEnabled)
        {
            issues.Add("use_lessmsi is not enabled.");
        }

        if (external7ZipEnabled && has7Zip)
        {
            issues.Add("use_external_7zip=true overrides Scoop-managed 7zip.");
        }

        var hint = external7zPath is not null
            ? "Install main/7zip & main/lessmsi (or optionally enable use_external_7zip=true to reuse the existing 7z.exe on PATH)."
            : "Install 7zip, lessmsi, innounp, dark and enable use_lessmsi=true (with use_external_7zip=false).";

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Archive Extractors (7zip / lessmsi / innounp / dark)",
            string.Join(' ', issues),
            CheckupSeverity.Warning,
            RequiresElevation,
            CanAutoFix: true,
            RemediationHint: hint));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Roots is null || !context.Roots.UserRootExists)
        {
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Scoop installation is required before installing extractors.");
        }

        if (context.ScoopConfigLoadFailure is { } loadFailure)
        {
            return WinRackResult.Fail(loadFailure.Code, loadFailure.Detail, loadFailure.Parameters);
        }

        foreach (var (appName, packageSpec) in RequiredExtractors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var installResult = await CheckupRuleHelpers.EnsureScoopPackageInstalledAsync(
                _commandExecutor,
                context,
                packageSpec,
                appName,
                cancellationToken).ConfigureAwait(false);
            if (installResult.TryGetFailure(out var installFailure))
            {
                return WinRackResult.Fail(installFailure.Code, installFailure.Detail, installFailure.Parameters);
            }
        }

        var cfgResult = await _configStore.ApplyExtractToolsConfigAsync(
            useLessMsi: true,
            useExternal7Zip: false,
            cancellationToken).ConfigureAwait(false);

        if (cfgResult.TryGetFailure(out var cfgFailure))
        {
            return WinRackResult.Fail(cfgFailure.Code, cfgFailure.Detail, cfgFailure.Parameters);
        }

        return WinRackResult.Ok();
    }

    private string? FindExternalSevenZipOnPath(string? scoopUserRoot, string? scoopGlobalRoot)
    {
        var pathValue = _environmentReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return null;
        }

        var normalizedUser = NormalizePrefix(scoopUserRoot);
        var normalizedGlobal = NormalizePrefix(scoopGlobalRoot);

        foreach (var segment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
            {
                continue;
            }

            if ((normalizedUser is not null && safeDir.StartsWith(normalizedUser, StringComparison.OrdinalIgnoreCase)) ||
                (normalizedGlobal is not null && safeDir.StartsWith(normalizedGlobal, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var candidate = Path.Combine(safeDir, "7z.exe");
            if (LocalPathGuard.IsSafeLocalPath(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? NormalizePrefix(string? path)
        => LocalPathGuard.TryNormalizeLocalPath(path, out var safe)
            ? safe.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar
            : null;
}
