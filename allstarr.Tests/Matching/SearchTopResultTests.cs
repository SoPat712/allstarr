using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class SearchTopResultTests
{
    private static SearchTopCandidate Song(string title, string artist, int services = 1, string? album = null, bool own = false) =>
        new(SearchTopKind.Song, new(title, artist, album), own, services, Row: $"{title} - {artist}");

    private static SearchTopCandidate Album(string title, string artist, int services = 1, int? songs = null, bool own = false) =>
        new(SearchTopKind.Album, new(title, artist), own, services, songs, $"{title} - {artist}");

    private static SearchTopCandidate Artist(string name, int services = 1, bool own = false) =>
        new(SearchTopKind.Artist, new(name), own, services, Row: name);

    private static string? Pick(string query, SearchTopCandidate? proposed, SearchTopCandidate[]? songs = null,
        SearchTopCandidate[]? albums = null, SearchTopCandidate[]? artists = null) =>
        SearchTopResult.Pick(query, proposed, songs ?? [], albums ?? [], artists ?? [])?.Row as string;

    [Fact]
    public void AnArtistOnlyCalledWhatWasTypedDoesNotLeadOverTheSongPeopleKnow()
    {
        var stranger = Artist("Hotel California");
        SearchTopCandidate[] songs =
        [
            Song("Hotel California - 2013 Remaster", "Eagles", 5, "Hotel California"),
            Song("Hotel California (Live)", "Eagles", 3),
            Song("Hotel California", "Gipsy Kings", 2),
            Song("New Kid in Town", "Eagles", 4),
        ];

        Assert.Equal("Hotel California - 2013 Remaster - Eagles", Pick("hotel california", stranger, songs, artists: [stranger]));
    }

    [Fact]
    public void AnArtistLeadsWhenMostOfTheSongsFoundAreTheirs()
    {
        var queen = Artist("Queen", 5);
        SearchTopCandidate[] songs =
        [
            Song("Bohemian Rhapsody", "Queen", 5), Song("Don't Stop Me Now", "Queen", 5), Song("Under Pressure", "Queen, David Bowie", 4),
            Song("Queen", "Perfume Genius", 3),
        ];

        Assert.Equal("Queen", Pick("queen", queen, songs, artists: [queen, Artist("Queen Latifah", 4)]));
    }

    [Fact]
    public void TheListenersOwnArtistNeedsNoProofAndTheirOwnSongComesBeforeAStrangersName()
    {
        var own = Artist("Ivy", own: true);
        Assert.Equal("Ivy", Pick("ivy", Artist("Ivy", 3), [Song("ivy", "Taylor Swift", 4)], artists: [Artist("Ivy", 3), own]));

        var library = Song("ivy", "Taylor Swift", 4, own: true);
        Assert.Equal("ivy - Taylor Swift", Pick("ivy", Artist("Ivy", 3), [Song("Ivy", "Frank Ocean", 5), library], artists: [Artist("Ivy", 3)]));
    }

    [Fact]
    public void AnArtistWhoseNameIsOnlyTheStartOfWhatWasTypedDoesNotLead()
    {
        var fragment = Artist("Blind");
        SearchTopCandidate[] songs =
        [
            Song("Blinding Lights (Remix)", "The Weeknd, ROSALÍA", 4, "Blinding Lights (Remix)"),
            Song("Blinding Lights", "The Weeknd", 5, "After Hours"),
        ];

        Assert.Equal("Blinding Lights (Remix) - The Weeknd, ROSALÍA", Pick("blinding lights remix", fragment, songs, artists: [fragment]));
    }

    [Fact]
    public void ATitleTypedWithAGuestFindsTheSongOnMostServicesNotAnImitation()
    {
        SearchTopCandidate[] songs =
        [
            Song("Fortnight (Piano Rendition of Taylor Swift, Post Malone)", "The Lullabeats"),
            Song("Fortnight (feat. Post Malone) [Karaoke Version]", "Sing Along Band", 2),
            Song("Fortnight (feat. Post Malone)", "Taylor Swift", 5, "THE TORTURED POETS DEPARTMENT"),
            Song("Fortnight (feat. Post Malone) [Live]", "Taylor Swift", 5),
        ];

        Assert.Equal("Fortnight (feat. Post Malone) - Taylor Swift", Pick("fortnight post malone", songs[0], songs));
    }

    [Fact]
    public void ATitleTypedWithItsArtistTakesTheListenersOwnCopy()
    {
        SearchTopCandidate[] songs =
        [
            Song("Espresso", "Sabrina Carpenter", 5, "Short n' Sweet"),
            Song("Espresso", "Sabrina Carpenter", 1, "Short n' Sweet", own: true),
        ];

        Assert.Same(songs[1], SearchTopResult.Pick("espresso sabrina carpenter", songs[0], songs, [], []));
    }

    [Fact]
    public void AWholeAlbumPeopleKnowLeadsOverAStrangersSongOfItsTitle()
    {
        var rumours = Album("Rumours", "Fleetwood Mac", 5, 11);
        SearchTopCandidate[] songs = [Song("Rumours", "Gwen Bunn"), Song("Dreams", "Fleetwood Mac", 5, "Rumours")];
        SearchTopCandidate[] albums = [Album("Rumours", "Gwen Bunn", 1, 1), rumours];

        Assert.Equal("Rumours - Fleetwood Mac", Pick("rumours", Artist("Rumours"), songs, albums, [Artist("Rumours")]));
    }

    [Fact]
    public void AMisspelledArtistIsTheOneWhoseSongsWereFound()
    {
        var meant = Artist("Olivia Rodrigo", 5);
        SearchTopCandidate[] songs =
        [
            Song("drivers license", "Olivia Rodrigo", 5), Song("good 4 u", "Olivia Rodrigo", 5), Song("vampire", "Olivia Rodrigo", 5),
        ];

        Assert.Equal("Olivia Rodrigo", Pick("olivia rodrgio", Artist("Olivia Rodrgo"), songs, artists: [Artist("Olivia Rodrgo"), meant]));
    }

    [Theory]
    [InlineData("qwzxkjv plmokn")]
    [InlineData("zzxq")]
    public void LettersThatAreInNoNameHaveNoTopResult(string query) =>
        Assert.Null(Pick(query, Song("Q-Dogz", "Key Glock"), [Song("Q-Dogz", "Key Glock"), Song("Zzz", "Qveen Herby")]));

    [Fact]
    public void APastedLinkKeepsWhatItNames()
    {
        var named = Song("Dreams", "Fleetwood Mac");
        Assert.Same(named, SearchTopResult.Pick("https://music.example.com/track/42", named, [Song("Track", "Example")], [], []));
    }

    [Theory]
    [InlineData("P!nk", "pink")]
    [InlineData("A$AP Rocky", "asap rocky")]
    [InlineData("Beyoncé", "beyonce")]
    [InlineData("Don’t Stop Believin'", "dont stop believin")]
    [InlineData("AC/DC", "ac dc")]
    [InlineData("夜に駆ける", "夜に駆ける")]
    public void WordsReadSignsAndAccentsAsTheyAreTyped(string text, string words) =>
        Assert.Equal(words, string.Join(' ', SearchTopResult.Words(text)));

    [Fact]
    public void AVersionNoteIsReadApartFromTheTitle()
    {
        var name = new SearchTopName("Smooth Criminal - 2012 Remaster", "Michael Jackson");
        Assert.Equal(("smooth criminal 2012 remaster", "smooth criminal", true), (name.Title, name.BaseTitle, name.IsPlainVersion));
        Assert.Empty(name.VersionWords);

        var live = new SearchTopName("Under Pressure (Live at Wembley) [feat. David Bowie]", "Queen");
        Assert.False(live.IsPlainVersion);
        Assert.Equal(["david", "bowie"], live.Guests);
        Assert.True(new SearchTopName("Umbrella (In the Style of Rihanna)", "Karaoke Stars").IsImitation);
    }
}
