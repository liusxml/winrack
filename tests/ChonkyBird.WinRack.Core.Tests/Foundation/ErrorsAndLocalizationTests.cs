using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Foundation;

public sealed class ErrorsAndLocalizationTests
{
    [Fact]
    public void WinRackResultUnionSupportsImplicitConversionAndExhaustiveSwitch()
    {
        WinRackResult ok = WinRackResult.Ok();
        WinRackResult fail = WinRackResult.Fail(WinRackErrorCode.LockBusy, "held by pid 42");

        Assert.True(ok.IsSuccess);
        Assert.False(ok.IsFailure);
        Assert.False(ok.TryGetFailure(out _));

        Assert.False(fail.IsSuccess);
        Assert.True(fail.IsFailure);
        Assert.True(fail.TryGetFailure(out var parsedFailure));
        Assert.Equal(WinRackErrorCode.LockBusy, parsedFailure.Code);
        Assert.Equal("held by pid 42", parsedFailure.Detail);

        var okMessage = ok switch
        {
            WinRackSuccess => "ok",
            WinRackFailure f => f.Code.ToCodeString(),
        };
        var failMessage = fail switch
        {
            WinRackSuccess => "ok",
            WinRackFailure f => f.Code.ToCodeString(),
        };

        Assert.Equal("ok", okMessage);
        Assert.Equal("LOCK_BUSY", failMessage);
    }

    [Fact]
    public void WinRackResultGenericUnionSupportsPayloadAndFailureCases()
    {
        WinRackResult<int> success = 42;
        WinRackResult<int> failure = WinRackResult.Fail<int>(
            WinRackErrorCode.InvalidArguments,
            "missing flag",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["flag"] = "--alias" });

        Assert.True(success.IsSuccess);
        Assert.False(success.IsFailure);
        Assert.True(success.TryGetSuccess(out var payload));
        Assert.Equal(42, payload);
        Assert.False(success.TryGetFailure(out _));

        Assert.False(failure.IsSuccess);
        Assert.True(failure.IsFailure);
        Assert.False(failure.TryGetSuccess(out _));
        Assert.True(failure.TryGetFailure(out var failureInfo));
        Assert.Equal(WinRackErrorCode.InvalidArguments, failureInfo.Code);
        Assert.Equal("--alias", failureInfo.Parameters?["flag"]);

        var rendered = success switch
        {
            int number => number.ToString(CultureInfo.InvariantCulture),
            WinRackFailure error => error.Code.ToCodeString(),
        };
        Assert.Equal("42", rendered);

        var nullableStringOk = WinRackResult.Ok<string?>(null);
        Assert.True(nullableStringOk.IsSuccess);
        Assert.False(nullableStringOk.IsFailure);
        Assert.False(nullableStringOk.HasValue);
        Assert.True(nullableStringOk.TryGetSuccess(out var nullStr));
        Assert.Null(nullStr);
        Assert.True(nullableStringOk is null);
        Assert.False(nullableStringOk is string);

        var nullableIntOk = WinRackResult.Ok<int?>(null);
        Assert.True(nullableIntOk.IsSuccess);
        Assert.False(nullableIntOk.IsFailure);
        Assert.True(nullableIntOk.TryGetSuccess(out var nullInt));
        Assert.Null(nullInt);
        Assert.True(nullableIntOk is null);
        Assert.False(nullableIntOk is int);

        var failureAsPayload = WinRackResult.Ok<object>(new WinRackFailure(WinRackErrorCode.GeneralError, "payload"));
        Assert.True(failureAsPayload.IsSuccess);
        Assert.False(failureAsPayload.IsFailure);
        Assert.True(failureAsPayload.HasValue);
        Assert.False(failureAsPayload.TryGetFailure(out _));
        Assert.True(failureAsPayload.TryGetSuccess(out var rawPayload) && rawPayload is WinRackFailure);
        Assert.False(failureAsPayload is WinRackFailure);
        Assert.True(failureAsPayload is object payloadObj && payloadObj is WinRackFailure);

