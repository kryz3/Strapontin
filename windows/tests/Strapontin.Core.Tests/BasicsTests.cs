using System.Text.Json.Nodes;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Bibliothèque sans images (0.1.1) : les affiches et fonds absents du disque doivent être retéléchargés.
public class ArtworkTests
{
    static string Url(string kind, Media m) => $"/cache/{kind}/{m.Key}.jpg";

    [Fact]
    public void MissingFilesAreListedForDownload()
    {
        var a = new Media(1, MediaKind.Movie, "A") { PosterPath = "/a.jpg", BackdropPath = "/a-fond.jpg" };
        var b = new Media(2, MediaKind.Tv, "B") { PosterPath = "/b.jpg", BackdropPath = "/b-fond.jpg" };
        var present = new HashSet<string> { "/cache/posters/movie:1.jpg", "/cache/backdrops/movie:1.jpg", "/cache/posters/tv:2.jpg" };
        var todo = Artwork.MissingFor([a, b], m => Url("posters", m), m => Url("backdrops", m), present.Contains);
        Assert.Equal([new Artwork.Missing("/b-fond.jpg", "w1280", Url("backdrops", b))], todo);
    }

    [Fact]
    public void NothingToFetchWithoutTMDbImage()
    {
        var m = new Media(3, MediaKind.Movie, "Sans image");   // pas d'affiche ni de fond sur TMDb
        Assert.Empty(Artwork.MissingFor([m], x => Url("p", x), x => Url("b", x), _ => false));
    }
}

public class CatalogSearchTests
{
    [Fact]
    public void FoldIgnoresAccentsAndCase()
    {
        Assert.Equal("shogun", CatalogSearch.Fold("Shōgun"));
        Assert.Contains(CatalogSearch.Fold("amelie"), CatalogSearch.Fold("Le Fabuleux Destin d'Amélie Poulain"));
    }

    [Fact]
    public void ExactTitleFirst()
    {
        static TMDbSearchResult R(int id, string t, MediaKind k) => new(id, k, t, null, "", null);
        var tmdb = new[] { R(1, "Shogun Cop", MediaKind.Movie), R(2, "Baby Cart : Shogun", MediaKind.Movie), R(3, "Shōgun", MediaKind.Tv), R(4, "Shogun's Ninja", MediaKind.Movie) };
        Assert.Equal([3, 1, 4, 2], CatalogSearch.Rank(tmdb, "shogun").Select(r => r.Id));
    }
}

public class FilenameParserTests
{
    static ParsedName P(string path, string? root = null) => FilenameParser.Parse(path, root);

    [Fact]
    public void MovieRelease()
    {
        var r = P("/Films/Inception.2010.1080p.BluRay.x265-GRP.mkv");
        Assert.False(r.IsEpisode);
        Assert.Equal("Inception", r.Title);
        Assert.Equal(2010, r.Year);
        Assert.Equal("1080p · Blu-ray · HEVC", r.Quality);
    }

    [Fact]
    public void MovieWithSpacesAndParens()
    {
        var r = P("/Films/Le Fabuleux Destin d'Amélie Poulain (2001).mkv");
        Assert.Equal("Le Fabuleux Destin d'Amélie Poulain", r.Title);
        Assert.Equal(2001, r.Year);
    }

    [Fact]
    public void YearInTitle()
    {
        Assert.Equal("1917", P("/Films/1917.2019.2160p.mkv").Title);
        Assert.Equal(2019, P("/Films/1917.2019.2160p.mkv").Year);
        Assert.Equal("2001 A Space Odyssey", P("/Films/2001.A.Space.Odyssey.1968.mkv").Title);
    }

    [Fact]
    public void MovieWithoutYear()
    {
        var r = P("/Films/Amelie.MULTi.1080p.WEB-DL.mkv");
        Assert.Equal("Amelie", r.Title);
        Assert.Null(r.Year);
    }

    [Fact]
    public void HDRRemux()
    {
        var q = P("/Films/Dune.Part.Two.2024.2160p.UHD.BluRay.REMUX.HDR.HEVC.TrueHD.Atmos-GRP.mkv").Quality ?? "";
        Assert.Contains("4K", q);
        Assert.Contains("Remux", q);
        Assert.Contains("HDR", q);
    }

    [Fact]
    public void Episode()
    {
        var r = P("/Séries/The Bear/Saison 2/The.Bear.S02E03.1080p.WEB.mkv", "/Séries");
        Assert.True(r.IsEpisode);
        Assert.Equal("The Bear", r.Title);
        Assert.Equal(2, r.Season);
        Assert.Equal(3, r.Episode);
    }

