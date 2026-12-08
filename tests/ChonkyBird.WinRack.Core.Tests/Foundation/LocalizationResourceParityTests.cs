using System.Text.RegularExpressions;
using System.Xml.Linq;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Foundation;

public sealed partial class LocalizationResourceParityTests
{
    private static readonly string[] Languages = ["en-US", "zh-CN", "zh-TW"];

    private static readonly string[] ExpectedCheckupRuleTitleKeys =
    [
        "CheckupRule_Aria2_Title",
        "CheckupRule_CoreTools_Title",
        "CheckupRule_DeveloperMode_Title",
        "CheckupRule_DiskHealth_Title",
        "CheckupRule_ExtractTools_Title",
        "CheckupRule_ExtrasBucket_Title",
        "CheckupRule_LongPaths_Title",
        "CheckupRule_PowerShellVersion_Title",
    ];

    private static readonly string[] ExpectedPlaceholderDomains = ["AiCli", "Run", "Sdks"];
    private static readonly int[] ExpectedPlaceholderPhases = [2, 3, 4];

    [GeneratedRegex(@"x:Uid=""(?<uid>[A-Za-z0-9_]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex XamlUidRegex();

    [GeneratedRegex(@"(?:GetStringOrFallback|FormatOrFallback|GetString|Format)\s*\(\s*""(?<key>[A-Za-z0-9_]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex ResourceLookupRegex();

    [Fact]
    public void CoreStringsShouldMaintainIdenticalKeysAndCoverAllErrorCodes()
    {
        var repoRoot = FindRepositoryRoot();
        var localizationDir = Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.Core", "Foundation", "Localization");
        var keyMaps = Languages.ToDictionary(
            lang => lang,
            lang => LoadResourceEntries(Path.Combine(localizationDir, $"CoreStrings.{lang}.resx")),
            StringComparer.Ordinal);

        var baseline = keyMaps["en-US"];
        Assert.NotEmpty(baseline);

        foreach (var lang in Languages.Skip(1))
        {
            var current = keyMaps[lang];
            Assert.Equal(baseline.Keys.OrderBy(static k => k, StringComparer.Ordinal), current.Keys.OrderBy(static k => k, StringComparer.Ordinal));
            Assert.All(current, static pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"Empty CoreStrings value for '{pair.Key}'."));
        }

        foreach (var code in Enum.GetValues<WinRackErrorCode>())
        {
            var key = $"Error_{code}";
            Assert.True(baseline.ContainsKey(key), $"Missing CoreStrings key '{key}'.");
        }
    }

    [Fact]
    public void AppResourcesShouldMaintainTrilingualParityAndCoverViewsAndPresentationKeys()
    {
        var repoRoot = FindRepositoryRoot();
        var stringsRoot = Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.App", "Strings");
        var keyMaps = Languages.ToDictionary(
            lang => lang,
            lang => LoadResourceEntries(Path.Combine(stringsRoot, lang, "Resources.resw")),
            StringComparer.Ordinal);

        var baseline = keyMaps["en-US"];
        Assert.NotEmpty(baseline);

        foreach (var lang in Languages.Skip(1))
        {
            var current = keyMaps[lang];
            Assert.Equal(baseline.Keys.OrderBy(static k => k, StringComparer.Ordinal), current.Keys.OrderBy(static k => k, StringComparer.Ordinal));
            Assert.All(current, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"Empty Resources.resw value for '{pair.Key}' in '{lang}'."));
        }

        // Verify every x:Uid in WinUI XAML views has at least one matching dotted resource entry.
        var viewsRoot = Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.App", "Views");
        foreach (var xamlFile in Directory.EnumerateFiles(viewsRoot, "*.xaml", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(xamlFile);
            foreach (Match match in XamlUidRegex().Matches(content))
            {
                var uidPrefix = $"{match.Groups["uid"].Value}.";
                Assert.True(
                    baseline.Keys.Any(key => key.StartsWith(uidPrefix, StringComparison.Ordinal)),
                    $"Missing Resources.resw entries for x:Uid '{match.Groups["uid"].Value}' in '{Path.GetFileName(xamlFile)}'.");
            }
        }

        // Verify all literal resource lookup keys in Presentation and App exist in Resources.resw.
        string[] sourceDirs =
        [
            Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.Presentation"),
            Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.App"),
        ];

        foreach (var dir in sourceDirs)
        {
            foreach (var csFile in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (csFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    csFile.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var source = File.ReadAllText(csFile);
                foreach (Match match in ResourceLookupRegex().Matches(source))
                {
                    var resourceKey = match.Groups["key"].Value;
                    Assert.True(
                        baseline.ContainsKey(resourceKey),
                        $"Missing Resources.resw entry for '{resourceKey}' referenced in '{Path.GetFileName(csFile)}'.");
                }
            }
        }

        foreach (var ruleTitleKey in ExpectedCheckupRuleTitleKeys)
        {
            Assert.True(baseline.ContainsKey(ruleTitleKey), $"Missing Checkup rule title key '{ruleTitleKey}'.");
        }

        foreach (var domain in ExpectedPlaceholderDomains)
        {
            Assert.True(baseline.ContainsKey($"Placeholder_{domain}_Title"), $"Missing Placeholder_{domain}_Title key.");
            Assert.True(baseline.ContainsKey($"Placeholder_{domain}_Description"), $"Missing Placeholder_{domain}_Description key.");
        }

        foreach (var phaseNumber in ExpectedPlaceholderPhases)
        {
            Assert.True(baseline.ContainsKey($"Placeholder_Phase_{phaseNumber}"), $"Missing Placeholder_Phase_{phaseNumber} key.");
        }
    }

    private static Dictionary<string, string> LoadResourceEntries(string filePath)
    {
        Assert.True(File.Exists(filePath), $"Resource file not found: '{filePath}'.");
        var document = XDocument.Load(filePath);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var element in document.Root?.Elements("data") ?? [])
        {
            var name = element.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var value = element.Element("value")?.Value ?? string.Empty;
            entries[name] = value;
        }

        return entries;
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "src")) &&
                Directory.Exists(Path.Combine(current.FullName, "tests")) &&
                File.Exists(Path.Combine(current.FullName, "AGENTS.md")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the WinRack repository root from AppContext.BaseDirectory.");
    }
}
