using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TelegramMediaRecovery.Core.Extraction;

namespace TelegramMediaRecovery.Core.Reporting;

/// <summary>
/// Writes <c>manifest.json</c>: the same information as the CSV, but as one JSON
/// object so it can be diffed between runs and consumed by scripts.
/// </summary>
public static class JsonManifestWriter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Serialises the report and writes it.</summary>
    public static void WriteJson(string path, ExtractionReport report) =>
        StagedFile.Replace(path, output => WriteJson(output, report));

    internal static void WriteJson(Stream output, ExtractionReport report) =>
        JsonSerializer.Serialize(output, BuildManifest(report), Options);

    private static Manifest BuildManifest(ExtractionReport report)
    {
        var runCounts = report.RunCounts;
        return new Manifest
        {
            Tool = "TelegramMediaRecovery",
            GeneratedAt = DateTimeOffset.Now,
            TdataOutput = report.OutputDirectory,
            DurationSeconds = Math.Round(report.Duration.TotalSeconds, 3),
            SourceWarnings = report.SourceWarnings,
            Summary = new ManifestSummary
            {
                Databases = runCounts.Databases,
                BinlogEntries = runCounts.BinlogEntries,
                SelectedItems = runCounts.SelectedItems,
                FilesWritten = report.Counters.FilesWritten,
                BytesWritten = report.Counters.BytesWritten,
                DuplicatesSkipped = report.Counters.Duplicates,
                OrphanCandidates = report.Counters.OrphanCandidates,
                Skipped = report.Counters.SkippedTotal,
                SkippedByReason = report.Counters.Skipped.ToDictionary(
                    static p => p.Key.ToString(),
                    static p => p.Value),
            },
            // Project rows as the serializer consumes them. Large runs already retain the original report.
            Databases = report.Databases.Select(static d => new ManifestDatabase
            {
                Account = d.Account,
                Database = d.Database,
                Version = d.Version,
                TrackEstimatedTime = d.TrackEstimatedTime,
                RecordsRead = d.RecordsRead,
                LiveEntries = d.LiveEntries,
                OlderVersionEntries = d.OlderVersionEntries,
                OrphanFilesRecovered = d.OrphanFilesRecovered,
                Warnings = d.Warnings,
            }),
            Files = report.Items.Select(static i => new ManifestFile
            {
                Account = i.Account,
                Database = i.Database,
                Source = i.Source,
                Key = i.Key.ToString(),
                Place = i.Place,
                Version = i.Version,
                StoredSize = i.StoredSize,
                Size = i.Size,
                Coverage = i.Coverage,
                Kind = i.Format.Kind.ToString(),
                Extension = i.Format.Extension,
                MimeType = i.Format.MimeType,
                CacheUsage = i.CacheUsage.ToString(),
                Sha256 = i.Sha256,
                Fragments = i.FragmentCount,
                Partial = i.IsPartial,
                OriginalLengthUnknown = i.OriginalLengthUnknown,
                MinimumExpectedSize = i.MinimumExpectedSize,
                TailLayoutUncertain = i.TailLayoutUncertain,
                InspectionLimited = i.CoverageEvidence?.InspectionLimited,
                CachedRanges = i.CoverageEvidence?.CachedRanges,
                MissingRanges = i.CoverageEvidence?.MissingRanges,
                UnverifiedRanges = i.CoverageEvidence?.UnverifiedRanges,
                Date = i.CacheDate?.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                Output = i.RelativePath,
            }),
            Skipped = report.Skipped.Select(static i => new ManifestSkip
            {
                Reason = i.Reason.ToString(),
                Account = i.Account,
                Database = i.Database,
                Key = i.Key.ToString(),
                Place = i.Place,
                Size = i.HasKnownSize ? i.Size : null,
                Detail = i.Detail,
                Coverage = i.CoverageEvidence?.Coverage,
                OriginalLengthUnknown = i.CoverageEvidence?.OriginalLengthUnknown,
                MinimumExpectedSize = i.CoverageEvidence?.MinimumExpectedSize,
                TailLayoutUncertain = i.CoverageEvidence?.TailLayoutUncertain,
                InspectionLimited = i.CoverageEvidence?.InspectionLimited,
                CachedRanges = i.CoverageEvidence?.CachedRanges,
                MissingRanges = i.CoverageEvidence?.MissingRanges,
                UnverifiedRanges = i.CoverageEvidence?.UnverifiedRanges,
            }),
        };
    }

    /// <summary>Reads back the SHA-256 column of a CSV manifest, for resuming.</summary>
    public static IReadOnlyList<string> ReadHashes(string csvPath) => CsvManifestReader.ReadHashes(csvPath);

    /// <summary>Splits one CSV line, honouring double-quoted fields.</summary>
    public static List<string> SplitCsvLine(string line) => CsvManifestReader.SplitLine(line);

    private sealed class Manifest
    {
        public required string Tool { get; init; }

        public DateTimeOffset GeneratedAt { get; init; }

        public required string TdataOutput { get; init; }

        public double DurationSeconds { get; init; }

        public required IReadOnlyList<string> SourceWarnings { get; init; }

        public required ManifestSummary Summary { get; init; }

        public required IEnumerable<ManifestDatabase> Databases { get; init; }

        public required IEnumerable<ManifestFile> Files { get; init; }

        public required IEnumerable<ManifestSkip> Skipped { get; init; }
    }

    private sealed class ManifestSummary
    {
        public int Databases { get; init; }

        public long? BinlogEntries { get; init; }

        public int? SelectedItems { get; init; }

        public long FilesWritten { get; init; }

        public long BytesWritten { get; init; }

        public long DuplicatesSkipped { get; init; }

        public long OrphanCandidates { get; init; }

        public long Skipped { get; init; }

        public required IReadOnlyDictionary<string, long> SkippedByReason { get; init; }
    }

    private sealed class ManifestDatabase
    {
        public required string Account { get; init; }

        public required string Database { get; init; }

        public int Version { get; init; }

        public bool TrackEstimatedTime { get; init; }

        public int RecordsRead { get; init; }

        public int LiveEntries { get; init; }

        public int OlderVersionEntries { get; init; }

        public int OrphanFilesRecovered { get; init; }

        public required IReadOnlyList<string> Warnings { get; init; }
    }

    private sealed class ManifestFile
    {
        public required string Account { get; init; }

        public required string Database { get; init; }

        public required string Source { get; init; }

        public required string Key { get; init; }

        public required string Place { get; init; }

        public int Version { get; init; }

        public int StoredSize { get; init; }

        public long Size { get; init; }

        public double Coverage { get; init; }

        public required string Kind { get; init; }

        public required string Extension { get; init; }

        public required string MimeType { get; init; }
        public required string CacheUsage { get; init; }

        public string? Sha256 { get; init; }

        public int Fragments { get; init; }

        public bool Partial { get; init; }

        public bool OriginalLengthUnknown { get; init; }
        public long MinimumExpectedSize { get; init; }
        public bool TailLayoutUncertain { get; init; }
        public bool? InspectionLimited { get; init; }
        public IReadOnlyList<RecoveryByteRange>? CachedRanges { get; init; }
        public IReadOnlyList<RecoveryByteRange>? MissingRanges { get; init; }
        public IReadOnlyList<RecoveryByteRange>? UnverifiedRanges { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public required string? Date { get; init; }

        public required string Output { get; init; }
    }

    private sealed class ManifestSkip
    {
        public required string Reason { get; init; }
        public required string Account { get; init; }
        public required string Database { get; init; }
        public required string Key { get; init; }
        public required string Place { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public long? Size { get; init; }

        public string? Detail { get; init; }
        public double? Coverage { get; init; }
        public bool? OriginalLengthUnknown { get; init; }
        public long? MinimumExpectedSize { get; init; }
        public bool? TailLayoutUncertain { get; init; }
        public bool? InspectionLimited { get; init; }
        public IReadOnlyList<RecoveryByteRange>? CachedRanges { get; init; }
        public IReadOnlyList<RecoveryByteRange>? MissingRanges { get; init; }
        public IReadOnlyList<RecoveryByteRange>? UnverifiedRanges { get; init; }
    }
}
