using System.Collections.Frozen;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Orchestration.Routing;

/// <summary>
/// Identifies which Scoop package mutation operation is being evaluated against runtime domain boundaries.
/// </summary>
public enum ScoopPackageOperation
{
    /// <summary>
    /// Package installation (<c>scoop install</c>), which intercepts language runtimes in favor of <c>vfox</c>.
    /// </summary>
    Install = 0,

    /// <summary>
    /// Package update (<c>scoop update</c>), allowed for pre-existing or cleanup packages.
    /// </summary>
    Update = 1,

    /// <summary>
    /// Package removal (<c>scoop uninstall</c>), explicitly allowed so users can remove conflicting runtimes.
    /// </summary>
    Uninstall = 2,
}

/// <summary>
/// Describes the outcome of classifying a Scoop package specifier against <c>vfox</c> runtime ownership rules.
/// </summary>
/// <param name="RawPackageSpec">Original trimmed Scoop package specifier.</param>
/// <param name="BucketName">Optional stripped bucket prefix (for example <c>versions</c>).</param>
/// <param name="NormalizedPackageName">Normalized package name without any <c>&lt;bucket&gt;/</c> prefix.</param>
/// <param name="IsManagedRuntime"><see langword="true"/> when the package matches a runtime SDK managed by <c>vfox</c>.</param>
/// <param name="SuggestedVfoxSdk">Recommended <c>vfox</c> plugin identifier when <paramref name="IsManagedRuntime"/> is <see langword="true"/>.</param>
/// <param name="ShouldIntercept"><see langword="true"/> when the requested operation should be redirected to <c>vfox</c>.</param>
/// <param name="ErrorCode">Canonical interception code (<see cref="WinRackErrorCode.SdkManagedByVfox"/>) or <see cref="WinRackErrorCode.None"/>.</param>
/// <param name="Message">Guidance message explaining why runtime installation was redirected.</param>
public sealed record PackageDomainClassification(
    string RawPackageSpec,
    string? BucketName,
    string NormalizedPackageName,
    bool IsManagedRuntime,
    string? SuggestedVfoxSdk,
    bool ShouldIntercept,
    WinRackErrorCode ErrorCode,
    string? Message);

/// <summary>
/// Orthogonal domain classifier routing Scoop CLI apps versus <c>vfox</c>-managed language runtimes.
/// </summary>
public static partial class PackageDomainClassifier
{
    private static readonly FrozenDictionary<string, string> RuntimeStemToVfoxSdk =
        FrozenDictionary.ToFrozenDictionary(
            [
                new KeyValuePair<string, string>("java", "java"),
                new KeyValuePair<string, string>("openjdk", "java"),
                new KeyValuePair<string, string>("temurin", "java"),
                new KeyValuePair<string, string>("zulu", "java"),
                new KeyValuePair<string, string>("corretto", "java"),
                new KeyValuePair<string, string>("graalvm", "java"),
                new KeyValuePair<string, string>("nodejs", "nodejs"),
                new KeyValuePair<string, string>("node", "nodejs"),
                new KeyValuePair<string, string>("python", "python"),
                new KeyValuePair<string, string>("go", "golang"),
                new KeyValuePair<string, string>("golang", "golang"),
                new KeyValuePair<string, string>("flutter", "flutter"),
                new KeyValuePair<string, string>("maven", "maven"),
                new KeyValuePair<string, string>("gradle", "gradle"),
                new KeyValuePair<string, string>("dotnet", "dotnet"),
            ],
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Classifies <paramref name="packageSpec"/> for the specified <paramref name="operation"/>.
    /// Runtime packages are intercepted on <see cref="ScoopPackageOperation.Install"/> and explicitly permitted
    /// on <see cref="ScoopPackageOperation.Update"/> and <see cref="ScoopPackageOperation.Uninstall"/>.
    /// </summary>
    /// <param name="packageSpec">Scoop package name or <c>&lt;bucket&gt;/&lt;app&gt;</c> specifier.</param>
    /// <param name="operation">Scoop operation being performed.</param>
    /// <returns>Structured classification describing runtime ownership and interception policy.</returns>
    public static PackageDomainClassification Classify(
        string? packageSpec,
        ScoopPackageOperation operation = ScoopPackageOperation.Install)
    {
        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unsupported Scoop package operation.");
        }

        var trimmed = packageSpec?.Trim() ?? string.Empty;
        var (bucketName, normalizedName) = SplitBucketAndPackage(trimmed);
        var match = RuntimePackageRegex().Match(normalizedName);
        if (!match.Success)
        {
            return new PackageDomainClassification(
                trimmed,
                bucketName,
                normalizedName,
                IsManagedRuntime: false,
                SuggestedVfoxSdk: null,
                ShouldIntercept: false,
                WinRackErrorCode.None,
                Message: null);
        }

        var stem = match.Groups[1].Value;
        var suggestedSdk = RuntimeStemToVfoxSdk.TryGetValue(stem, out var mappedSdk)
            ? mappedSdk
            : stem.ToLowerInvariant();

        var shouldIntercept = operation == ScoopPackageOperation.Install;
        var errorCode = shouldIntercept ? WinRackErrorCode.SdkManagedByVfox : WinRackErrorCode.None;
        var message = shouldIntercept
            ? $"Runtime package '{normalizedName}' is managed via vfox ('{suggestedSdk}'). Use 'winrack sdk install {suggestedSdk}@<version>' or the SDKs page instead of Scoop install."
            : null;

        return new PackageDomainClassification(
            trimmed,
            bucketName,
            normalizedName,
            IsManagedRuntime: true,
            SuggestedVfoxSdk: suggestedSdk,
            ShouldIntercept: shouldIntercept,
            ErrorCode: errorCode,
            Message: message);
    }

