using System.Buffers.Text;
using System.Text;

namespace allstarr.Core.Capabilities;

/// <summary>
/// Some services name an artist without giving an id for them, and an app that lists artists by id then shows none. The
/// stand-in id carries the name, so opening it finds the service's own artist of exactly that name. Older stand-ins held
/// only a hash of the name and can't be opened.
/// </summary>
public static class ProviderArtistCreditId
{
    private const string Kind = "credit:";
    private const string Prefix = Kind + "n.";

    /// <summary>The stand-in for a name, or null for one that is too long for an id.</summary>
    public static string? For(string name) =>
        Encoding.UTF8.GetByteCount(name) <= 300 ? Prefix + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(name)) : null;

    /// <summary>Whether an app's artist id holds a stand-in, old or new, rather than an id the service gave.</summary>
    public static bool IsStandIn(string itemId) => itemId.Contains("-artist-" + Kind, StringComparison.Ordinal);

    /// <summary>The name a stand-in carries, or null for any other id.</summary>
    public static string? Name(string id)
    {
        if (!id.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try { return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(id.AsSpan(Prefix.Length))); }
        catch (FormatException) { return null; }
    }
}
