using System.Net.Sockets;
using System.Text.Json;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// « Mes préférences » et choix par titre : téléchargement, streaming, lecteur, titres similaires.
public class PreferencesTests
{
    static TorznabItem Item(string title, double gb = 2, int seeders = 20, int? tmdbId = null, int cat = 2000) =>
        new() { Title = title, Guid = title, Size = (long)(gb * 1_073_741_824), Categories = [cat], Seeders = seeders, TmdbId = tmdbId };

    static string? Best(IEnumerable<TorznabItem> items, GrabPreferences p) => ReleasePicker.Best(items, p, null, _ => true)?.Item.Title;

    static readonly string[] Films = ["Film.2020.MULTi.1080p.WEB.x264-A", "Film.2020.VOSTFR.1080p.WEB.x264-B", "Film.2020.MULTi.2160p.WEB.x265-C"];

    [Fact]
    public void Defaults()
    {
        var m = new MyPreferences();
        Assert.Equal(LanguagePref.VF, m.Language);
        Assert.Equal(QualityChoice.FullHD, m.Quality);
        Assert.Equal(4, m.MaxMovieGB);
        Assert.Equal(2, m.MaxEpisodeGB);
    }

    [Fact]
    public void LanguageDrivesDownloads()
    {
        var items = Films.Select(f => Item(f)).ToList();
        var mine = new MyPreferences();
        Assert.Equal(Films[0], Best(items, new GrabPreferences().Applying(mine, null)));
        mine.Language = LanguagePref.VOSTFR;
        Assert.Equal(Films[1], Best(items, new GrabPreferences().Applying(mine, null)));
        // le choix fait pour ce titre passe avant
        Assert.Equal(Films[1], Best(items, new GrabPreferences().Applying(new MyPreferences(), new TitleChoice { Language = LanguagePref.VOSTFR })));
    }

    [Fact]
    public void QualityAndSizesFromPreferences()
    {
        var items = Films.Select(f => Item(f)).ToList();
        Assert.Equal(Films[2], Best(items, new GrabPreferences().Applying(new MyPreferences(), new TitleChoice { Quality = QualityChoice.UhdIfAvailable })));
        // un film de 6 Go dépasse les 4 Go par défaut
        var big = new[] { Item("Film.2020.MULTi.1080p.BluRay.x264-D", gb: 6), Item("Film.2020.MULTi.720p.WEB.x264-E", gb: 1.5) };
        Assert.Equal("Film.2020.MULTi.720p.WEB.x264-E", Best(big, new GrabPreferences().Applying(new MyPreferences(), null)));
        var noLimit = new MyPreferences { MaxMovieGB = 0 };
        Assert.Equal("Film.2020.MULTi.1080p.BluRay.x264-D", Best(big, new GrabPreferences().Applying(noLimit, null)));
    }

    [Fact]
    public void EpisodeSizeLimit()
    {
        var eps = new[] { Item("Show.S01E01.MULTi.1080p.WEB.x264-A", gb: 3), Item("Show.S01E01.MULTi.720p.WEB.x264-B", gb: 1) };
        Assert.Equal("Show.S01E01.MULTi.720p.WEB.x264-B", Best(eps, new GrabPreferences().Applying(new MyPreferences(), null)));
    }

    [Fact]
    public void MigrationKeepsSearchLanguage()
    {
        Assert.Equal(LanguagePref.VOSTFR, LanguagePrefExt.Migrated([ReleaseLanguage.Vostfr, ReleaseLanguage.Multi]));
        Assert.Equal(LanguagePref.VF, LanguagePrefExt.Migrated([ReleaseLanguage.Multi, ReleaseLanguage.Vff]));
        Assert.Equal(LanguagePref.VF, LanguagePrefExt.Migrated(new GrabPreferences().Languages));
    }

    [Fact]
    public void PlayerCodes()
    {
        Assert.StartsWith("fre", LanguagePref.VF.AudioCodes());
        Assert.Equal("forced", LanguagePref.VF.SubsWithMatchingAudio());   // VF : pas de sous-titres sur l'audio français, sauf forcés
        Assert.StartsWith("eng", LanguagePref.VOSTFR.AudioCodes());
        Assert.Equal("fre,fra,fr", LanguagePref.VOSTFR.SubtitleCodes());
        Assert.Equal("", LanguagePref.VO.SubtitleCodes());
    }

