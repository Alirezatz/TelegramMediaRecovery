using System.Globalization;
using System.Text;
using TelegramMediaRecovery.Core.Extraction;

namespace TelegramMediaRecovery.Core.Reporting;

/// <summary>
/// Writes <c>manifest.csv</c>: one row per recovered file, with everything needed
/// to trace it back to the exact cache entry it came from.
/// </summary>
/// <seealso cref="Header"/>
public static class CsvManifestWriter
{
    /// <summary>Header row of the CSV file.</summary>
    public static string Header { get; } = string.Join(
        ',',
        "account",
        "database",
        "source",
        "key_high",
        "key_low",
        "place",
        "version",
        "stored_size",
        "size",
        "coverage",
        "kind",
        "extension",
        "mime",
        "sha256",
        "fragments",
        "partial",
        "date",
        "output",
        "cache_usage",
        "original_length_unknown",
        "minimum_expected_size",
        "tail_layout_uncertain",
        "inspection_limited",
        "cached_ranges",
        "missing_ranges",
        "unverified_ranges");

    /// <summary>Formats one item as a CSV row.</summary>
    public static string ToCsvRow(ExtractedItem item)
    {
        var evidence = item.CoverageEvidence;
        return string.Join(
            ',',
            Quote(item.Account),
            Quote(item.Database),
            Quote(item.Source),
            item.Key.High.ToString("x16", CultureInfo.InvariantCulture),
            item.Key.Low.ToString("x16", CultureInfo.InvariantCulture),
            Quote(item.Place),
            item.Version.ToString(CultureInfo.InvariantCulture),
            item.StoredSize.ToString(CultureInfo.InvariantCulture),
            item.Size.ToString(CultureInfo.InvariantCulture),
            item.Coverage.ToString("R", CultureInfo.InvariantCulture),
            Quote(item.Format.Kind.ToString()),
            Quote(item.Format.Extension),
            Quote(item.Format.MimeType),
            Quote(item.Sha256 ?? string.Empty),
            item.FragmentCount.ToString(CultureInfo.InvariantCulture),
            item.IsPartial ? "1" : "0",
            Quote(item.CacheDate?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) ?? string.Empty),
            Quote(item.RelativePath),
            Quote(item.CacheUsage.ToString()),
            item.OriginalLengthUnknown ? "1" : "0",
            item.MinimumExpectedSize.ToString(CultureInfo.InvariantCulture),
            item.TailLayoutUncertain ? "1" : "0",
            FormatFlag(evidence?.InspectionLimited),
            FormatRanges(evidence?.CachedRanges),
            FormatRanges(evidence?.MissingRanges),
            FormatRanges(evidence?.UnverifiedRanges));
    }

    /// <summary>Writes the manifest.</summary>
    public static void WriteCsv(string path, ExtractionReport report) =>
        StagedFile.Replace(path, output => WriteCsv(output, report));

    internal static void WriteCsv(Stream output, ExtractionReport report)
    {
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
        writer.WriteLine(Header);
        foreach (var item in report.Items)
        {
            writer.WriteLine(ToCsvRow(item));
        }
    }

    /// <summary>Writes the skips to a second CSV, for "why is my photo missing?" debugging.</summary>
    public static void WriteSkippedCsv(string path, ExtractionReport report) =>
        StagedFile.Replace(path, output => WriteSkippedCsv(output, report));

    internal static void WriteSkippedCsv(Stream output, ExtractionReport report)
    {
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
        writer.WriteLine("reason,account,database,key,place,size,detail,coverage,original_length_unknown,minimum_expected_size,"
            + "tail_layout_uncertain,inspection_limited,cached_ranges,missing_ranges,unverified_ranges");
        foreach (var item in report.Skipped)
        {
            var evidence = item.CoverageEvidence;
            writer.WriteLine(string.Join(
                ',',
                Quote(item.Reason.ToString()),
                Quote(item.Account),
                Quote(item.Database),
                Quote(item.Key.ToString()),
                Quote(item.Place),
                item.HasKnownSize ? item.Size.ToString(CultureInfo.InvariantCulture) : string.Empty,
                Quote(item.Detail ?? string.Empty),
                evidence?.Coverage.ToString("R", CultureInfo.InvariantCulture),
                FormatFlag(evidence?.OriginalLengthUnknown),
                evidence?.MinimumExpectedSize.ToString(CultureInfo.InvariantCulture),
                FormatFlag(evidence?.TailLayoutUncertain),
                FormatFlag(evidence?.InspectionLimited),
                FormatRanges(evidence?.CachedRanges),
                FormatRanges(evidence?.MissingRanges),
                FormatRanges(evidence?.UnverifiedRanges)));
        }
    }

    private static string FormatRanges(IReadOnlyList<RecoveryByteRange>? ranges) => ranges switch
    {
        null => string.Empty,
        { Count: 0 } => "[]",
        _ => string.Join('|', ranges.Select(static range => string.Create(CultureInfo.InvariantCulture, $"{range.Offset}:{range.Length}"))),
    };

    private static string FormatFlag(bool? value) => value switch
    {
        true => "1",
        false => "0",
        _ => string.Empty,
    };

    private static string Quote(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) < 0 ? value : '"' + value.Replace("\"", "\"\"") + '"';
}
