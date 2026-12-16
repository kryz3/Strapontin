using System.Text.Json;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Téléchargements en affiches : état, rattachement torrent → fiche, regroupement, persistance.
public class DownloadsTests
{
    static Torrent T(string hash, string name, double progress = 0.5, string state = "downloading", long size = 100, long speed = 0, double added = 0) =>
        new(hash, name, progress, state, speed, 60, size, "/d", $"/d/{name}", added);

    static Media M(MediaKind kind, int id, string title, int? year = null) => new(id, kind, title) { Year = year, PosterPath = $"/p{id}.jpg" };

    [Fact]
    public void Phases()
    {
        Assert.Equal(DownloadPhase.Downloading, T("a", "x", state: "downloading").Phase());
        Assert.Equal(DownloadPhase.Waiting, T("a", "x", state: "stalledDL").Phase());
        Assert.Equal(DownloadPhase.Metadata, T("a", "x", progress: 0, state: "metaDL").Phase());
        Assert.Equal(DownloadPhase.Paused, T("a", "x", state: "stoppedDL").Phase());
        Assert.Equal(DownloadPhase.Paused, T("a", "x", state: "pausedDL").Phase());
        Assert.Equal(DownloadPhase.Queued, T("a", "x", state: "queuedDL").Phase());
        Assert.Equal(DownloadPhase.Checking, T("a", "x", state: "checkingDL").Phase());
        Assert.Equal(DownloadPhase.Error, T("a", "x", state: "error").Phase());
        Assert.Equal(DownloadPhase.Error, T("a", "x", state: "missingFiles").Phase());
        Assert.Equal(DownloadPhase.Done, T("a", "x", progress: 1, state: "uploading").Phase());
        Assert.Equal(DownloadPhase.Done, T("a", "x", progress: 1, state: "stoppedUP").Phase());
        // états Transmission traduits
        var s = TransmissionClient.State(0, 0.3, 0, 0);
        Assert.Equal(DownloadPhase.Paused, T("a", "x", state: s).Phase());
        Assert.Equal(DownloadPhase.Error, T("a", "x", state: TransmissionClient.State(4, 0.3, 0, 3)).Phase());
    }

    [Fact]
    public void GuessFromTorrentName()
    {
        Assert.Equal(new TorrentGuess(MediaKind.Movie, "Big Buck Bunny", null, null, null), TorrentGuess.Parse("Big Buck Bunny"));
        Assert.Equal("Sintel", TorrentGuess.Parse("Sintel.2010.1080p.mkv")?.Title);
        Assert.Equal(2010, TorrentGuess.Parse("Sintel.2010.1080p.mkv")?.Year);
        var s = TorrentGuess.Parse("The.Bear.S02.MULTi.1080p.WEB.H264-FW");
        Assert.Equal(MediaKind.Tv, s?.Kind);
        Assert.Equal(2, s?.Season);
        Assert.Equal("The Bear", s?.Title);
        var e = TorrentGuess.Parse("Shogun.2024.S01E03.1080p.WEB");
        Assert.Equal(MediaKind.Tv, e?.Kind);
        Assert.Equal(3, e?.Episode);
        // magnet sans métadonnées : le moteur montre l'empreinte en guise de nom
        Assert.Null(TorrentGuess.Parse("dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c"));
        Assert.Null(TorrentGuess.Parse(""));
    }

    [Fact]
    public void DisplayName()
    {
        Assert.Equal("Big Buck Bunny",
            new TorrentPayload.MagnetLink("magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c&dn=Big+Buck+Bunny&tr=udp%3A%2F%2Fx").DisplayName());
        Assert.Null(new TorrentPayload.MagnetLink("magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c").DisplayName());
        // .torrent minimal dont info.name = « a.mkv »
        var t = Convert.FromBase64String("ZDg6YW5ub3VuY2UxNDp1ZHA6Ly94OjEvYW5ubzEwOmNyZWF0ZWQgYnkzOmxlYzQ6aW5mb2Q2Omxlbmd0aGkxMmU0Om5hbWU1OmEubWt2MTI6cGllY2UgbGVuZ3RoaTE2Mzg0ZTY6cGllY2VzMjA6AQEBAQEBAQEBAQEBAQEBAQEBAQFlZQ==");
        Assert.Equal("a.mkv", new TorrentPayload.File(t, "autre.torrent").DisplayName());
        Assert.Equal("Sintel", new TorrentPayload.File("<html>"u8.ToArray(), "Sintel.torrent").DisplayName());
    }

