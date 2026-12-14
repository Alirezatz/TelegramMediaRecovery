using System.Globalization;
using System.Net;
using System.Text;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Reporting;

/// <summary>
/// Writes <c>index.html</c>: a self-contained, offline gallery of everything that
/// was recovered, grouped by account and media kind.
/// </summary>
/// <remarks>
/// No scripts, no CDN, no web fonts &mdash; the report has to work from a USB stick
/// on a machine with no internet. Images, videos and audio are referenced with
/// paths relative to the report itself, so the whole output folder can be zipped
/// and sent to someone.
/// </remarks>
public static class HtmlReportWriter
{
    private const int PreviewsPerGroup = 400;

    /// <summary>Renders the report next to the extracted files.</summary>
    public static void Write(string path, ExtractionReport report) => Write(path, report, UiLanguage.English);

    /// <summary>Renders the report using the selected language.</summary>
    public static void Write(string path, ExtractionReport report, UiLanguage language) =>
        StagedFile.Replace(path, output => Write(output, report, language, manifestAvailable: false, skipsAvailable: false));

    internal static void Write(Stream output, ExtractionReport report, UiLanguage language, bool manifestAvailable, bool skipsAvailable)
    {
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
        Render(writer, report, language, manifestAvailable, skipsAvailable);
    }

    /// <summary>Renders the report to a string.</summary>
    public static string Render(ExtractionReport report) => Render(report, UiLanguage.English);

    /// <summary>Renders the report to a string using the selected language.</summary>
    public static string Render(ExtractionReport report, UiLanguage language)
    {
        using var writer = new StringWriter(CultureInfo.CurrentCulture);
        Render(writer, report, language, manifestAvailable: false, skipsAvailable: false);
        return writer.ToString();
    }

    private sealed class GalleryGroup
    {
        public int Count { get; private set; }
        public List<ExtractedItem> Previews { get; } = [];

        public void Add(ExtractedItem item)
        {
            if (++Count <= PreviewsPerGroup) { Previews.Add(item); }
        }
    }

    private static void Render(TextWriter writer, ExtractionReport report, UiLanguage language, bool manifestAvailable, bool skipsAvailable)
    {
        var text = UiText.For(language);
        var groups = new Dictionary<(string Account, string Database, MediaKind Kind), GalleryGroup>();
        int partialCount = 0;
        foreach (var item in report.Items)
        {
            var key = (item.Account, item.Database, item.Format.Kind);
            if (!groups.TryGetValue(key, out var group)) { groups.Add(key, group = new GalleryGroup()); }
            group.Add(item);
            if (item.IsPartial) { partialCount++; }
        }

        writer.WriteLine("<!DOCTYPE html>");
        var languageTag = language == UiLanguage.SimplifiedChinese ? text.LanguageTag : "en";
        writer.WriteLine($"<html lang=\"{languageTag}\"><head><meta charset=\"utf-8\">");
        writer.WriteLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        writer.WriteLine($"<title>{Escape(text["ReportTitle"])}</title>");
        AppendStyle(writer);
        writer.WriteLine("</head><body>");

        AppendSummary(writer, text, report, partialCount, manifestAvailable, skipsAvailable);
        writer.WriteLine("<main>");
        foreach (var (key, group) in groups.OrderByDescending(static g => g.Value.Count))
        {
            AppendGroup(writer, text, report.OutputDirectory, key.Account, key.Database, key.Kind, group);
        }
        AppendDatabases(writer, text, report.Databases, report.SourceWarnings);
        writer.WriteLine("</main></body></html>");
    }

    private static void AppendSummary(TextWriter writer, UiText text, ExtractionReport report, int partialCount,
        bool manifestAvailable, bool skipsAvailable)
    {
        writer.WriteLine("<header>");
        writer.WriteLine($"<h1>{Escape(text["ReportTitle"])}</h1>");
        var generatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        writer.WriteLine($"<p class=\"sub\">{Escape(text.Format("ReportSummary", generatedAt, report.Duration.TotalSeconds))}</p>");
        writer.WriteLine("<dl class=\"totals\">");
        AppendMetric("ReportFilesSaved", report.Counters.FilesWritten.ToString("N0", CultureInfo.InvariantCulture));
        AppendMetric("ReportValuesSkipped", report.Skipped.Count.ToString("N0", CultureInfo.InvariantCulture));
        AppendMetric("ReportFilesWithGaps", partialCount.ToString("N0", CultureInfo.InvariantCulture));
        AppendMetric("ReportOutputSize", ByteSize.Format(report.Counters.BytesWritten));
        writer.WriteLine("</dl>");
        var showSkipped = skipsAvailable && report.Skipped.Count > 0;
        if (manifestAvailable || showSkipped)
        {
            writer.WriteLine("<div class=\"downloads\">");
            if (manifestAvailable)
            {
                writer.WriteLine($"<a href=\"manifest.csv\">{Escape(text["ReportManifestLink"])}</a>");
            }
            if (showSkipped)
            {
                writer.WriteLine($"<a href=\"skipped.csv\">{Escape(text["ViewSkippedFiles"])}</a>");
            }
            writer.WriteLine("</div>");
        }
        writer.WriteLine("</header>");

        void AppendMetric(string label, string value) =>
            writer.WriteLine($"<div><dt>{Escape(text[label])}</dt><dd>{Escape(value)}</dd></div>");
    }

