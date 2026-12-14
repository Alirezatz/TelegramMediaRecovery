using System.Collections;
using TelegramMediaRecovery.Core.Reporting;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class ReportPublicationTests
{
    [Fact]
    public void CancellationDuringReportPublicationKeepsTheCompletedReports()
    {
        using var fixture = new RecoveryFixture();
        using var cancellation = new CancellationTokenSource();
        var bitmap = RecoveryFixture.Bitmap(41);
        fixture.Add("cache", new CacheKey(1, 2), bitmap);
        const int skippedCount = 3;
        for (var i = 0; i < skippedCount; i++) { fixture.Add("cache", new CacheKey(2, (ulong)i + 1), [(byte)i]); }
        fixture.Commit();
        var saved = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumSize = 2, WriteManifest = false })
            .RunWithPasscode(fixture.Source, "");
        Assert.Equal(skippedCount, saved.Skipped.Count);
        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            WriteJsonManifest = true,
            CancellationToken = cancellation.Token,
        });
        // Cancel synchronously between skipped rows, without racing a filesystem notification.
        var report = new ExtractionReport
        {
            OutputDirectory = saved.OutputDirectory,
            Items = saved.Items,
            Databases = saved.Databases,
            Counters = saved.Counters,
            Skipped = new Rows<SkippedItem>(skippedCount, index =>
            {
                if (index == 1) { cancellation.Cancel(); }
                return saved.Skipped[index];
            }),
        };
        var stopped = Assert.Throws<ExtractionCancelledException>(() => engine.Publish(report));
        Assert.Same(report, stopped.Report);
        Assert.Equal(cancellation.Token, stopped.CancellationToken);
        Assert.True(report.Cancelled);
        Assert.Equal(bitmap, File.ReadAllBytes(Assert.Single(report.Items).OutputPath!));
        Assert.Empty(report.ReportFailures);
        Assert.Equal(2, File.ReadLines(Path.Combine(fixture.Output, "manifest.csv")).Count());
        Assert.Equal(skippedCount + 1, File.ReadLines(Path.Combine(fixture.Output, "skipped.csv")).Count());
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Output, "manifest.json")));
        Assert.Equal(skippedCount, json.RootElement.GetProperty("Skipped").GetArrayLength());
    }

    [Fact]
    public void StandaloneWriterSupportsLongReportNames()
    {
        using var fixture = new RecoveryFixture();
        var path = Path.Combine(fixture.Root, new string('m', 233) + ".csv");
        CsvManifestWriter.WriteCsv(path, Report());
        Assert.NotEmpty(File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(fixture.Root)));
    }

    [Fact]
    public void GalleryCountsAllRowsButOnlyBuffersDisplayedPreviews()
    {
        var complete = Item(1);
        var partial = Item(0.5);
        var small = Report(new Rows<ExtractedItem>(401, _ => complete));
        var large = Report(new Rows<ExtractedItem>(100_000, index => index == 99_999 ? partial : complete));
        HtmlReportWriter.Render(small);
        long before = GC.GetAllocatedBytesForCurrentThread();
        HtmlReportWriter.Render(small);
        long middle = GC.GetAllocatedBytesForCurrentThread();
        var html = HtmlReportWriter.Render(large);
        long overhead = GC.GetAllocatedBytesForCurrentThread() - middle - (middle - before);

        Assert.Contains("Showing the first 400 of 100,000 files in this group.", html);
        Assert.Contains("Files with gaps</dt><dd>1</dd>", html);
        Assert.Equal(400, System.Text.RegularExpressions.Regex.Count(html, "<figure>"));
        Assert.True(overhead < 512 * 1024, $"Gallery allocated {overhead:N0} extra bytes for undisplayed rows.");
    }

    [Theory]
    [InlineData("manifest.csv")]
    [InlineData("skipped.csv")]
    [InlineData("manifest.json")]
    [InlineData("index.html")]
    public void FailedStandaloneWriterPreservesTheLastCompleteReport(string name)
    {
        using var fixture = new RecoveryFixture();
        var path = Path.Combine(fixture.Root, name);
        const string previous = "last complete report";
        File.WriteAllText(path, previous);
        Action write = name switch
        {
            "manifest.csv" => () => CsvManifestWriter.WriteCsv(path, Report(items: new Rows<ExtractedItem>(2, Row))),
            "skipped.csv" => () => CsvManifestWriter.WriteSkippedCsv(path, Report(skips: new Rows<SkippedItem>(2, Skip))),
            "manifest.json" => () => JsonManifestWriter.WriteJson(path, Report(items: [Item(double.NaN)])),
            "index.html" => () => HtmlReportWriter.Write(path, Report(items: new Rows<ExtractedItem>(2, Row))),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        if (name == "manifest.json") { Assert.Throws<ArgumentException>(write); }
        else { Assert.Throws<IOException>(write); }
        Assert.Equal(previous, File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(fixture.Root)));

        static ExtractedItem Row(int index) => index == 0 ? Item(1) : throw new IOException("row unavailable");
        static SkippedItem Skip(int index) => index == 0 ? Skipped : throw new IOException("row unavailable");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JsonPublicationBeginsBeforeAllRowsAreProjected(bool skips)
    {
        using var output = new MemoryStream();
        const int count = 4096;
        var item = Item(1);
        var report = skips
            ? Report(skips: new Rows<SkippedItem>(count, index => { CheckProgress(index); return Skipped; }))
            : Report(items: new Rows<ExtractedItem>(count, index => { CheckProgress(index); return item; }));

        JsonManifestWriter.WriteJson(output, report);
        output.Position = 0;
        using var document = System.Text.Json.JsonDocument.Parse(output);
        Assert.Equal(count, document.RootElement.GetProperty(skips ? "Skipped" : "Files").GetArrayLength());

        void CheckProgress(int index)
        {
            if (index == count - 1) { Assert.True(output.Length > 0, "The entire manifest was buffered before the first write."); }
        }
    }

    private static ExtractionReport Report(IReadOnlyList<ExtractedItem>? items = null, IReadOnlyList<SkippedItem>? skips = null) =>
        new() { OutputDirectory = ".", Items = items ?? [], Skipped = skips ?? [], Counters = new(), Databases = [] };

    private static ExtractedItem Item(double coverage) => new()
    {
        Account = "user_data",
        Database = "cache",
        Source = "binlog",
        Key = new CacheKey(1, 2),
        Place = "01/020304050607",
        Format = MediaFormat.Binary,
        Coverage = coverage,
        IsPartial = coverage < 1,
    };

    private static readonly SkippedItem Skipped = new(SkipReason.PlaceFileMissing, "user_data", "cache", new CacheKey(1, 2), "01/020304050607", 128);

    private sealed class Rows<T>(int count, Func<int, T> read) : IReadOnlyList<T>
    {
        public int Count { get; } = count;
        public T this[int index] => read(index);
        public IEnumerator<T> GetEnumerator() => Enumerable.Range(0, Count).Select(read).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