    [Fact]
    public void BookLinksAndIdentification()
    {
        var book = new DownloadLinkBook();
        book.RecordManual("AAA");
        var t = T("aaa", "Big Buck Bunny");
        Assert.True(book.NeedsIdentification(t));
        // rien trouvé : on ne réessaie pas le même nom…
        book.Identified("aaa", "Big Buck Bunny", null, null, null);
        Assert.False(book.NeedsIdentification(t));
        // … mais un nouveau nom (métadonnées du magnet arrivées) relance l'identification
        Assert.True(book.NeedsIdentification(T("aaa", "Big.Buck.Bunny.2008.1080p")));
        book.Identified("aaa", "Big.Buck.Bunny.2008.1080p", M(MediaKind.Movie, 10378, "Big Buck Bunny"), null, null);
        Assert.Equal("movie:10378", book["AAA"]?.MediaKey);
        Assert.False(book.NeedsIdentification(t));

        // rattachement à la main : prioritaire, jamais écrasé par l'automatique
        book.Assign("aaa", M(MediaKind.Movie, 45745, "Sintel"));
        book.Identified("aaa", "zzz", M(MediaKind.Movie, 1, "Autre"), null, null);
        Assert.Equal("movie:45745", book["aaa"]?.MediaKey);

        // envoi depuis une fiche de l'indexeur
        book.Record("BBB", M(MediaKind.Tv, 136315, "The Bear"), null, 2, null, source: DownloadSource.Tracker);
        Assert.Equal("tv:136315", book["bbb"]?.MediaKey);
        Assert.Equal(2, book["bbb"]?.Season);
        Assert.False(book.NeedsIdentification(T("bbb", "The.Bear.S02")));
    }

    [Fact]
    public void SeedFromHistory()
    {
        var book = new DownloadLinkBook();
        book.Seed([new GrabRecord { FollowId = "movie:693134", InfoHash = "ABC", Release = "Dune", Date = Clock.Now },
                   new GrabRecord { FollowId = "", InfoHash = "def", Release = "brut", Date = Clock.Now }]);
        Assert.Equal("movie:693134", book["abc"]?.MediaKey);
        Assert.Null(book["def"]);
        Assert.Equal(["movie:693134"], book.KeysWithoutMedia);
        book.Fill(M(MediaKind.Movie, 693134, "Dune : Deuxième partie"));
        Assert.Equal("Dune : Deuxième partie", book["abc"]?.Media?.Title);
        Assert.Empty(book.KeysWithoutMedia);
    }

    [Fact]
    public void BoardGroupsBySeriesAndShowsUnmatched()
    {
        var book = new DownloadLinkBook();
        var bear = M(MediaKind.Tv, 136315, "The Bear");
        book.Record("s1", bear, null, 1, null, source: DownloadSource.Tracker);
        book.Record("s2", bear, null, 2, null, source: DownloadSource.Tracker);
        book.Record("m", M(MediaKind.Movie, 10378, "Big Buck Bunny"), null, null, null, source: DownloadSource.Manual);
        var ts = new[]
        {
            T("s1", "The.Bear.S01", progress: 1, state: "uploading", size: 1000, added: 1),
            T("s2", "The.Bear.S02", progress: 0.25, state: "downloading", size: 400, speed: 10, added: 2),
            T("m", "Big Buck Bunny", progress: 0.5, state: "stoppedDL", added: 3),
            T("x", "Inconnu.Total.2031.1080p", progress: 0.1, state: "error", added: 4),
        };
        var board = DownloadBoard.Build(ts, book);
        Assert.Equal(3, board.Count);
        var bearCard = board.First(e => e.Id == "tv:136315");
        // la saison finie ne fausse pas la progression : on suit la saison en cours
        Assert.Equal(0.25, bearCard.Progress, 3);
        Assert.Equal([2], bearCard.Seasons);
        Assert.Equal("Saison 2", bearCard.SeasonLabel);
        Assert.Equal(DownloadPhase.Downloading, bearCard.Phase);
        Assert.Equal(2, bearCard.Torrents.Count);
        Assert.Equal(["s2"], bearCard.CurrentHashes);

        var bbb = board.First(e => e.Id == "movie:10378");
        Assert.Equal(DownloadPhase.Paused, bbb.Phase);
        Assert.Equal("Big Buck Bunny", bbb.Title);

        // torrent sans fiche, en erreur : reste une carte (affiche générique), avec le titre deviné
        var unknown = board.First(e => e.Id == "dl:x");
        Assert.Null(unknown.MediaKey);
        Assert.Equal(DownloadPhase.Error, unknown.Phase);
        Assert.Equal("Inconnu Total", unknown.Title);
        Assert.Equal(2031, unknown.Year);
        // les plus récents d'abord
        Assert.Equal(["dl:x", "movie:10378", "tv:136315"], board.Select(e => e.Id));
    }

