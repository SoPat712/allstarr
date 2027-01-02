using System.Globalization;
using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Services.Jellyfin;

internal static class JellyfinAudioDeliveryShape
{
    private static readonly ProviderMediaFormat Unknown = new("application/octet-stream", "unknown", "unknown");

    internal static void Apply(Dictionary<string, object?> source, string itemId, ProviderAudioDeliveryDecision decision)
    {
        source["SupportsDirectPlay"] = decision.SupportsDirectPlay;
        source["SupportsDirectStream"] = decision.SupportsDirectStream;
        source["SupportsTranscoding"] = decision.SupportsTranscoding;
        source.Remove("TranscodingUrl");
        source.Remove("DirectStreamUrl");
        source.Remove("Path");
        source.Remove("Container");
        source.Remove("Bitrate");
        source.Remove("Size");
        if (source.GetValueOrDefault("MediaStreams") is not Dictionary<string, object?>[] streams) return;
        var audio = streams.First(stream => Equals(stream.GetValueOrDefault("Type"), "Audio"));
        foreach (var key in new[] { "Codec", "BitRate", "SampleRate", "BitDepth", "Channels", "ChannelLayout", "DisplayTitle", "TimeBase" }) audio.Remove(key);
        if ((decision.Media ?? (decision.Supported ? Unknown : null)) is not { } media) return;
        var knownContainer = !string.IsNullOrWhiteSpace(media.Container) && !media.Container.Equals("unknown", StringComparison.OrdinalIgnoreCase);
        var knownCodec = !string.IsNullOrWhiteSpace(media.Codec) && !media.Codec.Equals("unknown", StringComparison.OrdinalIgnoreCase);
        if (knownContainer) source["Container"] = media.Container;
        if (knownCodec) audio["Codec"] = media.Codec;
        void Fact(string key, int? value) { if (value is > 0) audio[key] = value.Value; }
        Fact("BitRate", media.Bitrate);
        Fact("SampleRate", media.SampleRate);
        Fact("BitDepth", media.BitDepth);
        Fact("Channels", media.Channels);
        if (media.Bitrate is > 0) source["Bitrate"] = media.Bitrate.Value;
        if (decision.Size is > 0) source["Size"] = decision.Size.Value;
        if (!decision.Supported) return;
        // The song as it is only has to keep the app's own limits. Its measured rate isn't one: a source that doesn't
        // say its rate beforehand would then be converted.
        var limits = decision.SupportsTranscoding ? null : decision.Request ?? new();
        // A source that only learns its format while it fetches the song can turn out to have one the app doesn't play,
        // so that address names the formats the app does play.
        var plays = knownCodec ? null : PlayedFormats(limits?.Profiles);
        var parameters = new Dictionary<string, string?>
        {
            ["static"] = plays != null ? null : decision.SupportsTranscoding ? "false" : "true",
            ["Container"] = plays,
            ["EnableDirectPlay"] = decision.SupportsTranscoding ? "false" : null,
            ["EnableDirectStream"] = decision.SupportsTranscoding ? "false" : null,
            ["segmentContainer"] = decision.Hls ? "mp4" : null,
            ["TranscodingProtocol"] = decision.Hls ? "hls" : null,
            ["StartTimeTicks"] = decision.StartTimeTicks > 0 ? decision.StartTimeTicks.ToString(CultureInfo.InvariantCulture) : null,
            ["AudioCodec"] = knownCodec ? media.Codec : null,
            ["MaxStreamingBitrate"] = Text(limits == null ? media.Bitrate : limits.MaxBitrate),
            ["AudioSampleRate"] = Text(limits == null ? media.SampleRate : limits.SampleRate),
            ["MaxAudioSampleRate"] = Text(limits?.MaxSampleRate),
            ["AudioChannels"] = Text(limits == null ? media.Channels : limits.Channels),
            ["MaxAudioChannels"] = Text(limits?.MaxChannels),
            ["MaxAudioBitDepth"] = Text(limits == null ? media.BitDepth : limits.MaxBitDepth)
        };
        var url = QueryHelpers.AddQueryString(
            decision.Hls ? $"/Audio/{Uri.EscapeDataString(itemId)}/main.m3u8" :
                plays != null ? $"/Audio/{Uri.EscapeDataString(itemId)}/universal" :
                $"/Audio/{Uri.EscapeDataString(itemId)}/stream{(knownContainer ? "." + Uri.EscapeDataString(media.Container) : "")}", parameters);
        source[decision.SupportsTranscoding ? "TranscodingUrl" : "DirectStreamUrl"] = url;
        if (decision.SupportsTranscoding)
        {
            source["TranscodingContainer"] = media.Container;
            source["TranscodingSubProtocol"] = decision.Hls ? "hls" : "http";
        }
        // Protocol stays "File", as for a library song: "Http" means the song lives on another server, and Jellyfin's Android
        // TV app then doesn't play it.
        source["Path"] = url;

        static string? Text(long? value) => value?.ToString(CultureInfo.InvariantCulture);
    }

    private static string? PlayedFormats(IReadOnlyList<ProviderAudioProfile>? profiles) =>
        profiles is not { Count: > 0 } || profiles.Any(profile => profile.Containers.Length == 0) ? null
            : string.Join(',', profiles.SelectMany(profile => profile.Containers.SelectMany(container =>
                profile.Codecs.DefaultIfEmpty("").Select(codec => codec.Length == 0 ? container : $"{container}|{codec}"))).Distinct());
}
