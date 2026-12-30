namespace allstarr.Providers.Contracts;

public static class AudioQualityPolicy
{
    public const string SettingKey = "Audio:Quality";
    public const string DefaultStep = "BestAvailable";

    public static IReadOnlyList<string> Steps { get; } =
        ["DataSaver", "High", "CdLossless", "HiResLossless", DefaultStep];

    public static ProviderAudioQuality RequestedQuality(string step) => step switch
    {
        "DataSaver" => ProviderAudioQuality.DataSaver,
        "High" => ProviderAudioQuality.Lossy,
        "CdLossless" => ProviderAudioQuality.Lossless,
        "HiResLossless" or DefaultStep => ProviderAudioQuality.HighResolution,
        _ => throw new ArgumentException($"Audio quality step '{step}' is not supported.", nameof(step))
    };

    /// <summary>Applies the configured step as a ceiling. Best available has no ceiling.</summary>
    public static ProviderAudioQuality Limit(ProviderAudioQuality requested, string step)
    {
        if (step == DefaultStep || !Steps.Contains(step)) return requested;
        var ceiling = RequestedQuality(step);
        return requested == ProviderAudioQuality.Any || requested > ceiling ? ceiling : requested;
    }

    /// <summary>What a play asks for: the configured step when the app names no quality, and never more than it.</summary>
    public static ProviderAudioQuality ForPlay(ProviderAudioQuality requested, string step) =>
        Limit(requested == ProviderAudioQuality.Any ? RequestedQuality(step) : requested, step);

    /// <summary>A listener can choose less than the household limit, never more.</summary>
    public static string Lower(string household, string? personal)
    {
        var personalRank = Steps.ToList().IndexOf(personal ?? "");
        return personalRank >= 0 && personalRank < Steps.ToList().IndexOf(household) ? personal! : household;
    }

    public static string FromProviderCeilings(string? apple, string? deezer, string? qobuz)
    {
        var rank = Math.Min(AppleRank(apple), Math.Min(DeezerRank(deezer), QobuzRank(qobuz)));
        return Steps[rank];
    }

    private static int AppleRank(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "aac-96" => 0,
        "aac-320" => 1,
        "alac-16-44" => 2,
        "alac-24-48" or "alac-24-96" => 3,
        "alac-24-192" => 4,
        _ => 2
    };

    private static int DeezerRank(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "MP3_128" or "128" => 0,
        "MP3_320" or "320" => 1,
        _ => 4
    };

    private static int QobuzRank(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "MP3_320" or "MP3" => 1,
        "FLAC_16" or "CD" => 2,
        "FLAC_24_LOW" or "24_96" => 3,
        _ => 4
    };
}
