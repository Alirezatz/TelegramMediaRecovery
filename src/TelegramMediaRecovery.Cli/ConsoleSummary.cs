using TelegramMediaRecovery.Core.Extraction;

namespace TelegramMediaRecovery.Cli;

/// <summary>Prints the end-of-run summary table.</summary>
public static class ConsoleSummary
{
    /// <summary>Writes the summary.</summary>
    public static void Print(ExtractionReport report, SystemConsole console, string? source = null)
    {
        var text = console.Text;
        console.Out(new string('=', 68));
        console.Out(text["CliSummary"]);
        console.Out(new string('=', 68));
        if (source is not null) { console.Out(text.Format("CliSummarySource", source)); }
        var runCounts = report.RunCounts;
        console.Out(text.Format("CliSummaryDatabases", runCounts.Databases));
        if (runCounts.BinlogEntries is { } entries) { console.Out(text.Format("CliSummaryEntries", entries)); }
        console.Out(text.Format("CliSummaryFiles", report.Counters.FilesWritten));
        console.Out(text.Format("CliSummaryBytes", Format.Bytes(report.Counters.BytesWritten)));
        console.Out(text.Format("CliSummaryDuplicates", report.Counters.Duplicates));
        console.Out(text.Format("CliSummaryOrphans", report.Counters.OrphanCandidates));
        console.Out(text.Format("CliSummarySkipped", report.Counters.SkippedTotal));
        console.Out(text.Format("CliSummaryDuration", report.Duration.TotalSeconds));

        if (report.Items.Count > 0)
        {
            console.Out(string.Empty);
            console.Out(text["CliSummaryCategories"]);
            foreach (var (kind, total) in report.CategoryTotals.OrderByDescending(static pair => pair.Value.Count))
            {
                console.Out(text.Format("CliSummaryCategory", text["Category" + kind], total.Count, Format.Bytes(total.Bytes)));
            }
        }

        if (report.Counters.SkippedTotal > 0)
        {
            console.Out(string.Empty);
            console.Out(text["CliSummarySkipReasons"]);
            foreach (var (reason, count) in report.Counters.Skipped.OrderByDescending(static p => p.Value))
            {
                console.Out(text.Format("CliSummarySkipReason", text["CliSkip" + reason], count));
            }
        }

        var warnings = report.Databases.SelectMany(static d => d.Warnings).ToList();
        if (warnings.Count > 0)
        {
            console.Out(string.Empty);
            console.Out(text["CliSummaryWarnings"]);
            foreach (var warning in warnings)
            {
                console.Out($"      {warning}");
            }
        }

        console.Out(string.Empty);
        console.Out(text.Format("CliSummaryOutput", report.OutputDirectory));
    }
}