    private static void AppendDatabases(TextWriter writer, UiText text, IReadOnlyList<DatabaseReport> databases,
        IReadOnlyList<string> sourceWarnings)
    {
        if (databases.Count == 0)
        {
            AppendWarnings(writer, text, sourceWarnings);
            return;
        }
        var open = sourceWarnings.Count == 0 ? string.Empty : " open";
        writer.WriteLine($"<details{open}><summary>{Escape(text["ReportDatabases"])}</summary><div class=\"table-wrap\"><table><thead><tr>");
        foreach (var key in new[] { "ReportAccount", "ReportDatabase", "ReportVersion", "ReportRecords",
            "ReportLiveEntries", "ReportOlderVersions", "ReportOrphans" })
        {
            writer.WriteLine($"<th scope=\"col\">{Escape(text[key])}</th>");
        }
        writer.WriteLine("</tr></thead><tbody>");
        foreach (var database in databases)
        {
            writer.WriteLine("<tr>"
                + $"<td>{Escape(database.Account)}</td>"
                + $"<td>{Escape(database.Database)}</td>"
                + $"<td>{database.Version}</td>"
                + $"<td>{database.RecordsRead:N0}</td>"
                + $"<td>{database.LiveEntries:N0}</td>"
                + $"<td>{database.OlderVersionEntries:N0}</td>"
                + $"<td>{database.OrphanFilesRecovered:N0}</td>"
                + "</tr>");
        }

        writer.WriteLine("</tbody></table></div>");

        var warnings = sourceWarnings.Concat(databases.SelectMany(static d => d.Warnings.Select(w => $"{d.Account}/{d.Database}: {w}"))).ToList();
        AppendWarnings(writer, text, warnings);
        writer.WriteLine("</details>");
    }

    private static void AppendWarnings(TextWriter writer, UiText text, IReadOnlyList<string> warnings)
    {
        if (warnings.Count > 0)
        {
            writer.WriteLine($"<h2>{Escape(text["ReportWarnings"])}</h2><ul>");
            foreach (var warning in warnings)
            {
                writer.WriteLine($"<li>{Escape(warning)}</li>");
            }

            writer.WriteLine("</ul>");
        }

    }

    private static void AppendGroup(
        TextWriter writer,
        UiText text,
        string root,
        string account,
        string database,
        MediaKind kind,
        GalleryGroup items)
    {
        writer.WriteLine("<section>");
        var category = text.Language == UiLanguage.English ? OutputNamer.FolderFor(kind) : text["Category" + kind];
        writer.WriteLine($"<h2>{Escape(account)} / {Escape(database)} / {Escape(category)}"
            + $" <span class=\"count\">{items.Count:N0}</span></h2>");
        var gridClass = kind is MediaKind.Audio or MediaKind.Video ? "grid playback-grid" : "grid";
        writer.WriteLine($"<div class=\"{gridClass}\">");

        foreach (var item in items.Previews)
        {
            writer.WriteLine("<figure>");
            writer.WriteLine(Preview(root, item, text));
            var date = item.CacheDate?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? text["UnknownDate"];
            writer.WriteLine($"<figcaption><p class=\"facts\" title=\"{Escape(item.Key.ToString())}\">{Escape(ByteSize.Format(item.Size))} &middot; {Escape(date)}</p>");
            if (item.OriginalLengthUnknown || item.IsPartial)
            {
                var coverage = item.Source == "orphan" && item.OriginalLengthUnknown
                    ? text.Format("ReportOrphanCoverage", CacheCoverage.Format(Math.Floor(item.Coverage * 1000) / 1000))
                    : item.IsPartial ? text.Format("ReportStreamCoverage", CacheCoverage.Format(item.Coverage))
                        : text["StreamCompletenessUnknown"];
                writer.WriteLine($"<p class=\"coverage\">{Escape(coverage)}</p>");
            }
            if (item.TailLayoutUncertain) { writer.WriteLine($"<p class=\"coverage\">{Escape(text["StreamTailUncertain"])}</p>"); }
            if (item.CoverageEvidence?.InspectionLimited == true)
            {
                writer.WriteLine($"<p class=\"coverage\">{Escape(text["StreamInspectionIncomplete"])}</p>");
            }
            if (item.IsPartial) { writer.WriteLine($"<span class=\"gap\">{Escape(text["GapsDetected"])}</span>"); }
            writer.WriteLine("</figcaption>");
            writer.WriteLine("</figure>");
        }

        writer.WriteLine("</div>");

        if (items.Count > PreviewsPerGroup)
        {
            writer.WriteLine($"<p class=\"sub\">{Escape(text.Format("ReportShown", PreviewsPerGroup, items.Count))}</p>");
        }

        writer.WriteLine("</section>");
    }