    [Fact]
    public void StreamOrderCountryPrefix()
    {
        string[] names = ["IT| How I Met Your Mother", "SW| How I Met Your Mother", "FR| How I Met Your Mother",
                          "AR| How I Met Your Mother", "EN| How I Met Your Mother"];
        List<string> Order(LanguagePref l) => StreamRank.Order(names, x => x, x => x, l, QualityChoice.FullHD);
        Assert.Equal("FR| How I Met Your Mother", Order(LanguagePref.VF)[0]);
        Assert.Equal("EN| How I Met Your Mother", Order(LanguagePref.VF)[1]);   // l'anglais avant les autres langues
        Assert.Equal("AR| How I Met Your Mother", Order(LanguagePref.VOSTFR)[^1]);
        string[] labels = ["Streaming · 🇮🇹", "Streaming · 🇫🇷"];
        Assert.Equal("Streaming · 🇫🇷", StreamRank.Order(labels, x => x, x => x, LanguagePref.VF, QualityChoice.FullHD)[0]);
    }

    [Fact]
    public void StreamOrderLanguageThenQuality()
    {
        string[] names = ["FR| Film 4K VOSTFR", "FR| Film FHD MULTI", "FR| Film HD VF", "FR| Film FHD VOSTFR", "FR| Film 4K MULTI"];
        List<string> Order(LanguagePref l, QualityChoice q, string? pinned = null) => StreamRank.Order(names, x => x, x => x, l, q, pinned);
        Assert.Equal("FR| Film FHD MULTI", Order(LanguagePref.VF, QualityChoice.FullHD)[0]);   // VF 1080p : pas la 4K VOSTFR
        Assert.Equal("FR| Film 4K MULTI", Order(LanguagePref.VF, QualityChoice.UhdIfAvailable)[0]);
        Assert.Equal(["FR| Film FHD VOSTFR", "FR| Film 4K VOSTFR"], Order(LanguagePref.VOSTFR, QualityChoice.FullHD).Take(2));
        Assert.Equal("FR| Film HD VF", Order(LanguagePref.VF, QualityChoice.FullHD, "FR| Film HD VF")[0]);   // la version choisie pour ce titre d'abord
    }

    [Fact]
    public void StreamLanguageDetection()
    {
        Assert.Equal(ReleaseLanguage.Vostfr, StreamRank.LanguageOf("FR| Pioneer One VOSTFR"));
        Assert.Equal(ReleaseLanguage.Multi, StreamRank.LanguageOf("Film (2020) MULTi 1080p"));
        Assert.Equal(ReleaseLanguage.Vff, StreamRank.LanguageOf("Film TRUEFRENCH"));
        Assert.Null(StreamRank.LanguageOf("FR| Sintel"));
        Assert.Null(StreamRank.LanguageOf("Vivre"));   // pas de « vf » dans un mot
    }

    [Fact]
    public void AutoGrabUsesTitleLanguage()
    {
        var f = new Follow(new Media(1, MediaKind.Movie, "Film") { Year = 2020 });
        var items = Films.Select(t => Item(t, tmdbId: 1)).ToList();
        var general = new GrabPreferences().Applying(new MyPreferences(), null);
        var none = new Dictionary<string, HashSet<EpisodeKey>>();
        var d1 = AutoGrab.Decide(items, [f], none, new HashSet<string>(), [], general);
        Assert.Equal(Films[0], d1[0].Item.Title);
        var d2 = AutoGrab.Decide(items, [f], none, new HashSet<string>(), [], general,
                                 languages: new Dictionary<string, List<ReleaseLanguage>> { [f.Id] = LanguagePref.VOSTFR.ReleaseOrder() });
        Assert.Equal(Films[1], d2[0].Item.Title);   // Ma liste : la langue choisie pour ce titre
    }

    [Fact]
    public void TitleChoiceEmpty()
    {
        Assert.True(new TitleChoice().IsEmpty);
        Assert.False(new TitleChoice { Source = TitleChoice.SourceKind.Stream }.IsEmpty);
        var data = JsonSerializer.Serialize(new TitleChoice { Language = LanguagePref.VOSTFR, StreamVersion = "Full HD · VOSTFR" }, Json.Options);
        Assert.Equal("Full HD · VOSTFR", JsonSerializer.Deserialize<TitleChoice>(data, Json.Options)!.StreamVersion);
        Assert.Contains("\"VOSTFR\"", data);   // même valeur que sur Mac
    }

