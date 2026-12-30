using System.Text.Json.Serialization;
using allstarr.Models.Domain;
using allstarr.Core.Music;

namespace allstarr.Models.Search;

public class SearchResult
{
    public List<Song> Songs { get; set; } = new();
    public List<Album> Albums { get; set; } = new();
    public List<Artist> Artists { get; set; } = new();

    /// <summary>A service searched automatically failed, or was still at work when the search answered.</summary>
    [JsonIgnore]
    public bool Incomplete { get; set; }

    /// <summary>Everything one service listed, in its own order, when this is one service's answer.</summary>
    [JsonIgnore]
    internal SearchListing? Listing { get; set; }

    /// <summary>What the services make of the search between them, when this is their joined answer.</summary>
    [JsonIgnore]
    internal SearchReading? Reading { get; set; }
}
