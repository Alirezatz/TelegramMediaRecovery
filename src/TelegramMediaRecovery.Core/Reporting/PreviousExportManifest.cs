using System.Globalization;
using System.Text.Json;
using TelegramMediaRecovery.Core.Extraction;

namespace TelegramMediaRecovery.Core.Reporting;

internal static class PreviousExportManifest
{
    internal readonly record struct FileEntry(string Path, string? Digest, long? Size, RecoveryEvidence? Evidence);

    public static IEnumerable<FileEntry> ReadCsv(string directory, CancellationToken token, Action<string>? damaged = null)
    {
        var csv = Path.Combine(directory, "manifest.csv");
        if (!IsRegularFile(csv)) { yield break; }
        using var input = File.OpenText(csv);
        var reader = new CsvManifestReader(input, token);
        var outputColumn = reader.Column("output");
        if (outputColumn < 0) { yield break; }
        var hashColumn = reader.Column("sha256");
        var sizeColumn = reader.Column("size");
        var minimumColumn = reader.Column("minimum_expected_size");
        var rangesColumn = reader.Column("cached_ranges");
        var partialColumn = reader.Column("partial");
        var coverageColumn = reader.Column("coverage");
        var originalLengthColumn = reader.Column("original_length_unknown");
        var tailColumn = reader.Column("tail_layout_uncertain");
        var inspectionColumn = reader.Column("inspection_limited");
        foreach (var (fields, valid) in reader.Rows())
        {
            if (fields.Count <= outputColumn) { continue; }
            var output = fields[outputColumn];
            if (!valid) { damaged?.Invoke(output); continue; }
            var size = ReadLength(Field(sizeColumn));
            var minimum = ReadLength(Field(minimumColumn));
            var coverage = 1d;
            if (minimumColumn >= 0 && minimum is null
                || coverageColumn >= 0 && !double.TryParse(Field(coverageColumn), NumberStyles.Float, CultureInfo.InvariantCulture, out coverage)
                || coverage is not (>= 0 and <= 1)
                || !TryFlag(Field(partialColumn), out var partial)
                || !TryFlag(Field(originalLengthColumn), out var unknown)
                || !TryFlag(Field(tailColumn), out var uncertain)
                || !TryFlag(Field(inspectionColumn), out var limited, optional: true))
            {
                damaged?.Invoke(output);
                continue;
            }
            yield return new FileEntry(output, Field(hashColumn), size, EvidenceOf(output, size, minimum,
                ReadCsvRanges(Field(rangesColumn), size), partial, coverage < 1, unknown == true, uncertain == true, limited == true));

            string? Field(int column) => column >= 0 ? fields[column] : null;
        }
    }