    [Fact]
    public void SimilarTitlesMerge()
    {
        static TMDbPick P(int id, double vote = 7, int votes = 500, string? poster = "/p.jpg") =>
            new(id, MediaKind.Movie, $"T{id}", 2020, "", poster, null, [], vote, votes, 1);
        var outp = SimilarTitles.Merge([P(1), P(2), P(3), P(9, poster: null)], [P(2), P(4), P(5, vote: 4), P(6, votes: 3), P(7)],
                                       "movie:1", new HashSet<string> { "movie:3" });
        Assert.Equal([2, 4, 7], outp.Select(p => p.TmdbId));
    }
}

/// Qualité voulue (Réglages › Téléchargements), qualité gardée d'une série, taille maximale d'un épisode.
public class QualityTests
{
    static TorznabItem Item(string title, double gb = 2, int seeders = 20) =>
        new() { Title = title, Guid = title, Size = (long)(gb * 1_073_741_824), Categories = [5000], Seeders = seeders };

    static string? Pick(IEnumerable<TorznabItem> titles, GrabPreferences prefs, SeriesStyle? style = null) =>
        ReleasePicker.Best(titles, prefs, style, _ => true)?.Item.Title;

    static readonly string[] Choices =
    [
        "Show.S01E01.MULTi.720p.WEB.H264-A",
        "Show.S01E01.MULTi.1080p.WEB.H264-B",
        "Show.S01E01.MULTi.1080p.BluRay.x264-C",
        "Show.S01E01.MULTi.2160p.WEB.H265-D",
    ];

    [Fact]
    public void QualityChoiceDrivesResolution()
    {
        var p = new GrabPreferences();
        var items = Choices.Select(c => Item(c)).ToList();
        p.Quality = QualityChoice.Hd720;
        Assert.Equal(Choices[0], Pick(items, p));
        p.Quality = QualityChoice.FullHD;                      // pas de 4K quand on veut du 1080p
        Assert.Contains("1080p", Pick(items, p));
        p.Quality = QualityChoice.UhdIfAvailable;
        Assert.Equal(Choices[3], Pick(items, p));
        Assert.Contains("1080p", Pick(items.Take(3), p));      // 4K absente : la meilleure suivante
    }

    [Fact]
    public void SeriesKeepsItsQualityAndSource()
    {
        var style = SeriesStyle.From(["Show.S01E01.1080p.BluRay.x264-C.mkv", "Show.S01E02.1080p.BluRay.x264-C.mkv"]);
        Assert.Equal(new SeriesStyle(1080, "bluray"), style);
        var p = new GrabPreferences { Quality = QualityChoice.FullHD };
        Assert.Equal(Choices[2], Pick(Choices.Select(c => Item(c)), p, style));   // BluRay, comme les autres
        p.MatchExisting = false;
        Assert.NotNull(Pick(Choices.Select(c => Item(c)), p, style));
    }

    [Fact]
    public void MaxEpisodeSizeSkipsBigEpisodesButNotPacks()
    {
        var p = new GrabPreferences { MaxEpisodeGB = 3 };
        Assert.Null(Pick([Item("Show.S01E01.MULTi.1080p.WEB.H264-B", gb: 5)], p));
        Assert.NotNull(Pick([Item("Show.S01.MULTi.1080p.WEB.H264-B", gb: 30)], p));
    }

    [Fact]
    public void PerSeriesOverride()
    {
        var p = new GrabPreferences();
        Assert.Equal(2160, p.Overriding(QualityChoice.UhdIfAvailable).MaxResolution);
        Assert.Equal(QualityChoice.FullHD, p.Overriding(null).Quality);
        Assert.Equal(1080, p.MaxResolution);   // l'original n'a pas bougé
    }

    [Fact]
    public void OldSavedPreferencesStillLoad()
    {
        const string old = """{"resolution":2160,"maxResolution":2160,"languages":["MULTi"],"minSeeders":3,"maxSizeGB":0,"avoidWords":["cam"]}""";
        var p = JsonSerializer.Deserialize<GrabPreferences>(old, Json.Options)!;
        Assert.Equal(QualityChoice.UhdIfAvailable, p.Quality);
        Assert.Equal(3, p.MinSeeders);
        Assert.True(p.MatchExisting);
        Assert.Equal([ReleaseLanguage.Multi], p.Languages);
    }