        WinRackResult<string> defaultResult = default;
        Assert.False(defaultResult.IsSuccess);
        Assert.False(defaultResult.IsFailure);
        Assert.False(defaultResult.TryGetSuccess(out _));
        Assert.False(defaultResult.TryGetFailure(out _));
        Assert.True(defaultResult is null);
        Assert.False(defaultResult is string);
        Assert.False(defaultResult is WinRackFailure);
        Assert.NotEqual(nullableStringOk, WinRackResult.Ok<string?>("value"));
        Assert.Equal(WinRackResult.Ok(42), success);
    }

    [Fact]
    public void WinRackErrorCodeSerializesAndDeserializesAsUpperSnakeCase()
    {
        foreach (var code in Enum.GetValues<WinRackErrorCode>())
        {
            var json = JsonSerializer.Serialize(code, FoundationJsonContext.Default.WinRackErrorCode);
            Assert.Equal($"\"{code.ToCodeString()}\"", json);

            var deserialized = JsonSerializer.Deserialize(json, FoundationJsonContext.Default.WinRackErrorCode);
            Assert.Equal(code, deserialized);
        }
    }

    [Fact]
    public void CoreStringsResxFilesHaveIdenticalKeysAndCoverAllErrorCodes()
    {
        var repoRoot = FindRepositoryRoot();
        var localizationDir = Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.Core", "Foundation", "Localization");

        var enKeys = ReadResxKeys(Path.Combine(localizationDir, "CoreStrings.en-US.resx"));
        var zhCnKeys = ReadResxKeys(Path.Combine(localizationDir, "CoreStrings.zh-CN.resx"));
        var zhTwKeys = ReadResxKeys(Path.Combine(localizationDir, "CoreStrings.zh-TW.resx"));

        Assert.Equal(enKeys, zhCnKeys);
        Assert.Equal(enKeys, zhTwKeys);

        foreach (var code in Enum.GetValues<WinRackErrorCode>())
        {
            var key = CoreErrorMessageProvider.GetErrorResourceKey(code);
            Assert.Contains(key, enKeys);
        }
    }

    [Fact]
    public void CoreErrorMessageProviderReturnsLocalizedMessagesForAllThreeCulturesAndFallsBackToEnglish()
    {
        var en = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.LockBusy, CultureInfo.GetCultureInfo("en-US"));
        var zhCn = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.LockBusy, CultureInfo.GetCultureInfo("zh-CN"));
        var zhTw = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.LockBusy, CultureInfo.GetCultureInfo("zh-TW"));
        var fallback = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.LockBusy, CultureInfo.GetCultureInfo("fr-FR"));

        Assert.NotEqual(en, zhCn);
        Assert.NotEqual(zhCn, zhTw);
        Assert.Equal(en, fallback);

        var formattedFailure = CoreErrorMessageProvider.FormatFailure(
            new WinRackFailure(WinRackErrorCode.ValidationFailed, "alias too long"),
            CultureInfo.GetCultureInfo("en-US"));
        Assert.Contains("alias too long", formattedFailure, StringComparison.Ordinal);

        var formattedWithoutDetail = CoreErrorMessageProvider.FormatFailure(
            new WinRackFailure(WinRackErrorCode.ValidationFailed),
            CultureInfo.GetCultureInfo("en-US"));
        Assert.Equal(
            CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.ValidationFailed, CultureInfo.GetCultureInfo("en-US")),
            formattedWithoutDetail);

        var formattedCli = CoreErrorMessageProvider.Format("CliUnknownCommand", CultureInfo.GetCultureInfo("zh-CN"), "bogus");
        Assert.Contains("bogus", formattedCli, StringComparison.Ordinal);
        Assert.Equal(
            CoreErrorMessageProvider.GetString("CliEnvCheckTitle", CultureInfo.GetCultureInfo("en-US")),
            CoreErrorMessageProvider.Format("CliEnvCheckTitle", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("MissingKey_Fallback", CoreErrorMessageProvider.GetString("MissingKey_Fallback", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("Error_GeneralError", CoreErrorMessageProvider.GetErrorResourceKey((WinRackErrorCode)999));
    }

    [Fact]
    public void WinRackLanguageResolvesSystemCulturesAndParsesTagsCorrectly()
    {
        Assert.Equal("zh-CN", WinRackLanguage.System.ResolveCulture(CultureInfo.GetCultureInfo("zh-CN")).Name);
        Assert.Equal("zh-CN", WinRackLanguage.System.ResolveCulture(CultureInfo.GetCultureInfo("zh-SG")).Name);
        Assert.Equal("zh-TW", WinRackLanguage.System.ResolveCulture(CultureInfo.GetCultureInfo("zh-TW")).Name);
        Assert.Equal("zh-TW", WinRackLanguage.System.ResolveCulture(CultureInfo.GetCultureInfo("zh-HK")).Name);
        Assert.Equal("zh-TW", WinRackLanguage.System.ResolveCulture(CultureInfo.GetCultureInfo("zh-MO")).Name);
        Assert.Equal("zh-TW", WinRackLanguage.System.ResolveCulture(CultureInfo.GetCultureInfo("zh-Hant")).Name);
        Assert.Equal("en-US", WinRackLanguage.System.ResolveCulture(CultureInfo.GetCultureInfo("ja-JP")).Name);
        Assert.Equal("zh-CN", WinRackLanguage.ZhCn.ResolveCulture().Name);
        Assert.Equal("en-US", WinRackLanguage.EnUs.ResolveCulture().Name);
        Assert.Equal("zh-TW", WinRackLanguage.ZhTw.ResolveCulture(CultureInfo.GetCultureInfo("en-US")).Name);

        Assert.Equal("system", WinRackLanguage.System.ToLanguageTag());
        Assert.Equal("zh-CN", WinRackLanguage.ZhCn.ToLanguageTag());
        Assert.Equal("en-US", WinRackLanguage.EnUs.ToLanguageTag());
        Assert.Equal("zh-TW", WinRackLanguage.ZhTw.ToLanguageTag());

        Assert.True(WinRackLanguageExtensions.TryParse("system", out var sysLang) && sysLang == WinRackLanguage.System);
        Assert.True(WinRackLanguageExtensions.TryParse("ZH-cn", out var parsed) && parsed == WinRackLanguage.ZhCn);
        Assert.True(WinRackLanguageExtensions.TryParse("en-us", out var enLang) && enLang == WinRackLanguage.EnUs);
        Assert.True(WinRackLanguageExtensions.TryParse("zh-tw", out var twLang) && twLang == WinRackLanguage.ZhTw);
        Assert.False(WinRackLanguageExtensions.TryParse("de-DE", out _));

        foreach (var lang in Enum.GetValues<WinRackLanguage>())
        {
            var json = JsonSerializer.Serialize(lang, FoundationJsonContext.Default.WinRackLanguage);
            var roundTripped = JsonSerializer.Deserialize(json, FoundationJsonContext.Default.WinRackLanguage);
            Assert.Equal(lang, roundTripped);
        }

        foreach (var domain in Enum.GetValues<LockDomain>())
        {
            var json = JsonSerializer.Serialize(domain, FoundationJsonContext.Default.LockDomain);
            var roundTripped = JsonSerializer.Deserialize(json, FoundationJsonContext.Default.LockDomain);
            Assert.Equal(domain, roundTripped);
            Assert.False(string.IsNullOrWhiteSpace(domain.ToFileToken()));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ((LockDomain)99).ToFileToken());
        var defaultProvider = new WinRackPathProvider();
        Assert.False(string.IsNullOrWhiteSpace(defaultProvider.DataRoot));

        var systemResolved = WinRackLanguage.System.ResolveCulture();
        Assert.True(systemResolved.Name is "en-US" or "zh-CN" or "zh-TW");
    }

    [Fact]
    public void WinRackPathProviderIgnoresWinRackHomeUnlessAllowCustomHomeIsOne()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var provider = sandbox.CreatePathProvider(allowCustomHome: false);

        Assert.False(provider.IsCustomHomeActive);
        Assert.False(provider.IsPortableMode);
        Assert.Equal(Path.Combine(sandbox.UserProfileDirectory, ".winrack"), provider.DataRoot);
        Assert.NotEqual(sandbox.CustomHomeDirectory, provider.DataRoot);
    }

    [Fact]
    public void WinRackPathProviderUsesCustomHomeWhenAllowCustomHomeIsOne()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var provider = sandbox.CreatePathProvider(allowCustomHome: true);

        Assert.True(provider.IsCustomHomeActive);
        Assert.False(provider.IsPortableMode);
        Assert.Equal(sandbox.CustomHomeDirectory, provider.DataRoot);
        Assert.Equal(Path.Combine(sandbox.CustomHomeDirectory, "settings.json"), provider.SettingsFilePath);
        Assert.Equal(Path.Combine(sandbox.CustomHomeDirectory, "locks", "scoop.lock"), provider.GetLockFilePath(LockDomain.Scoop));
        Assert.Equal(Path.Combine(sandbox.CustomHomeDirectory, "cache", "scoop-catalog.idx"), provider.CatalogIndexFilePath);
    }

    [Fact]
    public void WinRackPathProviderDetectsPortableMarkerAndExistingDataDirectory()
    {
        using var markerSandbox = new IsolatedWinRackSandbox();
        var markerProvider = markerSandbox.CreatePathProvider(allowCustomHome: false, createPortableMarker: true);

        Assert.True(markerProvider.IsPortableMode);
        Assert.Equal(Path.Combine(markerSandbox.AppDirectory, "data"), markerProvider.DataRoot);

        using var dataDirSandbox = new IsolatedWinRackSandbox();
        var dataDirProvider = dataDirSandbox.CreatePathProvider(allowCustomHome: false, createDataDirectory: true);

        Assert.True(dataDirProvider.IsPortableMode);
        Assert.Equal(Path.Combine(dataDirSandbox.AppDirectory, "data"), dataDirProvider.DataRoot);
    }

    [Fact]
    public void WinRackPathProviderDefaultsToUserProfileWinRackAndCreatesSubdirectories()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var provider = sandbox.CreatePathProvider(allowCustomHome: false);
        var ensureResult = provider.EnsureDirectoriesExist();

        Assert.True(ensureResult.IsSuccess);
        Assert.True(Directory.Exists(provider.DataRoot));
        Assert.True(Directory.Exists(provider.LocksDirectory));
        Assert.True(Directory.Exists(provider.SnapshotsDirectory));
        Assert.True(Directory.Exists(provider.CacheDirectory));
        Assert.True(Directory.Exists(provider.LogsDirectory));
        Assert.True(Directory.Exists(provider.AuditDirectory));
        Assert.True(Directory.Exists(provider.RunDirectory));
        Assert.EndsWith("shortcuts.json", provider.ShortcutsFilePath, StringComparison.Ordinal);

        using var blockedSandbox = new IsolatedWinRackSandbox();
        var blockedProvider = blockedSandbox.CreatePathProvider(allowCustomHome: true);
        Directory.CreateDirectory(blockedProvider.DataRoot);
        File.WriteAllText(blockedProvider.LocksDirectory, "file-blocking-locks-directory");

        var blockedResult = blockedProvider.EnsureDirectoriesExist();
        Assert.True(blockedResult.TryGetFailure(out var failure));
        Assert.Equal(WinRackErrorCode.GeneralError, failure.Code);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "WinRack.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate WinRack.slnx above test binary directory.");
    }

    private static HashSet<string> ReadResxKeys(string resxPath)
    {
        var doc = XDocument.Load(resxPath);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in doc.Root?.Elements("data") ?? [])
        {
            var name = element.Attribute("name")?.Value;
            var value = element.Element("value")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.False(string.IsNullOrWhiteSpace(value));
            Assert.True(keys.Add(name), $"Duplicate key '{name}' in {resxPath}");
        }

        return keys;
    }
}
