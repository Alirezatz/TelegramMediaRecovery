using System.Globalization;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Cli;

/// <summary>Parsed command-line options for <c>tmr</c>.</summary>
public sealed class CommandLineArguments
{
    /// <summary>Path of the <c>tdata</c> folder.</summary>
    public string? TdataPath { get; private set; }

    /// <summary>Local passcode.</summary>
    public string? Passcode { get; private set; }

    /// <summary>Where recovered files go.</summary>
    public string OutputDirectory { get; private set; } = "recovered";

    /// <summary>Account filter.</summary>
    public List<string> Accounts { get; } = [];

    /// <summary>Database filter.</summary>
    public List<string> Databases { get; } = [];

    /// <summary>Media-kind filter.</summary>
    public HashSet<MediaKind> Kinds { get; } = [];

    /// <summary>Smallest acceptable value in bytes.</summary>
    public long MinimumSize { get; private set; }

    /// <summary>Largest acceptable value in bytes; 0 means unlimited.</summary>
    public long MaximumSize { get; private set; }

    /// <summary>Minimum share of a streamed file that must be cached.</summary>
    public double MinimumCoverage { get; private set; } = 0.05;

    /// <summary>Require the header slice of a streamed file.</summary>
    public bool RequireStreamHeader { get; private set; }

    /// <summary>Keep unrecognised content as <c>.bin</c>.</summary>
    public bool KeepUnknown { get; private set; }

    /// <summary>Skip the orphan scan.</summary>
    public bool NoOrphans { get; private set; }

    /// <summary>Skip SHA-256 computation.</summary>
    public bool NoHash { get; private set; }

    /// <summary>Do not add a <c>.partial</c> infix to incomplete streamed files.</summary>
    public bool NoPartialSuffix { get; private set; }

    /// <summary>Prefix file names with their estimated date.</summary>
    public bool DatedNames { get; private set; }

    /// <summary>Only read the version folder named by the <c>version</c> marker.</summary>
    public bool LiveVersionOnly { get; private set; }

    /// <summary>Write <c>manifest.json</c> as well as the CSV.</summary>
    public bool JsonManifest { get; private set; }

    /// <summary>Write an HTML gallery.</summary>
    public bool HtmlReport { get; private set; }

    /// <summary>Cap on files per database; 0 means unlimited.</summary>
    public int Limit { get; private set; }

    /// <summary>Worker threads; 0 uses the CPU count capped at four.</summary>
    public int Threads { get; private set; }

    /// <summary>Print an inventory and exit without writing anything.</summary>
    public bool ListOnly { get; private set; }

    /// <summary>Print usage and exit.</summary>
    public bool ShowHelp { get; private set; }

    /// <summary>Parses the raw argument vector.</summary>
    public static CommandLineArguments Parse(string[] args) => Parse(args, null);

    internal static CommandLineArguments Parse(string[] args, Action<UiLanguage>? selectLanguage)
    {
        var result = new CommandLineArguments();
        var options = ReadOptions(args);
        var requested = options.LastOrDefault(option => option.Name == "--lang").Value;
        selectLanguage?.Invoke(ParseLanguage(requested) ?? UiLanguage.English);

        foreach (var option in options)
        {
            string Value(bool allowEmpty = false)
            {
                var value = option.Value;
                if (value is null || (!allowEmpty && string.IsNullOrWhiteSpace(value)))
                {
                    throw new CommandLineException(new UiMessage("CliMissingValue", option.Name));
                }
                return value;
            }

            switch (option.Name)
            {
                case "--lang":
                    var language = Value();
                    _ = ParseLanguage(language) ?? throw new CommandLineException(new UiMessage("CliUnsupportedLanguage", language));
                    break;
                case "-h" or "--help":
                    result.ShowHelp = true;
                    break;
                case "--tdata":
                    result.TdataPath = Value();
                    break;
                case "--passcode":
                    result.Passcode = Value(allowEmpty: true);
                    break;
                case "--out":
                case "--output":
                    result.OutputDirectory = Value();
                    break;
                case "--account":
                    result.Accounts.Add(Value());
                    break;
                case "--db":
                    var database = Value();
                    if (!CacheDatabaseLocator.IsDatabaseName(database))
                    {
                        throw new CommandLineException(new UiMessage("CliUnknownDatabase", database));
                    }
                    result.Databases.Add(database);
                    break;
                case "--kind":
                    var kinds = Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (kinds.Length == 0) { throw new CommandLineException(new UiMessage("CliMissingValue", option.Name)); }
                    foreach (var name in kinds)
                    {
                        result.Kinds.Add(ParseKind(name));
                    }

                    break;
                case "--min-size":
                    result.MinimumSize = ParseSize(Value(), Core.ByteSize.Bound.Minimum);
                    break;
                case "--max-size":
                    result.MaximumSize = ParseSize(Value(), Core.ByteSize.Bound.MaximumWithUnlimitedZero);
                    break;
                case "--min-coverage":
                    var coverage = Value();
                    if (!double.TryParse(coverage, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction)
                        || !ExtractionOptions.IsValidMinimumCoverage(fraction))
                    {
                        throw new CommandLineException(new UiMessage("CliInvalidCoverage", coverage));
                    }
                    result.MinimumCoverage = fraction;
                    break;
                case "--require-header":
                    result.RequireStreamHeader = true;
                    break;
                case "--keep-unknown":
                    result.KeepUnknown = true;
                    break;
                case "--no-orphans":
                    result.NoOrphans = true;
                    break;
                case "--no-hash":
                    result.NoHash = true;
                    break;
                case "--no-partial-suffix":
                    result.NoPartialSuffix = true;
                    break;
                case "--dated-names":
                    result.DatedNames = true;
                    break;
                case "--live-version-only":
                    result.LiveVersionOnly = true;
                    break;
                case "--json":
                    result.JsonManifest = true;
                    break;
                case "--html":
                    result.HtmlReport = true;
                    break;
                case "--limit":
                    result.Limit = ParseCount(option.Name, Value());
                    break;
                case "--threads":
                    result.Threads = ParseCount(option.Name, Value());
                    break;
                case "--list":
                    result.ListOnly = true;
                    break;
                default:
                    throw new CommandLineException(new UiMessage("CliUnknownOption", option.Name));
            }
        }

        if (!Core.ByteSize.IsValidRange(result.MinimumSize, result.MaximumSize == 0 ? null : result.MaximumSize))
        {
            throw new CommandLineException(new UiMessage("InvalidSizeRange"));
        }

        // "all" and "any" include every kind even when combined with a narrower filter.
        if (result.Kinds.Contains(MediaKind.Unknown)) { result.Kinds.Clear(); }
        return result;
    }

