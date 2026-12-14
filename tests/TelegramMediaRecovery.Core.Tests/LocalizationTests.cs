using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Reporting;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void ReportLocalizationKeepsPreviouslyCompiledEntryPoints()
    {
        Assert.NotNull(typeof(HtmlReportWriter).GetMethod(nameof(HtmlReportWriter.Write), [typeof(string), typeof(ExtractionReport)]));
        Assert.NotNull(typeof(HtmlReportWriter).GetMethod(nameof(HtmlReportWriter.Render), [typeof(ExtractionReport)]));
        Assert.NotNull(typeof(RecoveryReportWriter).GetMethod(nameof(RecoveryReportWriter.Write),
            [typeof(ExtractionReport), typeof(bool), typeof(bool), typeof(bool)]));
        Assert.NotNull(typeof(RecoverySession).GetMethod(nameof(RecoverySession.Export),
            [typeof(IEnumerable<RecoveryItem>), typeof(string), typeof(IProgress<RecoveryProgress>), typeof(CancellationToken)]));
    }

    [Fact]
    public void EverySkipReasonHasAConsoleLabel()
    {
        var english = GetCatalog("UiEnglish");
        var chinese = GetCatalog("UiSimplifiedChinese");
        foreach (var reason in Enum.GetValues<SkipReason>())
        {
            Assert.Contains("CliSkip" + reason, english.Keys);
            Assert.Contains("CliSkip" + reason, chinese.Keys);
        }
    }

    [Fact]
    public void InvalidSourceDiagnosticsCanBeRenderedInTheRequestedLanguage()
    {
        using var fixture = new RecoveryFixture();
        var file = Path.Combine(fixture.Root, "source-file.txt");
        File.WriteAllText(file, "A file cannot serve as a cache directory.");

        var error = Assert.Throws<ArgumentException>("source", () => new RecoverySession(file));

        Assert.Equal(UiText.SimplifiedChinese["SourcePathInvalid"], UiText.SimplifiedChinese.Describe(error));
    }

    [Fact]
    public void ChineseCatalogProvidesEachEnglishKeyAndItsFormatArguments()
    {
        var english = GetCatalog("UiEnglish");
        var chinese = GetCatalog("UiSimplifiedChinese");
        Assert.Equal(english.Keys.Order(), chinese.Keys.Order());

        foreach (var (key, value) in english)
        {
            Assert.False(string.IsNullOrWhiteSpace(chinese[key]), key);
            Assert.Equal(Arguments(value), Arguments(chinese[key]));
        }
    }

    private static Dictionary<string, string> GetCatalog(string name)
    {
        var resources = new ResourceManager($"{typeof(UiText).Namespace}.{name}", typeof(UiText).Assembly);
        return resources.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);
    }

    private static IEnumerable<string> Arguments(string text) => Regex.Matches(text, @"\{(\d+)")
        .Select(match => match.Groups[1].Value).Order();
}