    [Fact]
    public void BoardSizeWeightedAndDone()
    {
        var book = new DownloadLinkBook();
        var m = M(MediaKind.Tv, 1, "Série");
        book.Record("a", m, null, 1, 1, source: DownloadSource.Tracker);
        book.Record("b", m, null, 1, 2, source: DownloadSource.Tracker);
        var ts = new[] { T("a", "Serie.S01E01", progress: 1.0, state: "downloading", size: 300),
                         T("b", "Serie.S01E02", progress: 0.0, state: "downloading", size: 100) };
        var e = DownloadBoard.Build(ts, book)[0];
        Assert.Equal(0.75, e.Progress, 3);
        Assert.Null(e.Episode);   // deux épisodes : pas de « S01E01 »
        Assert.Equal("Saison 1", e.SeasonLabel);

        var done = DownloadBoard.Build([T("a", "Serie.S01E01", progress: 1, state: "stalledUP")], book)[0];
        Assert.True(done.IsDone);
        Assert.Equal("S01E01", done.SeasonLabel);
    }

    /// Le carnet survit au redémarrage : encodé puis relu à l'identique, et tolérant aux champs absents.
    [Fact]
    public void Persistence()
    {
        var book = new DownloadLinkBook();
        book.Record("aaa", M(MediaKind.Movie, 10378, "Big Buck Bunny", 2008), null, null, null, source: DownloadSource.Manual);
        book.RecordManual("bbb");
        var data = JsonSerializer.Serialize(book, Json.Options);
        var back = JsonSerializer.Deserialize<DownloadLinkBook>(data, Json.Options)!;
        Assert.Equal(data, JsonSerializer.Serialize(back, Json.Options));
        Assert.Equal(2008, back["aaa"]?.Media?.Year);
        Assert.Equal(DownloadSource.Manual, back["bbb"]?.Source);
        // fichier minimal (autre version) : se relit quand même
        const string old = """{"links":{"ccc":{"hash":"ccc","mediaKey":"movie:5"}}}""";
        Assert.Equal("movie:5", JsonSerializer.Deserialize<DownloadLinkBook>(old, Json.Options)!["ccc"]?.MediaKey);
    }

    [Fact]
    public void Prune()
    {
        var book = new DownloadLinkBook();
        book.Links["old"] = new DownloadLink("old", added: Clock.Now - 30 * 86400);
        book.Links["new"] = new DownloadLink("new", added: Clock.Now);
        book.Links["kept"] = new DownloadLink("kept", added: Clock.Now - 30 * 86400);
        book.Prune(new HashSet<string> { "kept" });
        Assert.Equal(new HashSet<string> { "new", "kept" }, book.Links.Keys.ToHashSet());
    }

    [Fact]
    public void TrackerAvailabilityCounts()
    {
        static TorznabItem Item(string title, int cat, int? tmdb = null) =>
            new() { Title = title, Guid = title, Size = 1, Seeders = 5, Peers = 5, Grabs = 0, Categories = [cat], TmdbId = tmdb, DownloadFactor = 1 };
        var items = new[] { Item("Dune.Part.Two.2024.MULTi.2160p", 2000, 693134),
                            Item("Dune.Part.Two.2024.MULTi.1080p", 2000, 693134),
                            Item("Dune.1984.1080p", 2000, 841),
                            Item("Dune.Prophecy.S01.1080p", 5000) };
        Assert.Equal(2, TrackerAvailability.Count(items, MediaKind.Movie, 693134, "Dune : Deuxième partie", year: 2024));
        Assert.Equal(1, TrackerAvailability.Count(items, MediaKind.Movie, 841, "Dune", year: 1984));
        Assert.Equal(1, TrackerAvailability.Count(items, MediaKind.Tv, 90228, "Dune: Prophecy", year: 2024));
        Assert.Equal(0, TrackerAvailability.Count(items, MediaKind.Movie, 1, "Autre", year: 2000));
    }
}
