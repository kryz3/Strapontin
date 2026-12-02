using System.Text.Json;
using System.Text.Json.Nodes;
using Strapontin.Core;
using Xunit;
using static Strapontin.Core.Tests.Make;

namespace Strapontin.Core.Tests;

/// Séries épisode par épisode : requête, filtrage, rattachement, état d'une ligne, boutons de saison.
public class EpisodesTests
{
    const string Today = "2026-11-22";

    static EpisodeStatus Status(int e, HashSet<EpisodeKey>? owned = null, List<EpisodeTransfer>? transfers = null, bool sending = false,
                                int? versions = 3, bool pack = true, string? air = "2026-01-01") =>
        EpisodeRules.Status(1, e, owned ?? [], transfers ?? [], sending, versions, pack, air, Today);

    static IntRange R(int a, int b) => new(a, b);

    // noms de releases réels

    [Fact]
    public void EpisodeVersusPack()
    {
        var e3 = ReleaseInfo.Parse("Shogun.2024.S01E03.MULTi.1080p.WEB.H265-FW");
        Assert.True(e3.IsRelease(1, 3));
        Assert.False(e3.IsRelease(1, 4));
        Assert.False(e3.IsRelease(2, 3));
        var pack = ReleaseInfo.Parse("Shogun 2024 S01 MULTi 1080p WEB H264-FW");
        Assert.True(pack.IsSeasonPack);
        Assert.Null(pack.Episodes);
        Assert.False(pack.IsRelease(1, 3));
    }

    [Fact]
    public void FourDigitEpisodeIsNotTruncated()
    {
        var i = ReleaseInfo.Parse("One Piece S01E1128 VOSTFR 1080p WEB x264 AAC -Tsundere-Raws (CR)");
        Assert.Equal(1128, i.Episode);
        Assert.False(i.IsRelease(1, 112));
        Assert.Equal(1128, File("/s/One.Piece.S01E1128.mkv").Episode);
    }

    [Theory]
    [InlineData("Serie.S01E01E02.MULTi.1080p", 1, 2)]
    [InlineData("Serie S01E01-E02 MULTi", 1, 2)]
    [InlineData("Serie.S01E01-02.MULTi", 1, 2)]
    [InlineData("Serie S01E01 & E02 MULTi", 1, 2)]
    [InlineData("Serie.S01E03-1080p.MULTi", 3, 3)]
    [InlineData("Serie.S01E03.1080p.x264-FW", 3, 3)]
    [InlineData("Serie.S01E03.5.1.MULTi", 3, 3)]
    [InlineData("Taratata.S26E03.2026.11.20.FRENCH", 3, 3)]
    public void MultiEpisodeRanges(string name, int lo, int hi) => Assert.Equal(R(lo, hi), ReleaseInfo.Parse(name).Episodes);

    [Fact]
    public void YearAfterSeasonSeparatesHomonyms()
    {
        var f = new Follow(new Media(126308, MediaKind.Tv, "Shōgun") { Year = 2024 });
        Assert.Equal(1980, ReleaseInfo.Parse("Shogun.S01.1980.MULTi.1080p.Bluray").Year);
        Assert.False(AutoGrab.Matches(Item("Shogun.S01.1980.MULTi.1080p.Bluray"), f));
        Assert.True(AutoGrab.Matches(Item("Shogun.2024.S01.MULTi.1080p.WEB"), f));
        Assert.True(AutoGrab.Matches(Item("Shogun.S01.MULTi.1080p.WEB"), f));
    }

    [Fact]
    public void RemakeIsNotOfferedForTheOriginal()
    {
        var f = new Follow(new Media(37854, MediaKind.Tv, "One Piece") { Year = 1999 });
        Assert.False(AutoGrab.Matches(Item("One.Piece.2023.S01E01.VOSTFR.WEB.1080p.DDP5.1.x264"), f));
        Assert.True(AutoGrab.Matches(Item("One.Piece.S01E01.MULTi.576p.DVDRip"), f));
        // saison 2 : l'année de diffusion de la saison tranche
        Assert.False(EpisodeRules.YearFits(2023, 1999, ["2001-03-21", "2001-12-30"]));
        Assert.True(EpisodeRules.YearFits(2026, 2021, ["2026-11-22"]));
        Assert.True(EpisodeRules.YearFits(2021, 2021, ["2026-11-22"]));
        Assert.True(EpisodeRules.YearFits(null, 1999, ["2001-03-21"]));
        Assert.True(EpisodeRules.YearFits(2023, 1999, []));
    }

    // requête

