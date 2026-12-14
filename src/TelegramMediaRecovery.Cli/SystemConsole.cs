using System.Text;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Cli;

/// <summary>Thin wrapper over the console so output can be captured in tests.</summary>
public sealed class SystemConsole
{
    internal UiText Text { get; private set; } = UiText.English;
    internal bool IsVerbose { get; } = Environment.GetEnvironmentVariable("TMR_VERBOSE") is "1" or "true";

    internal void UseLanguage(UiLanguage language)
    {
        Text = UiText.For(language);
        if (language == UiLanguage.SimplifiedChinese) { Console.OutputEncoding = new UTF8Encoding(false); }
    }

    /// <summary>Writes a normal line to stdout.</summary>
    public void Info(string message) => Out(message);

    /// <summary>Writes a warning to stderr.</summary>
    public void Warn(string message) => Error(Text.Format("CliWarning", message));

    /// <summary>Writes an error to stderr.</summary>
    public void Error(string message) => Console.Error.WriteLine(message);

    /// <summary>Writes a debug line to stderr when <c>TMR_VERBOSE</c> is set.</summary>
    public void Debug(string message)
    {
        if (IsVerbose)
        {
            Console.Error.WriteLine($"  {message}");
        }
    }

    /// <summary>Writes raw text to stdout.</summary>
    public void Out(string message) => Console.Out.WriteLine(message);

    internal string ReadPasscode(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Console.IsInputRedirected)
        {
            return ReadRedirectedLine(Console.ReadLine, token);
        }

        var passcode = new StringBuilder();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!Console.KeyAvailable)
            {
                token.WaitHandle.WaitOne(50);
                continue;
            }

            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { return passcode.ToString(); }
            if (key.Key == ConsoleKey.Backspace)
            {
                var length = passcode.Length;
                if (length > 0)
                {
                    passcode.Length -= length >= 2 && char.IsSurrogatePair(passcode[length - 2], passcode[length - 1]) ? 2 : 1;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                passcode.Append(key.KeyChar);
            }
        }
    }
    // Console.In uses a synchronous reader. Let cancellation release the CLI's wait even if the pipe stays open.
    internal static string ReadRedirectedLine(Func<string?> readLine, CancellationToken token) =>
        Task.Run(readLine, token).WaitAsync(token).GetAwaiter().GetResult() ?? string.Empty;
}

/// <summary>Prints a single updating progress line.</summary>
public sealed class ConsoleProgress(UiText? text = null) : IProgress<ExtractionProgress>
{
    private readonly UiText _text = text ?? UiText.English;
    private readonly Lock _progressGate = new();
    private int _lastPercentage = -1;

    /// <inheritdoc />
    public void Report(ExtractionProgress value)
    {
        var percent = value.DatabasesTotal == 0
            ? 0
            : (int)(100.0 * (value.DatabasesDone + Math.Clamp(value.CurrentDatabaseFraction, 0, 0.99)) / value.DatabasesTotal);

        lock (_progressGate)
        {
            if (percent <= _lastPercentage) { return; }
            _lastPercentage = percent;
            Console.Error.Write("\r" + _text.Format("CliProgress", percent, Truncate(value.CurrentDatabase, 28),
                value.EntriesSeen, value.FilesWritten, Format.Bytes(value.BytesWritten)));
            if (percent >= 100) { Console.Error.WriteLine(); }
        }
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..(length - 1)] + "…";
}

/// <summary>Byte-size formatting helpers.</summary>
public static class Format
{
    /// <summary>Formats a byte count with a binary unit.</summary>
    public static string Bytes(long value) => Core.ByteSize.Format(value);
}