    [Fact]
    public void EpisodeNamedOnlyByNumber()
    {
        var r = P("/Séries/Breaking Bad/Season 1/E05.mkv", "/Séries");
        Assert.True(r.IsEpisode);
        Assert.Equal("Breaking Bad", r.Title);
        Assert.Equal(1, r.Season);
        Assert.Equal(5, r.Episode);
    }

    [Fact]
    public void EpisodeWithoutShowInName()
    {
        var r = P("/Séries/Severance/S01E01.mkv", "/Séries");
        Assert.Equal("Severance", r.Title);
        Assert.Equal(1, r.Episode);
    }

    [Fact]
    public void WindowsPaths()
    {
        var r = P(@"D:\Séries\The Bear\Saison 2\The.Bear.S02E03.1080p.WEB.mkv", @"D:\Séries");
        Assert.True(r.IsEpisode);
        Assert.Equal("The Bear", r.Title);
        Assert.Equal(2, r.Season);
    }

    [Fact]
    public void SamplesIgnored()
    {
        Assert.False(FilenameParser.IsVideo("/x/Movie.2020.sample.mkv", 1000));
        Assert.True(FilenameParser.IsVideo("/x/Movie.2020.mkv", 1000));
        Assert.False(FilenameParser.IsVideo("/x/Movie.2020.nfo"));
    }

    [Fact]
    public void Grouping()
    {
        var a = new MediaFile("/S/A/S01E01.mkv", "/S", 1, 0, P("/S/Show/S01E01.mkv", "/S"));
        var b = new MediaFile("/S/A/S01E02.mkv", "/S", 1, 0, P("/S/Show/S01E02.mkv", "/S"));
        var items = LibraryItem.Build([b, a], new Dictionary<string, Media>());
        Assert.Single(items);
        Assert.Equal([1, 2], items[0].Files.Select(f => f.Episode));
    }
}

/// Filmographie d'une personne (page acteur).
public class PeopleTests
{
    static JsonObject Credit(int id, string type, string title, string date, bool poster = true, int[]? genres = null)
    {
        var r = new JsonObject
        {
            ["id"] = id, ["media_type"] = type, [type == "movie" ? "title" : "name"] = title,
            [type == "movie" ? "release_date" : "first_air_date"] = date,
            ["genre_ids"] = new JsonArray((genres ?? []).Select(g => (JsonNode)g).ToArray()),
        };
        if (poster) r["poster_path"] = $"/{id}.jpg";
        return r;
    }

    [Fact]
    public void FilmographyDedupesSortsAndSkipsTalkShows()
    {
        var list = new List<JsonObject>
        {
            Credit(1, "movie", "Ancien", "2010-05-01"),
            Credit(2, "tv", "Série", "2018-01-01"),
            Credit(2, "tv", "Série", "2018-01-01"),          // rôle récurrent : une seule fois
            Credit(3, "tv", "Talk-show", "2020-01-01", genres: [10767]),
            Credit(4, "movie", "À venir", ""),
            Credit(5, "movie", "Récent", "2024-03-01"),
            Credit(6, "movie", "Sans affiche", "2015-01-01", poster: false),
        };
        var f = TMDbClient.Filmography(list);
        Assert.Equal(["À venir", "Récent", "Série", "Ancien"], f.Select(x => x.Title));
        Assert.Equal(MediaKind.Tv, f.First(x => x.Title == "Série").Kind);
    }

    [Fact]
    public void PeopleParsing()
    {
        var p = TMDbClient.People([new JsonObject
        {
            ["id"] = 9, ["name"] = "Jane Doe", ["profile_path"] = "/j.jpg", ["known_for_department"] = "Acting",
            ["known_for"] = new JsonArray(new JsonObject { ["title"] = "Film A" }, new JsonObject { ["name"] = "Série B" }),
            ["popularity"] = 12.5,
        }]);
        Assert.Equal(["Film A", "Série B"], p[0].KnownFor);
        Assert.Equal("Acting", p[0].Department);
    }
}

/// Page ouverte sur une entrée qui change d'identifiant : elle suit la nouvelle fiche.
public class RedirectTests
{
    static MediaFile File(string path, string? key) =>
        new(path, "/f", 1, 0, new ParsedName(false, "Zorglub", 2019, null, null, null)) { MediaKey = key };

