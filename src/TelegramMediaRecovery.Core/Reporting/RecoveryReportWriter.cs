using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Reporting;

/// <summary>A report that could not be published alongside the recovered files.</summary>
public sealed record ReportWriteFailure(string FileName, Exception Error);

/// <summary>Shared report output for selected recovery and CLI extraction.</summary>
public static class RecoveryReportWriter
{
    // Preserve the signature used by callers compiled before report localization.
    public static void Write(ExtractionReport report, bool csv, bool json, bool html) =>
        Write(report, csv, json, html, UiLanguage.English);

    public static void Write(ExtractionReport report, bool csv = true, bool json = true, bool html = true,
        UiLanguage language = UiLanguage.English)
    {
        Directory.CreateDirectory(report.OutputDirectory);
        WriteReports(report, csv, json, html, language);
    }

    internal static void WriteCompletedRun(ExtractionReport report, CancellationToken cancellationToken,
        bool csv = true, bool json = true, bool html = true, UiLanguage language = UiLanguage.English)
    {
        var failures = new List<ReportWriteFailure>();
        // Finish publishing the record of work already saved, even if cancellation is requested.
        WriteReports(report, csv, json, html, language, failures);
        report.ReportFailures = failures;
        report.Cancelled = cancellationToken.IsCancellationRequested;
    }

    private static void WriteReports(ExtractionReport report, bool csv, bool json, bool html, UiLanguage language,
        List<ReportWriteFailure>? failures = null)
    {
        var manifestAvailable = csv && WriteFile("manifest.csv", output => CsvManifestWriter.WriteCsv(output, report));
        var skipsAvailable = csv && WriteFile("skipped.csv", output => CsvManifestWriter.WriteSkippedCsv(output, report));
        if (json) { WriteFile("manifest.json", output => JsonManifestWriter.WriteJson(output, report)); }
        if (html) { WriteFile("index.html", output => HtmlReportWriter.Write(output, report, language, manifestAvailable, skipsAvailable)); }

        bool WriteFile(string name, Action<Stream> write)
        {
            try
            {
                StagedFile.Replace(Path.Combine(report.OutputDirectory, name), write);
                return true;
            }
            catch (Exception error) when (failures is not null && error is (IOException or UnauthorizedAccessException))
            {
                failures.Add(new ReportWriteFailure(name, error));
                return false;
            }
        }
    }
}