    public static IEnumerable<FileEntry> ReadJson(string directory, Action<string>? log, CancellationToken token,
        Action<string>? damaged = null)
    {
        var json = Path.Combine(directory, "manifest.json");
        if (!IsRegularFile(json)) { yield break; }
        using var stream = File.OpenRead(json);
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object) { yield break; }
        var files = ReadProperty(document.RootElement, "Files", log, token);
        if (files.ValueKind != JsonValueKind.Array) { yield break; }
        foreach (var file in files.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (file.ValueKind != JsonValueKind.Object) { continue; }
            var output = Property("Output");
            if (output.ValueKind != JsonValueKind.String) { continue; }
            var digest = Property("Sha256");
            string path;
            string? hash;
            try
            {
                path = output.GetString()!;
                hash = digest.ValueKind == JsonValueKind.String ? digest.GetString() : null;
            }
            catch (InvalidOperationException error)
            {
                // A JSON string token can contain an undecodable escape. Keep the other rows eligible.
                log?.Invoke(error.Message);
                continue;
            }
            var size = ReadLength(Property("Size"));
            var minimumField = Property("MinimumExpectedSize");
            var minimum = ReadLength(minimumField);
            var coverageField = Property("Coverage");
            var coverage = 1d;
            if (minimumField.ValueKind != JsonValueKind.Undefined && minimum is null
                || coverageField.ValueKind != JsonValueKind.Undefined
                    && (coverageField.ValueKind != JsonValueKind.Number || !coverageField.TryGetDouble(out coverage))
                || coverage is not (>= 0 and <= 1)
                || !TryFlag(Property("Partial"), out var partial)
                || !TryFlag(Property("OriginalLengthUnknown"), out var unknown)
                || !TryFlag(Property("TailLayoutUncertain"), out var uncertain)
                || !TryFlag(Property("InspectionLimited"), out var limited, optional: true))
            {
                damaged?.Invoke(path);
                continue;
            }
            yield return new FileEntry(path, hash, size, EvidenceOf(path, size, minimum,
                ReadJsonRanges(Property("CachedRanges"), size, log, token), partial, coverage < 1, unknown == true, uncertain == true, limited == true));

            JsonElement Property(string name) => ReadProperty(file, name, log, token);
        }
    }

    // Omitted fields are legal in older manifests. Only the inspection flag can also be blank.
    private static bool TryFlag(string? field, out bool? flag, bool optional = false)
    {
        flag = field switch { "1" => true, "0" => false, _ => null };
        return flag.HasValue || field is null || optional && field.Length == 0;
    }

    private static bool TryFlag(JsonElement field, out bool? flag, bool optional = false)
    {
        flag = field.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
        return flag.HasValue || field.ValueKind == JsonValueKind.Undefined || optional && field.ValueKind == JsonValueKind.Null;
    }

    private static RecoveryEvidence? EvidenceOf(string path, long? size, long? minimum, IReadOnlyList<RecoveryByteRange>? ranges,
        bool? reportedPartial, bool incomplete, bool originalLengthUnknown, bool tailLayoutUncertain, bool inspectionLimited)
    {
        var partial = minimum > size || (reportedPartial ?? HasPartialMarker(path));
        if (ranges is null && minimum is null && !partial && !incomplete && !originalLengthUnknown && !tailLayoutUncertain && !inspectionLimited)
        {
            // Early manifests record only the output bytes. Keep their digest-based lookup.
            return null;
        }

        var expected = minimum ?? size ?? 0;
        var knownLength = Math.Min(size.GetValueOrDefault(), expected);
        // A legacy partial result without range data cannot attest to any particular byte interval.
        ranges ??= !partial && !incomplete && knownLength > 0 ? [new(0, knownLength)] : [];
        return new RecoveryEvidence(expected, ranges, partial, originalLengthUnknown, tailLayoutUncertain, inspectionLimited);
    }

    // Batch exports append the marker after the extension. Selected exports keep the media extension last.
    private static bool HasPartialMarker(string path) =>
        path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileNameWithoutExtension(path.AsSpan()).EndsWith(".partial", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<RecoveryByteRange>? ReadCsvRanges(string? field, long? size)
    {
        if (string.IsNullOrEmpty(field)) { return null; }
        if (field == "[]") { return []; }
        var ranges = new List<RecoveryByteRange>();
        var text = field.AsSpan();
        foreach (var part in text.Split('|'))
        {
            var range = text[part];
            var separator = range.IndexOf(':');
            if (separator <= 0
                || !long.TryParse(range[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                || !long.TryParse(range[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || !TryAddRange(ranges, offset, length, size))
            {
                return [];
            }
        }
        return ranges;
    }

    private static IReadOnlyList<RecoveryByteRange>? ReadJsonRanges(JsonElement field, long? size, Action<string>? log, CancellationToken token)
    {
        if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) { return null; }
        if (field.ValueKind != JsonValueKind.Array) { return []; }
        var ranges = new List<RecoveryByteRange>();
        foreach (var range in field.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (range.ValueKind != JsonValueKind.Object
                || ReadLength(ReadProperty(range, "Offset", log, token)) is not { } offset
                || ReadLength(ReadProperty(range, "Length", log, token)) is not { } length
                || !TryAddRange(ranges, offset, length, size))
            {
                return [];
            }
        }
        return ranges;
    }

    private static bool TryAddRange(List<RecoveryByteRange> ranges, long offset, long length, long? size)
    {
        if (offset < 0 || length <= 0 || offset > long.MaxValue - length || offset + length > size) { return false; }
        var range = new RecoveryByteRange(offset, length);
        if (ranges.Count > 0)
        {
            var previous = ranges[^1];
            if (offset < previous.End) { return false; }
            if (offset == previous.End)
            {
                ranges[^1] = new(previous.Offset, range.End - previous.Offset);
                return true;
            }
        }
        ranges.Add(range);
        return true;
    }

    private static long? ReadLength(string? field) =>
        long.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ? length : null;

    private static long? ReadLength(JsonElement field) =>
        field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var length) && length >= 0 ? length : null;

    private static JsonElement ReadProperty(JsonElement owner, string name, Action<string>? log, CancellationToken token)
    {
        try { return owner.TryGetProperty(name, out var property) ? property : default; }
        catch (InvalidOperationException error) { log?.Invoke(error.Message); }

        // An undecodable name can interrupt the lookup before it reaches a valid sibling.
        var result = default(JsonElement);
        foreach (var property in owner.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (property.NameEquals(name)) { result = property.Value; }
            }
            catch (InvalidOperationException) { }
        }
        return result;
    }

    private static bool IsRegularFile(string path) =>
        File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
}
