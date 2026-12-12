using System.Globalization;

namespace TelegramMediaRecovery.Core;

/// <summary>
/// Parses and formats human-readable byte sizes such as <c>4KB</c> or <c>1.5MB</c>.
/// </summary>
public static class ByteSize
{
    private static readonly (string[] Suffixes, long Multiplier)[] Units =
    [
        (["TB", "T"], 1L << 40),
        (["GB", "G"], 1L << 30),
        (["MB", "M"], 1L << 20),
        (["KB", "K"], 1L << 10),
        (["B"], 1),
    ];

    internal static bool IsValidRange(long minimum, long? maximum) =>
        minimum >= 0 && (maximum is null || maximum >= minimum);

    /// <summary>Parses a size; returns <c>false</c> when the text is not a size.</summary>
    public static bool TryParse(string? text, out long bytes) => TryParse(text, out bytes, Bound.Maximum);

    // Sizes are whole bytes. Round inclusive lower bounds up and upper bounds down.
    internal enum Bound { Minimum, Maximum, MaximumWithUnlimitedZero }

    internal static bool TryParse(string? text, out long bytes, Bound bound)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.AsSpan().Trim();

        foreach (var (suffixes, multiplier) in Units)
        {
            foreach (var suffix in suffixes)
            {
                if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return TryParseUnits(value[..^suffix.Length].Trim(), multiplier, bound, out bytes);
                }
            }
        }

        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes);
    }

    private static bool TryParseUnits(ReadOnlySpan<char> value, long multiplier, Bound bound, out long bytes)
    {
        bytes = 0;
        const NumberStyles styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(value, styles, CultureInfo.InvariantCulture, out var amount)
            || amount < (decimal)long.MinValue / multiplier || amount > (decimal)long.MaxValue / multiplier)
        {
            return false;
        }

        var scaled = amount * multiplier;
        bytes = (long)(bound == Bound.Minimum ? decimal.Ceiling(scaled) : scaled);
        // A positive fraction may round down to zero only when zero is a real byte limit.
        // Check the digits too, since decimal parsing can round tiny fractions to zero.
        return bytes != 0 || (bound == Bound.Maximum && amount > 0) || !value.ContainsAnyInRange('1', '9');
    }

    /// <summary>Formats a byte count with a binary unit.</summary>
    public static string Format(long bytes)
    {
        for (var index = 0; index < Units.Length - 1; index++)
        {
            var (suffixes, multiplier) = Units[index];
            if (bytes >= multiplier)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{(double)bytes / multiplier:0.##} {suffixes[0]}");
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} {Units[^1].Suffixes[0]}");
    }
}