    private static string Preview(string root, ExtractedItem item, UiText text)
    {
        if (item.OutputPath is null)
        {
            return $"<div class=\"missing\">{Escape(text["ReportNotWritten"])}</div>";
        }

        var relativePath = Path.GetRelativePath(root, item.OutputPath).Replace('\\', '/');
        var href = string.Join('/', relativePath.Split('/').Select(Uri.EscapeDataString));
        var name = Escape(Path.GetFileName(item.OutputPath));
        var fileLink = $"<a class=\"filename\" href=\"{href}\">{name}</a>";
        return item.Format.Kind switch
        {
            MediaKind.Image => $"<a class=\"preview-link\" href=\"{href}\"><img loading=\"lazy\" src=\"{href}\" alt=\"\"><span class=\"filename\">{name}</span></a>",
            MediaKind.Video => $"<video controls preload=\"metadata\" src=\"{href}\" aria-label=\"{name}\"></video>{fileLink}",
            MediaKind.Audio => $"<audio controls preload=\"metadata\" src=\"{href}\" aria-label=\"{name}\"></audio>{fileLink}",
            _ => $"<a class=\"preview-link\" href=\"{href}\"><span class=\"doc\" aria-hidden=\"true\">{Escape(item.Format.Extension.ToUpperInvariant())}</span><span class=\"filename\">{name}</span></a>",
        };
    }

    private static void AppendStyle(TextWriter writer)
    {
        writer.WriteLine("<style>");
        writer.WriteLine("""
            :root{color-scheme:light dark;--bg:#eef3f7;--fg:#152b3d;--muted:#465d72;--card:#fff;--line:#dbe5ed;--accent:#086c9e;--gap:#725019;--gap-bg:#faeed7}
            @media (prefers-color-scheme:dark){:root{--bg:#14191f;--fg:#e8edf2;--muted:#acbac8;--card:#202832;--line:#354352;--accent:#91d0f3;--gap:#ffe0a6;--gap-bg:#533b16}}
            *{box-sizing:border-box}
            body{max-width:1240px;margin:auto;padding:clamp(16px,3vw,32px);background:var(--bg);color:var(--fg);
                 font:14px/1.5 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif}
            h1{font-size:26px;margin:0 0 4px}
            h2{font-size:17px;margin:24px 0 10px;font-weight:600;overflow-wrap:anywhere}
            .sub{color:var(--muted);margin:0 0 12px}
            .count{color:var(--muted);font-weight:400}
            .totals{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:8px;margin:16px 0 12px}
            @media (max-width:640px){.totals{grid-template-columns:repeat(2,minmax(0,1fr))}}
            .totals div,figure,details{background:var(--card);border:1px solid var(--line);border-radius:8px}
            .totals div{padding:10px 12px}
            dt{color:var(--muted);font-size:12px}
            dd{margin:2px 0 0;font-size:22px;font-weight:650;font-variant-numeric:tabular-nums;overflow-wrap:anywhere}
            a{color:var(--accent)}
            a:focus-visible,summary:focus-visible{outline:2px solid var(--accent);outline-offset:2px}
            .downloads{display:flex;flex-wrap:wrap;gap:6px 18px}
            details{margin-top:24px;padding:10px 14px}
            summary{cursor:pointer;font-weight:600}
            .table-wrap{overflow:auto}
            table{border-collapse:collapse;width:100%;font-variant-numeric:tabular-nums}
            th,td{text-align:right;padding:6px 12px;border-bottom:1px solid var(--line)}
            th:nth-child(-n+2),td:nth-child(-n+2){text-align:left}
            th{color:var(--muted);font-weight:600}
            .grid{--card-min:182px;display:grid;gap:10px;grid-template-columns:repeat(auto-fill,minmax(min(100%,var(--card-min)),1fr))}
            .playback-grid{--card-min:262px}
            figure{margin:0;min-width:0;padding:8px}
            figure img,figure video{width:100%;height:144px;object-fit:contain;border-radius:4px;display:block;background:var(--bg)}
            figure video{background:#000}
            figure audio{display:block;width:100%}
            .preview-link,.filename{display:block}
            .filename{margin-top:5px;font-weight:650;overflow-wrap:anywhere}
            figcaption{font-size:12px;color:var(--muted)}
            .facts,.coverage{margin:4px 0;font-variant-numeric:tabular-nums}
            .gap{display:inline-block;padding:2px 6px;border-radius:4px;color:var(--gap);background:var(--gap-bg)}
            .doc{display:flex;align-items:center;justify-content:center;height:130px;border-radius:4px;
                 background:var(--bg);color:var(--fg);font-weight:600}
            .missing{padding:24px;color:var(--muted)}
            ul{padding-left:20px}
            """);
        writer.WriteLine("</style>");
    }

    private static string Escape(string value) => WebUtility.HtmlEncode(value);
}