    [Fact]
    public void CorrectionRedirectsToNewFiche()
    {
        var sintel = new Media(45745, MediaKind.Movie, "Sintel");
        var before = LibraryItem.Build([File("/f/z.mkv", null)], new Dictionary<string, Media>());
        Assert.Equal("u:movie:zorglub:2019", before[0].Id);
        var after = LibraryItem.Build([File("/f/z.mkv", sintel.Key)], new Dictionary<string, Media> { [sintel.Key] = sintel });
        Assert.Equal(new Dictionary<string, string> { ["u:movie:zorglub:2019"] = "movie:45745" }, LibraryItem.Redirects(before, after));
    }

    [Fact]
    public void DeletedHasNoRedirectAndUnchangedIgnored()
    {
        var m = new Media(1, MediaKind.Movie, "A");
        var before = LibraryItem.Build([File("/f/a.mkv", m.Key), File("/f/z.mkv", null)], new Dictionary<string, Media> { [m.Key] = m });
        var after = LibraryItem.Build([File("/f/a.mkv", m.Key)], new Dictionary<string, Media> { [m.Key] = m });
        Assert.Empty(LibraryItem.Redirects(before, after));
    }

    [Fact]
    public void SplitGoesToMajority()
    {
        var a = new Media(1, MediaKind.Movie, "A");
        var b = new Media(2, MediaKind.Movie, "B");
        var before = LibraryItem.Build([File("/f/1.mkv", null), File("/f/2.mkv", null), File("/f/3.mkv", null)], new Dictionary<string, Media>());
        var after = LibraryItem.Build([File("/f/1.mkv", a.Key), File("/f/2.mkv", b.Key), File("/f/3.mkv", b.Key)],
                                      new Dictionary<string, Media> { [a.Key] = a, [b.Key] = b });
        Assert.Equal("movie:2", LibraryItem.Redirects(before, after)["u:movie:zorglub:2019"]);
    }
}

public class OpenSubtitlesTests
{
    [Fact]
    public void ParseAndRank()
    {
        const string json = """
        {"data":[
         {"attributes":{"language":"en","release":"Show.S04E20.720p","download_count":900,"files":[{"file_id":1,"file_name":"a.srt"}]}},
         {"attributes":{"language":"fr","release":"Show.S04E20.VOSTFR","download_count":50,"ai_translated":true,"files":[{"file_id":2}]}},
         {"attributes":{"language":"fr","release":"Show.S04E20.FRENCH","download_count":10,"files":[{"file_id":3}]}},
         {"attributes":{"language":"fr","files":[]}}
        ]}
        """;
        var r = OpenSubtitlesClient.Rank(OpenSubtitlesClient.ParseSearch(json), ["fr", "en"]);
        Assert.Equal([3, 2, 1], r.Select(x => x.Id));      // français humain, puis traduit par machine, puis anglais
        Assert.True(r[1].MachineTranslated);
    }
}

public class ScrambleTests
{
    /// Même brouillage que scripts/bundle.sh (XOR « strapontin » + base64), aller-retour avec une clé factice.
    [Fact]
    public void RoundTrip()
    {
        var scrambled = Scramble.Encode("cle-factice-123");
        Assert.Equal("cle-factice-123", Scramble.Decode(scrambled));
        Assert.DoesNotContain("factice", scrambled);
    }

    /// Une clé brouillée par le script Python du Mac se relit ici.
    [Fact]
    public void MatchesMacScript()
    {
        var k = "cle-factice-123"u8.ToArray();
        var s = "strapontin"u8.ToArray();
        var py = Convert.ToBase64String(k.Select((c, i) => (byte)(c ^ s[i % s.Length])).ToArray());
        Assert.Equal(py, Scramble.Encode("cle-factice-123"));
    }
}

public class VolumeIconTests
{
    [Fact]
    public void MutedShowsSlashedSpeakerWhateverTheVolume()
    {
        Assert.Equal(VolumeLevel.Muted, VolumeIcon.Level(100, true));   // le bug : ondes affichées son coupé
        Assert.Equal(VolumeLevel.High, VolumeIcon.Level(100, false));
        Assert.Equal(VolumeLevel.Medium, VolumeIcon.Level(50, false));
        Assert.Equal(VolumeLevel.Low, VolumeIcon.Level(20, false));
        Assert.Equal(VolumeLevel.Muted, VolumeIcon.Level(0, false));
    }
}