    [Fact]
    public void SavedPreferencesRoundTrip()
    {
        var p = new GrabPreferences { Quality = QualityChoice.Hd720, MaxEpisodeGB = 2 };
        var back = JsonSerializer.Deserialize<GrabPreferences>(JsonSerializer.Serialize(p, Json.Options), Json.Options)!;
        Assert.Equal(QualityChoice.Hd720, back.Quality);
        Assert.Equal(720, back.Resolution);
        Assert.Equal(2, back.MaxEpisodeGB);
    }

    [Fact]
    public void SeriesQualityBeatsExistingEpisodes()
    {
        var f = new Follow(new Media(7, MediaKind.Tv, "Show"));
        var items = Choices.Select(t => Item(t) with { TmdbId = 7 }).ToList();
        var style = new SeriesStyle(720, "web");
        string? Decided() => AutoGrab.Decide(items, [f], new Dictionary<string, HashSet<EpisodeKey>>(), new HashSet<string>(), [],
                                             new GrabPreferences(), new Dictionary<string, SeriesStyle> { [f.Id] = style }).FirstOrDefault()?.Item.Title;
        Assert.Equal(Choices[0], Decided());          // comme les épisodes déjà là : 720p WEB
        f.Quality = QualityChoice.UhdIfAvailable;
        Assert.Equal(Choices[3], Decided());          // qualité choisie pour la série : 4K
    }
}

/// États de Transmission traduits dans le vocabulaire de qBittorrent (affiché par `Torrent.StateLabel`).
public class TransmissionTests
{
    [Fact]
    public void States()
    {
        Assert.Equal("stoppedDL", TransmissionClient.State(0, 0.4, 0, 0));
        Assert.Equal("stoppedUP", TransmissionClient.State(0, 1, 0, 0));
        Assert.Equal("checkingDL", TransmissionClient.State(2, 0.4, 0, 0));
        Assert.Equal("metaDL", TransmissionClient.State(4, 0, 0, 0));
        Assert.Equal("stalledDL", TransmissionClient.State(4, 0.3, 0, 0));
        Assert.Equal("downloading", TransmissionClient.State(4, 0.3, 1000, 0));
        Assert.Equal("uploading", TransmissionClient.State(6, 1, 0, 0));
        Assert.Equal("error", TransmissionClient.State(4, 0.3, 1000, 3));
        // un torrent terminé et en partage compte comme fini (rescan de la bibliothèque)
        var t = new Torrent("a", "x", 1, TransmissionClient.State(6, 1, 0, 0), 0, 0, 1, "/", "/x", 0);
        Assert.True(t.IsDone);
        Assert.Equal("Terminé · partage", t.StateLabel);
    }

    /// Empreinte calculée depuis le .torrent ou le magnet : sert à suivre la progression sur la fiche.
    [Fact]
    public void InfoHash()
    {
        var t = Convert.FromBase64String("ZDg6YW5ub3VuY2UxNDp1ZHA6Ly94OjEvYW5ubzEwOmNyZWF0ZWQgYnkzOmxlYzQ6aW5mb2Q2Omxlbmd0aGkxMmU0Om5hbWU1OmEubWt2MTI6cGllY2UgbGVuZ3RoaTE2Mzg0ZTY6cGllY2VzMjA6AQEBAQEBAQEBAQEBAQEBAQEBAQFlZQ==");
        const string h = "d24475fbedc50adeabc6d1e0c582233b61b65bf4";
        Assert.Equal(h, new TorrentPayload.File(t, "a.torrent").InfoHash());
        Assert.Equal(h, new TorrentPayload.MagnetLink("magnet:?xt=urn:btih:D24475FBEDC50ADEABC6D1E0C582233B61B65BF4&dn=a").InfoHash());
        Assert.Equal(h, new TorrentPayload.MagnetLink("magnet:?xt=urn:btih:2JCHL67NYUFN5K6G2HQMLARDHNQ3MW7U").InfoHash());
        Assert.Null(new TorrentPayload.File("<html>"u8.ToArray(), "x").InfoHash());
    }

    /// Démon absent : erreur claire, pas de blocage.
    [Fact]
    public async Task Unreachable()
    {
        var c = new TransmissionClient("a", "b", "http://127.0.0.1:1/transmission/rpc");
        var e = await Assert.ThrowsAsync<TransmissionException>(() => c.Version());
        Assert.Equal(TransmissionException.Unreachable().Message, e.Message);
    }
}

/// Port déjà pris : le moteur ne lance pas de second démon.
public class LocalPortTests
{
    [Fact]
    public void Listening()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        Assert.True(LocalPort.IsListening(port));
        l.Stop();
        Assert.False(LocalPort.IsListening(port));
    }
}