    [Fact]
    public async Task EpisodeSearchRequest()
    {
        var h = RecordingHandler.Torznab();
        var c = new TorznabClient("https://exemple.invalid/api/torznab", "k", handler: h);
        await c.SearchTV("Shogun", ["Shōgun"], 1, 3, "tt2788316", 392573);
        var searches = h.Queries.Where(q => q.GetValueOrDefault("t") == "tvsearch").ToList();
        Assert.Equal(4, searches.Count);   // TVDB, IMDb, deux titres
        Assert.All(searches, q => { Assert.Equal("1", q["season"]); Assert.Equal("3", q["ep"]); });
        Assert.Equal(["392573"], searches.Where(q => q.ContainsKey("tvdbid")).Select(q => q["tvdbid"]));
        Assert.Equal(["tt2788316"], searches.Where(q => q.ContainsKey("imdbid")).Select(q => q["imdbid"]));
        Assert.Equal(new HashSet<string> { "Shogun", "Shōgun" }, searches.Where(q => q.ContainsKey("q")).Select(q => q["q"]).ToHashSet());
    }

    [Fact]
    public void TMDbEpisodeFields()
    {
        var d = (JsonObject)JsonNode.Parse("""
        {"episodes":[{"episode_number":3,"name":"Demain","overview":"Résumé","still_path":"/s.jpg","air_date":"2024-03-05",
          "runtime":57,"vote_average":8.2,
          "crew":[{"job":"Director","name":"A"},{"job":"Writer","name":"B"},{"job":"Teleplay","name":"B"},{"job":"Editor","name":"C"}]}]}
        """)!;
        var e = TMDbClient.Episodes(d)[3];
        Assert.Equal("2024-03-05", e.AirDate);
        Assert.Equal(57, e.Runtime);
        Assert.Equal(8.2, e.Rating);
        Assert.Equal(["A"], e.Directors!);
        Assert.Equal(["B"], e.Writers!);
    }

    // rattachement

    [Fact]
    public void LinkPlacesTorrentOnEpisodeAndSurvivesRestart()
    {
        var book = new DownloadLinkBook();
        var m = new Media(126308, MediaKind.Tv, "Shōgun");
        book.Assign("AAA", m, 1, 3);
        var back = JsonSerializer.Deserialize<DownloadLinkBook>(JsonSerializer.Serialize(book, Json.Options), Json.Options)!;
        var t = EpisodeTransfer.Make(Torrent("aaa", "Big Buck Bunny"), back["aaa"]);
        Assert.NotNull(t);
        Assert.True(t.Covers(1, 3));
        Assert.False(t.Covers(1, 4));
        var card = DownloadBoard.Build([Torrent("aaa", "Big Buck Bunny")], back)[0];
        Assert.Equal("tv:126308", card.Id);
        Assert.Equal("S01E03", card.SeasonLabel);

        book.Assign("AAA", new Media(10378, MediaKind.Movie, "Big Buck Bunny"));
        Assert.Null(book["aaa"]?.Episode);
    }

    [Fact]
    public void TransferFromNameOnly()
    {
        Assert.Equal(R(5, 5), EpisodeTransfer.Make(Torrent("a", "The.Bear.S02E05.MULTi.1080p"), null)?.Episodes);
        Assert.True(EpisodeTransfer.Make(Torrent("a", "The.Bear.S02.MULTi.1080p"), null)?.IsPack);
        Assert.Null(EpisodeTransfer.Make(Torrent("a", "Big Buck Bunny"), null));
    }

    [Fact]
    public void FinishedFilesArePlacedOnEpisode()
    {
        var one = File("/s/Big Buck Bunny.mp4");
        Assert.Equal(new Dictionary<string, EpisodeKey> { [one.Path] = new(1, 3) }, EpisodeRules.Placement([one], 1, 3));
        MediaFile a = File("/s/Serie.S01E01.mkv"), b = File("/s/Serie.S01E02.mkv"), extra = File("/s/Bonus.mkv");
        Assert.Equal(new Dictionary<string, EpisodeKey> { [a.Path] = new(1, 1), [b.Path] = new(1, 2) },
                     EpisodeRules.Placement([a, b, extra], 1, null));
    }

    [Fact]
    public void OwnedCountsDoubleEpisodeFile() =>
        Assert.Equal(new HashSet<EpisodeKey> { new(1, 1), new(1, 2), new(1, 5) },
                     EpisodeRules.Owned([File("/s/Serie.S01E01E02.mkv"), File("/s/Serie.S01E05.mkv")]));

    // état d'une ligne

    [Fact]
    public void RowGoesFromDownloadToPlay()
    {
        var link = new DownloadLink("h", "tv:1", season: 1) { Episode = 3 };
        var running = EpisodeTransfer.Make(Torrent("h", "x", progress: 0.4), link)!;
        var done = EpisodeTransfer.Make(Torrent("h", "x", progress: 1, state: "uploading"), link)!;
        Assert.Equal(new EpisodeStatus.Available(3), Status(3));
        Assert.Equal(new EpisodeStatus.Sending(), Status(3, sending: true));
        Assert.Equal(new EpisodeStatus.Downloading("h", 0.4, DownloadPhase.Downloading, false), Status(3, transfers: [running]));
        Assert.Equal(new EpisodeStatus.Available(3), Status(4, transfers: [running]));
        Assert.Equal(new EpisodeStatus.Arriving(), Status(3, transfers: [done]));
        Assert.Equal(new EpisodeStatus.Owned(), Status(3, owned: [new(1, 3)], transfers: [done]));
        Assert.Equal(new EpisodeStatus.Available(3), Status(3, transfers: []));   // annulé : Télécharger revient
    }

