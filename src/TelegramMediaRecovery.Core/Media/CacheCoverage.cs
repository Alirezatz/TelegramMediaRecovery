using System.Globalization;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>Formats the fraction of the known output span backed by cached bytes.</summary>
public static class CacheCoverage
{
    public static string Format(double coverage) => coverage.ToString("0.#%", CultureInfo.InvariantCulture) switch
    {
        "0%" when coverage > 0 => "<0.1%",
        "100%" when coverage < 1 => "<100%",
        var label => label,
    };
}
