namespace TelegramMediaRecovery.Core.Cache;

internal static class CacheDates
{
    // Untracked dates use the Unix epoch, and early dates can come from an unset system clock.
    public static DateTimeOffset? Known(DateTimeOffset date) => date.Year >= 2000 ? date : null;
}
