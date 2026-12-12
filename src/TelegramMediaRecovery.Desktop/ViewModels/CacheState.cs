namespace TelegramMediaRecovery.Desktop.ViewModels;

public enum CacheState { All, Verified, CompletenessUnknown, Gaps, WithoutGaps, Unavailable }

internal static class CacheStateText
{
    public static string KeyFor(CacheState state) => state switch
    {
        CacheState.Verified => "CacheVerified",
        CacheState.CompletenessUnknown => "CompletenessUnknown",
        CacheState.Gaps => "GapsDetected",
        CacheState.Unavailable => "CacheUnavailable",
        _ => "AllStates",
    };
}