    [Fact]
    public void PackCoversEveryEpisodeOfItsSeason()
    {
        var pack = EpisodeTransfer.Make(Torrent("p", "Serie.S01.MULTi.1080p"), null)!;
        Assert.Equal(new EpisodeStatus.Downloading("p", 0.4, DownloadPhase.Downloading, true), Status(7, transfers: [pack]));
        Assert.Equal(new HashSet<EpisodeKey> { new(1, 0) }, EpisodeTransfer.Occupied([pack]));
    }

    [Fact]
    public void QuietStates()
    {
        Assert.Equal(new EpisodeStatus.Upcoming(), Status(1, versions: 0, air: "2026-12-24"));
        Assert.Equal(new EpisodeStatus.Available(2), Status(1, versions: 2, air: "2026-11-23"));
        Assert.Equal(new EpisodeStatus.InSeasonPack(), Status(1, versions: 0));
        Assert.Equal(new EpisodeStatus.Unavailable(), Status(1, versions: 0, pack: false));
        Assert.Equal(new EpisodeStatus.Unknown(), Status(1, versions: null));
    }

    // saison

    [Fact]
    public void SeasonPlanButtons()
    {
        EpisodeStatus Av(int n) => new EpisodeStatus.Available(n);
        var none = new SeasonPlan(new Dictionary<int, EpisodeStatus> { [1] = Av(2), [2] = Av(2) }, true, false, new HashSet<int> { 1, 2 });
        Assert.True(none.OfferPack);
        Assert.Empty(none.Missing);

        var noPack = new SeasonPlan(new Dictionary<int, EpisodeStatus> { [1] = Av(2), [2] = Av(1), [3] = new EpisodeStatus.Upcoming() }, false, false, new HashSet<int> { 1, 2 });
        Assert.Equal([1, 2], noPack.Missing);
        Assert.True(noPack.MissingFirst);

        var few = new SeasonPlan(new Dictionary<int, EpisodeStatus> { [1] = new EpisodeStatus.Owned(), [2] = new EpisodeStatus.Owned(), [3] = Av(4) }, true, false, new HashSet<int> { 3 });
        Assert.True(few.MissingFirst);

        var many = new Dictionary<int, EpisodeStatus> { [1] = new EpisodeStatus.Owned() };
        for (var e = 2; e <= 10; e++) many[e] = Av(2);
        var m = new SeasonPlan(many, true, false, Enumerable.Range(2, 9).ToHashSet());
        Assert.True(m.OfferPack);
        Assert.False(m.MissingFirst);
        Assert.Equal(Enumerable.Range(2, 9), m.Missing);

        var busy = new SeasonPlan(new Dictionary<int, EpisodeStatus> { [1] = new EpisodeStatus.Downloading("h", 0, DownloadPhase.Downloading, false), [2] = Av(1) },
                                  true, true, new HashSet<int> { 2 });
        Assert.False(busy.OfferPack);
        Assert.Equal([2], busy.Missing);
    }

    [Fact]
    public void PicksDoNotOverlap() =>
        Assert.Equal([R(1, 2), R(3, 3)], SeasonPlan.Picks([1, 2, 3], [R(1, 2), R(1, 1), R(2, 3), R(3, 3)], r => r));

    // suivi automatique

    [Fact]
    public void AutoGrabSkipsWhatIsAlreadyDownloading()
    {
        var f = new Follow(new Media(7, MediaKind.Tv, "Serie"));
        var items = new[] { "Serie.S01E02.MULTi.1080p", "Serie.S01E03E04.MULTi.1080p", "Serie.S01E03.MULTi.720p", "Serie.S01E05.MULTi.1080p" }
            .Select(t => Item(t, 7)).ToList();
        var moving = new[] { Torrent("a", "Serie.S01E02.VOSTFR.720p"), Torrent("b", "Serie.S01E04.VOSTFR.720p") }
            .Select(t => EpisodeTransfer.Make(t, null)).OfType<EpisodeTransfer>();
        var d = AutoGrab.Decide(items, [f], new Dictionary<string, HashSet<EpisodeKey>> { [f.Id] = EpisodeTransfer.Occupied(moving) },
                                new HashSet<string>(), [], new GrabPreferences());
        Assert.Equal([3, 5], d.Select(x => x.Info.Episode));
        Assert.Equal(R(3, 3), d[0].Info.Episodes);
    }
}