    /// <summary>Parses a human-readable size such as <c>5MB</c> or <c>512K</c>.</summary>
    public static long ParseSize(string text) => ParseSize(text, Core.ByteSize.Bound.Maximum);

    private static long ParseSize(string text, Core.ByteSize.Bound bound) =>
        Core.ByteSize.TryParse(text, out var bytes, bound) && bytes >= 0
            ? bytes
            : throw new CommandLineException(new UiMessage("CliInvalidSize", text));

    private static int ParseCount(string option, string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count >= 0
            ? count : throw new CommandLineException(new UiMessage("CliInvalidCount", option, value));

    /// <summary>Writes the usage text.</summary>
    public static void WriteHelp(SystemConsole console) => console.Out(console.Text["CliHelp"]);

    private static MediaKind ParseKind(string name) => name.ToLowerInvariant() switch
    {
        "image" or "images" or "photo" or "photos" or "gif" => MediaKind.Image,
        "animation" or "animations" => MediaKind.Animation,
        "video" or "videos" => MediaKind.Video,
        "audio" or "voice" => MediaKind.Audio,
        "document" or "documents" or "file" => MediaKind.Document,
        "any" or "all" => MediaKind.Unknown,
        _ => throw new CommandLineException(new UiMessage("CliUnknownKind", name)),
    };

    private static UiLanguage? ParseLanguage(string? value) => value?.ToLowerInvariant() switch
    {
        "en" or "en-us" => UiLanguage.English,
        "zh" or "zh-cn" or "zh-hans" => UiLanguage.SimplifiedChinese,
        _ => null,
    };

    private static List<(string Name, string? Value)> ReadOptions(string[] args)
    {
        var options = new List<(string Name, string? Value)>(args.Length);
        for (var index = 0; index < args.Length; index++)
        {
            var option = args[index];
            var separator = option.IndexOf('=');
            var name = separator < 0 ? option : option[..separator];
            if (!TakesValue(name))
            {
                options.Add((option, null));
                continue;
            }

            var value = separator >= 0 ? option[(separator + 1)..]
                : index + 1 < args.Length && !IsOptionToken(args[index + 1]) ? args[++index] : null;
            options.Add((name, value));
        }
        return options;
    }

    private static bool TakesValue(string name) => name is
        "--lang" or "--tdata" or "--passcode" or "--out" or "--output" or "--account" or "--db"
        or "--kind" or "--min-size" or "--max-size" or "--min-coverage" or "--limit" or "--threads";

    // An attached value can use an option spelling. A separate option token always
    // starts its own argument, even when the option name is unknown.
    private static bool IsOptionToken(string token) =>
        token.StartsWith("--", StringComparison.Ordinal)
        || token.Length >= 2 && token[0] == '-' && char.IsAsciiLetter(token[1])
            && (token.Length == 2 || token[2] == '=');
}
