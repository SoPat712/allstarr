using System.Text.Json.Serialization;
using allstarr.Models.Domain;

namespace allstarr.Models.Search;

/// <summary>
/// Search result combining local and external results
/// </summary>
public class SearchResult
{
    public List<Song> Songs { get; set; } = new();
    public List<Album> Albums { get; set; } = new();
    public List<Artist> Artists { get; set; } = new();

    /// <summary>A service searched automatically failed, or was still at work when the search answered.</summary>
    [JsonIgnore]
    public bool Incomplete { get; set; }
}