    /// <summary>
    /// Validates whether <paramref name="packageSpec"/> is permitted for <paramref name="operation"/>,
    /// failing with <see cref="WinRackErrorCode.SdkManagedByVfox"/> when a runtime install is intercepted
    /// without <paramref name="allowManualOverride"/>.
    /// </summary>
    /// <param name="packageSpec">Scoop package name or <c>&lt;bucket&gt;/&lt;app&gt;</c> specifier.</param>
    /// <param name="operation">Scoop operation being requested.</param>
    /// <param name="allowManualOverride">When <see langword="true"/>, bypasses interactive UI install interception after explicit user confirmation.</param>
    /// <returns>Classification result or a structured policy failure.</returns>
    public static WinRackResult<PackageDomainClassification> ValidateOperation(
        string? packageSpec,
        ScoopPackageOperation operation,
        bool allowManualOverride = false)
    {
        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unsupported Scoop package operation.");
        }

        if (string.IsNullOrWhiteSpace(packageSpec))
        {
            return WinRackResult.Fail<PackageDomainClassification>(
                WinRackErrorCode.ValidationFailed,
                "Package specifier cannot be empty.");
        }

        var classification = Classify(packageSpec, operation);
        if (classification.ShouldIntercept)
        {
            if (allowManualOverride)
            {
                return WinRackResult.Ok(classification with
                {
                    ShouldIntercept = false,
                    ErrorCode = WinRackErrorCode.None,
                    Message = null,
                });
            }

            var parameters = new Dictionary<string, string>(2, StringComparer.Ordinal)
            {
                ["package"] = classification.NormalizedPackageName,
                ["suggestedSdk"] = classification.SuggestedVfoxSdk ?? string.Empty,
            };

            return WinRackResult.Fail<PackageDomainClassification>(
                WinRackErrorCode.SdkManagedByVfox,
                classification.Message,
                parameters);
        }

        return WinRackResult.Ok(classification);
    }

    /// <summary>
    /// Resolves the canonical <c>vfox</c> SDK name when <paramref name="commandOrPackage"/> matches a managed runtime stem
    /// (for example mapping <c>node</c> or <c>nodejs</c> to <c>nodejs</c>).
    /// </summary>
    /// <param name="commandOrPackage">Command stem or package name.</param>
    /// <returns>Canonical <c>vfox</c> SDK identifier if matched; otherwise <see langword="null"/>.</returns>
    public static string? TryResolveSuggestedVfoxSdk(string? commandOrPackage)
    {
        if (string.IsNullOrWhiteSpace(commandOrPackage))
        {
            return null;
        }

        var classification = Classify(commandOrPackage, ScoopPackageOperation.Install);
        return classification.SuggestedVfoxSdk;
    }

    private static (string? BucketName, string NormalizedName) SplitBucketAndPackage(string trimmedSpec)
    {
        if (string.IsNullOrEmpty(trimmedSpec))
        {
            return (null, string.Empty);
        }

        var slashIndex = trimmedSpec.LastIndexOf('/');
        if (slashIndex < 0)
        {
            return (null, trimmedSpec);
        }

        var bucketPart = trimmedSpec[..slashIndex].Trim();
        var packagePart = trimmedSpec[(slashIndex + 1)..].Trim();
        return (string.IsNullOrEmpty(bucketPart) ? null : bucketPart, packagePart);
    }

    [GeneratedRegex(
        @"^(java|openjdk|temurin|zulu|corretto|graalvm|nodejs|node|python|go|golang|flutter|maven|gradle|dotnet)([-0-9].*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex RuntimePackageRegex();
}
