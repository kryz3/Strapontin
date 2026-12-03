using System.Diagnostics;
using System.Text;
using Strapontin.Core;
using Xunit;
using A = Strapontin.Core.LiveWatchdog.Action;

namespace Strapontin.Core.Tests;

/// Playlists M3U, recherche des chaînes, guide XMLTV, surveillance du direct.
public class IPTVTests
{
    const string Playlist = """
    #EXTM3U url-tvg="https://guide.exemple/epg.xml"
    #EXTINF:-1 tvg-id="arte.fr" tvg-name="ARTE" tvg-logo="https://logo.exemple/arte.png" group-title="Généralistes" tvg-chno="7",ARTE HD
    https://live.exemple/arte.m3u8
    #EXTINF:-1 tvg-id="france5.fr" group-title="Généralistes, info",France 5
    https://live.exemple/f5.m3u8
    #EXTVLCOPT:http-user-agent=Truc
    #EXTINF:-1 tvg-id="arte.fr" group-title="Généralistes",ARTE (secours)
    https://backup.exemple/arte.m3u8
    #EXTINF:-1 tvg-name="Dune (2021)" group-title="VOD | Films",Dune (2021)
    https://srv.exemple/movie/u/p/123.mkv
    #EXTINF:-1 group-title="Séries TV",The Bear S01 E02
    https://srv.exemple/series/u/p/456.mp4
    #EXTINF:0,Sans attributs
    http://radio.exemple/stream
    """;

    [Fact]
    public void ParsesAttributesKindsAndNumbers()
    {
        var r = M3UParser.Parse(Playlist, "p1");
        Assert.Equal("https://guide.exemple/epg.xml", r.GuideUrl);
        Assert.Equal(6, r.Entries.Count);
        var arte = r.Entries[0];
        Assert.Equal("ARTE HD", arte.Name);
        Assert.Equal("https://logo.exemple/arte.png", arte.Logo);
        Assert.Equal(7, arte.Number);
        Assert.Equal(IPTVKind.Live, arte.Kind);
        Assert.Equal("Généralistes, info", r.Entries[1].Group);          // virgule dans les guillemets
        Assert.NotEqual(r.Entries[0].Id, r.Entries[2].Id);               // même tvg-id : deux entrées distinctes
        Assert.Equal(IPTVKind.Movie, r.Entries[3].Kind);
        Assert.Equal(IPTVKind.Series, r.Entries[4].Kind);
        Assert.Equal("Autres", r.Entries[5].Group);
    }

    [Fact]
    public void CrlfPlaylistParsesTheSame()
    {
        var r = M3UParser.Parse(Playlist.Replace("\n", "\r\n"), "p1");
        Assert.Equal(6, r.Entries.Count);
        Assert.Equal("https://live.exemple/arte.m3u8", r.Entries[0].Url);
        Assert.Equal("ARTE HD", r.Entries[0].Name);
    }

    [Fact]
    public void BigPlaylistParsesQuickly()
    {
        var sb = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i < 30_000; i++) sb.Append($"#EXTINF:-1 tvg-id=\"c{i}\" group-title=\"G{i % 40}\",Chaîne {i}\nhttp://x/{i}.ts\n");
        var sw = Stopwatch.StartNew();
        var r = M3UParser.Parse(sb.ToString());
        Assert.Equal(30_000, r.Entries.Count);
        // machines de CI partagées : une marge large
        Assert.True(sw.Elapsed.TotalSeconds < (Environment.GetEnvironmentVariable("CI") != null ? 12 : 5));
        var index = new IPTVSearchIndex(r.Entries);
        sw.Restart();
        index.Search("chaine 2999");
        Assert.True(sw.Elapsed.TotalSeconds < 0.5);
    }

    [Fact]
    public void SearchToleratesAccentsPrefixesTyposAndNumbers()
    {
        var index = new IPTVSearchIndex(M3UParser.Parse(Playlist).Entries);
        Assert.Equal("ARTE HD", index.Search("arte")[0].Name);
        Assert.Equal("France 5", index.Search("FRANCE")[0].Name);
        Assert.Equal("France 5", index.Search("fra")[0].Name);          // préfixe
        Assert.Equal("France 5", index.Search("frnace 5")[0].Name);     // une faute
        Assert.Equal("ARTE HD", index.Search("7")[0].Name);             // numéro de chaîne
        Assert.Equal(3, index.Search("generalistes").Count);            // nom du groupe, sans accent
        Assert.Equal(IPTVKind.Movie, index.Search("dune", new HashSet<IPTVKind> { IPTVKind.Movie })[0].Kind);
    }

    [Fact]
    public void XMLTVNowAndNext()
    {
        const string xml = """
        <tv><programme start="20261125200000 +0000" stop="20261125210000 +0000" channel="ARTE.fr"><title>Avant</title></programme>
        <programme start="20261125210000 +0000" stop="20261125223000 +0000" channel="arte.fr"><title>Film du soir</title><desc>Un film.</desc></programme>
        <programme start="20261125223000 +0000" stop="20261125233000 +0000" channel="arte.fr"><title>Documentaire</title></programme></tv>
        """;
        var at = ProgramGuide.Date("20261125213000 +0000")!.Value;
        var g = ProgramGuide.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), at.AddDays(-1), at.AddDays(1));
        var nn = g.NowNext("ARTE.fr", at);
        Assert.Equal("Film du soir", nn.Now?.Title);
        Assert.Equal("Un film.", nn.Now?.Detail);
        Assert.Equal("Documentaire", nn.Next?.Title);
    }

    // surveillance du direct

    static List<(double T, A Action)> Run(LiveWatchdog w, double from, double to, Func<double, double?> position, double cache = 0, bool failed = false)
    {
        var outp = new List<(double, A)>();
        for (var t = from; t <= to; t += 0.5)
            if (w.Observe(new(t, position(t), CacheSeconds: cache, Failed: failed)) is { } a) outp.Add((t, a));
        return outp;
    }

    [Fact]
    public void HealthyStreamIsLeftAlone() => Assert.Empty(Run(new LiveWatchdog(), 0, 60, t => t));

    [Fact]
    public void FreezeTriggersGradedRecoveryWithBackoff()
    {
        var w = new LiveWatchdog { HasAlternate = true };
        Run(w, 0, 10, t => t);
        // figé à 10 s, avec des données en réserve
        var actions = Run(w, 10.5, 40, _ => 10, cache: 3);
        Assert.Equal([A.SeekToLive, A.AlternateSource, A.Reload, A.AlternateSource], actions.Select(a => a.Action).Take(4));
        Assert.InRange(actions[0].T, 15.5 - 0.6, 15.5 + 0.6);           // après 5 s sans progression
        Assert.True(actions[2].T - actions[1].T >= 2);                   // les essais s'espacent
        Assert.True(w.IsRecovering);
    }

    [Fact]
    public void RecoveryIsMeasuredAndLadderResets()
    {
        var w = new LiveWatchdog();
        Run(w, 0, 10, t => t);
        Run(w, 10.5, 18, _ => 10);
        Assert.True(w.IsRecovering);
        Run(w, 18.5, 25, t => t);                                       // ça repart
        Assert.False(w.IsRecovering);
        Assert.NotNull(w.LastRecovery);
    }

    [Fact]
    public void ErrorsSkipSeekAndGiveUpEventually()
    {
        var w = new LiveWatchdog { MaxAttempts = 4, Backoff = [0, 1, 1, 1] };
        var actions = Run(w, 0, 30, _ => null, failed: true);
        Assert.Equal(A.Reload, actions[0].Action);                      // erreur HTTP : rouvrir, pas se recaler
        Assert.Equal(4, actions.Count(a => a.Action != A.GiveUp));
        Assert.Equal(A.GiveUp, actions[^1].Action);
    }

    [Fact]
    public void EndOfStreamWhilePausedIsRepaired()
    {
        // le lecteur se met en pause tout seul au bout du flux (erreur 503 sur la liste) : ce n'est pas une pause voulue
        var w = new LiveWatchdog();
        Run(w, 0, 10, t => t);
        Assert.Equal(A.Reload, w.Observe(new(10.5, 10, UserPaused: false, Ended: true)));
        w.Opened(10.5);
        var t = 11.0;
        A? next = null;
        while (t < 30 && next == null) { next = w.Observe(new(t, null, Failed: true)); t += 0.5; }
        Assert.Equal(A.Reload, next);
        Assert.True(t < 13);                                            // pas d'attente de démarrage après une erreur
    }

    [Fact]
    public void UserPauseIsNotAFreeze()
    {
        var w = new LiveWatchdog();
        Run(w, 0, 10, t => t);
        for (var t = 10.5; t < 60; t += 0.5) Assert.Null(w.Observe(new(t, 10, UserPaused: true)));
    }

    [Fact]
    public void LiveOptionsCarryReconnectAndHeaders()
    {
        var o = LiveOptions.Mpv("UA", "https://r.exemple/").GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Value);
        Assert.Contains("reconnect_streamed=1", o["stream-lavf-o"]);
        Assert.Equal("UA", o["user-agent"]);
        Assert.Equal("https://r.exemple/", o["referrer"]);
        // sans User-Agent saisi : celui d'un lecteur courant (les serveurs coupent les clients inconnus)
        var d = LiveOptions.Mpv(null, null).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Value);
        Assert.Equal(LiveOptions.DefaultUserAgent, d["user-agent"]);
    }
}

/// Catalogue à la demande : comptes Xtream, réponses de l'API, titres bruités.
public class XtreamTests
{
    [Fact]
    public void AccountFromPlaylistURL()
    {
        var a = XtreamAccount.FromPlaylistUrl("http://srv.exemple:8080/get.php?username=u1&password=p1&type=m3u_plus&output=ts");
        Assert.Equal(new XtreamAccount("http://srv.exemple:8080", "u1", "p1"), a);
        Assert.Null(XtreamAccount.FromPlaylistUrl("https://exemple/liste.m3u"));
        Assert.Equal("http://srv.exemple:8080/movie/u1/p1/12.mkv", a?.MovieUrl(12, "mkv"));
    }

    [Fact]
    public void ParsesMoviesSeriesAndEpisodes()
    {
        var account = new XtreamAccount("http://s", "u", "p");
        var cats = XtreamParser.Categories("""[{"category_id":"3","category_name":"Films FR"}]""");
        var movies = XtreamParser.Movies("""[{"stream_id":12,"name":"FR | Dune (2021) [MULTI]","stream_icon":"http://i/d.jpg","category_id":"3","container_extension":"mkv","rating":"7.8","tmdb":"438631"}]""",
                                         account, cats);
        Assert.Equal("Films FR", movies[0].Category);
        Assert.Equal(438631, movies[0].TmdbId);
        Assert.Equal("http://s/movie/u/p/12.mkv", movies[0].Url);
        Assert.Equal(2021, movies[0].Year);
        var eps = XtreamParser.Episodes("""{"episodes":{"2":[{"id":"900","episode_num":3,"title":"Trois","container_extension":"mp4","info":{"plot":"…"}}],"1":[{"id":"800","episode_num":1,"title":"Un"}]}}""",
                                        account);
        Assert.Equal(["Un", "Trois"], eps.Select(e => e.Title));
        Assert.Equal("http://s/series/u/p/900.mp4", eps[^1].Url);
    }

    [Fact]
    public void CleansNoisyTitles()
    {
        Assert.Equal("Dune", VODTitle.Clean("FR | Dune (2021) [MULTI] 4K"));
        Assert.Equal("Le Comte de Monte-Cristo", VODTitle.Clean("|VF| Le Comte de Monte-Cristo - 2024"));
        Assert.Equal(2023, VODTitle.Year("Oppenheimer (2023) HD"));
    }
}

public class IPTVCountryTests
{
    static string? D(string group, string name = "Chaîne", string? tvg = null, string? id = null) => IPTVCountry.Detect(tvg, group, name, id);

    [Theory]
    [InlineData("FR | Sport", "FR")]
    [InlineData("|FR| Cinéma", "FR")]
    [InlineData("FR: Généraliste", "FR")]
    [InlineData("[FR] Info", "FR")]
    [InlineData("FR - Jeunesse", "FR")]
    [InlineData("FRANCE FHD", "FR")]
    [InlineData("VIP | FRANCE SPORT", "FR")]
    [InlineData("UK | Entertainment", "GB")]
    [InlineData("USA Network", "US")]
    [InlineData("DE: Sport", "DE")]
    [InlineData("Italia", "IT")]
    [InlineData("Belgique", "BE")]
    [InlineData("🇵🇹 Desporto", "PT")]
    [InlineData("VOD FRANCE Action", "FR")]
    [InlineData("VOD UK | Action", "GB")]
    [InlineData("VOD DE: Drame", "DE")]
    [InlineData("VIP |FR| Sport", "FR")]
    public void ProviderPrefixes(string group, string country) => Assert.Equal(country, D(group));

    [Fact]
    public void GroupTitles()
    {
        foreach (var g in new[] { "FR | Cinéma", "|FR| Cinéma", "FRANCE Cinéma", "FR: Cinéma", "VIP FRANCE | Cinéma" })
            Assert.True(IPTVCountry.GroupTitle(g) == "Cinéma", g);
        Assert.Equal("Sport", IPTVCountry.GroupTitle("Sport"));
        Assert.Equal("France 2 Régions", IPTVCountry.GroupTitle("France 2 Régions"));
    }

    [Fact]
    public void Regions()
    {
        Assert.Equal("ARAB", D("AR | MBC"));
        Assert.Equal("EXYU", D("EX-YU | Sport"));
        Assert.Equal("LATAM", D("LATINO | Deportes"));
        Assert.Equal("Arabe", IPTVCountry.Label("ARAB"));
        Assert.Equal("🇫🇷", IPTVCountry.Flag("FR"));
        Assert.Equal("France", IPTVCountry.Label("FR"));
    }

    [Fact]
    public void NameTvgCountryAndTvgId()
    {
        Assert.Equal("FR", D("Sport", "FR: beIN Sports 1"));
        Assert.Equal("GB", D("Sport", "Sky", tvg: "gb"));
        Assert.Equal("FR", D("Généraliste", "TF1", id: "TF1.fr"));
        Assert.Equal("FR", D("Généraliste", "France 2"));
    }

    [Fact]
    public void NoFalseCountries()
    {
        Assert.Null(D("Sport"));
        Assert.Null(D("Sport | TV"));
        Assert.Null(D("VOD | Films"));
        Assert.Null(D("Démos publiques", "Apple BipBop", id: "bipbop"));
        Assert.Null(D("Divers", "BE IN SPORT 1"));
        Assert.Null(D("Divers", "TF1 HD"));
        Assert.Null(D("Divers", "Canal+ Sport"));
        Assert.Null(D("Divers", "M6", id: "m6.tv"));
    }

    [Fact]
    public void ThemedLiveGroupsStayLive()
    {
        const string m3u = """
        #EXTM3U
        #EXTINF:-1 group-title="FR | Cinéma",Canal+ Cinéma
        http://x/live/u/p/1.ts
        #EXTINF:-1 group-title="UK | Séries",Sky Showcase
        http://x/u/p/2
        #EXTINF:-1 group-title="FR | Films",Ciné+ Frisson
        http://x/hls/3.m3u8
        #EXTINF:-1 group-title="VOD | FR | Action",Film (2020)
        http://x/u/p/4
        """;
        Assert.Equal([IPTVKind.Live, IPTVKind.Live, IPTVKind.Live, IPTVKind.Movie], M3UParser.Parse(m3u, "p").Entries.Select(e => e.Kind));
    }

    [Fact]
    public void ParserFillsCountry() =>
        Assert.Equal("FR", M3UParser.Parse("#EXTM3U\n#EXTINF:-1 tvg-id=\"tf1.fr\" group-title=\"FR | Généraliste\",TF1\nhttp://x/1.ts\n", "p").Entries[0].Country);
}

public class ChannelNameTests
{
    static ChannelName.Parsed P(string s) => ChannelName.Parse(s);

    [Fact]
    public void CanalPlusSpellingsShareOneKey()
    {
        foreach (var r in new[] { "FR| CANAL+ SPORT HD", "Canal Plus Sport FHD", "CANAL+SPORT", "FR: C+ Sport", "|FR| Canal + Sport ᴴᴰ",
                                  "[FR] CANAL+ SPORT (backup)", "FR - Canal+ Sport 4K", "canal+ sport" })
            Assert.True(P(r).Key == "canal plus sport", $"{r} → {P(r).Key}");
        Assert.Equal("Canal+ Sport", P("FR| CANAL+ SPORT HD").Display);
        Assert.Equal("canal plus sport", ChannelName.SearchKey("canal + sport"));
        Assert.Equal("canal plus", ChannelName.SearchKey("canal plus"));
    }

    [Fact]
    public void RelatedChannelsStayApart()
    {
        var keys = new[] { "Canal+", "Canal+ Sport", "Canal+ Sport 360", "beIN Sports 1", "beIN Sports 2", "France 3", "France 3 Alpes" }
            .Select(n => P(n).Key).ToHashSet();
        Assert.Equal(7, keys.Count);
        Assert.Equal("Canal+ Sport 360", P("CANAL+SPORT 360").Display);
    }

    [Fact]
    public void QualityAndBackup()
    {
        Assert.Equal(ChannelQuality.Fhd, P("FR| TF1 FHD").Quality);
        Assert.Equal(ChannelQuality.Hd, P("TF1ᴴᴰ").Quality);
        Assert.Equal("tf1", P("TF1ᴴᴰ").Key);
        Assert.Equal("m6", P("M6HD").Key);
        Assert.Equal(ChannelQuality.Uhd, P("UK: Sky Sports F1 UHD").Quality);
        Assert.Equal(ChannelQuality.Uhd, P("TF1 4K HEVC").Quality);
        Assert.True(P("FR: TF1 (backup)").Backup);
        Assert.Equal("tf1", P("FR: TF1 (backup)").Key);
        Assert.Equal(ChannelQuality.Sd, P("FR| TF1 SD").Quality);
        Assert.Equal(ChannelQuality.Unknown, P("TF1").Quality);
    }

    [Fact]
    public void NumbersAndAliases()
    {
        Assert.Equal("bein sports 1", P("beIN Sports One").Key);
        Assert.Equal("bein sports 1", P("BEIN SPORT 1 HD").Key);
        Assert.Equal("beIN Sports 1", P("BEIN SPORT 1 HD").Display);
        Assert.Equal("tf1", P("TF 1").Key);
        Assert.Equal("france 2", P("France 2").Key);
        Assert.Equal("France 2", P("FRANCE 2 FHD").Display);
        Assert.Equal("franceinfo", P("France Info").Key);
        Assert.Equal("rocky 2", P("Rocky II").Key);
        Assert.Equal("BFM TV", P("BFMTV").Display);
        Assert.Equal("L'Équipe", P("L'ÉQUIPE HD").Display);
        Assert.Equal("arts et culture", P("Arts & Culture").Key);
    }

    [Fact]
    public void CountryPrefixIsStrippedButNotFrance2()
    {
        Assert.Equal("FR", P("FR| TF1").Country);
        Assert.Equal("BBC One", P("VIP | UK | BBC ONE HD").Display);
        Assert.Equal("GB", P("VIP | UK | BBC ONE HD").Country);
        Assert.Equal("France 2", P("France 2").Display);
        Assert.Null(P("France 2").Country);
        Assert.Equal("m6", P("⭐ FR ⭐ | M6").Key);
        Assert.Equal("canal plus sport live", P("Canal+ Sport-Live").Key);
    }

    [Fact]
    public void DecorativeUnicodeAndCase()
    {
        Assert.Equal("CNews", P("🔴 FR: CNEWS ᶠᴴᴰ").Display);
        Assert.Equal(ChannelQuality.Fhd, P("🔴 FR: CNEWS ᶠᴴᴰ").Quality);
        Assert.Equal("tf1", P("ＴＦ１").Key);
        Assert.Equal("Mon Channel Sport", P("FR| MON CHANNEL SPORT").Display);
        Assert.Equal("Chaîne de test (seule)", P("Chaîne de test (seule)").Display);
        Assert.Equal("chaine de test seule", P("Chaîne de test (seule)").Key);
        Assert.Equal("TF1", P("FR: TF1 [FHD]").Display);
        Assert.Equal(ChannelQuality.Fhd, P("FR: TF1 [FHD]").Quality);
        Assert.Equal("France 24 Live", P("France 24 Live").Display);
    }
}

public class ChannelGroupingTests
{
    static IPTVEntry E(string id, string name, string group = "FR | Sport") => new()
    {
        Id = id, Name = name, Url = $"http://x/{id}.ts", Group = group, Kind = IPTVKind.Live, Playlist = "p",
        Country = IPTVCountry.Detect(null, group, name),
    };

    [Fact]
    public void VariantsAreGroupedBestFirst()
    {
        var r = ChannelGrouping.Group([
            E("1", "FR| CANAL+ SPORT HD"), E("2", "FR| CANAL+ SPORT 4K"), E("3", "FR| CANAL+ SPORT (backup)"),
            E("4", "FR| CANAL+ SPORT SD"), E("5", "FR| CANAL+ SPORT 360 FHD"), E("6", "FR| CANAL+"),
            E("7", "UK| Sky Sports F1 HD", "UK | Sport"), E("8", "UK: Sky Sports F1 FHD", "UK | Sport"),
        ]);
        Assert.Equal(["Canal+ Sport", "Canal+ Sport 360", "Canal+", "Sky Sports F1"], r.Channels.Select(c => c.Name));
        var v = r.Variants[r.Channels[0].Id];
        Assert.Equal(["2", "1", "4", "3"], v.Select(x => x.Id));
        Assert.Equal(["4K", "HD", "SD", "Secours"], v.Select(x => x.Label));
        Assert.Equal("http://x/2.ts", r.Channels[0].Url);
        Assert.Equal(r.Channels[0].Id, r.GroupOf["3"]);
        Assert.Equal(2, r.Variants[r.Channels[3].Id].Count);
    }

    [Fact]
    public void SameNameDifferentCountriesStayApart() =>
        Assert.Equal(2, ChannelGrouping.Group([E("1", "FR| Eurosport 1"), E("2", "DE: Eurosport 1", "DE | Sport")]).Channels.Count);
}

public class ChannelSearchTests
{
    [Fact]
    public void NormalizedSearchRanksExactThenPrefix()
    {
        string[] raws = ["FR| CANAL+ SPORT 360", "FR| CANAL+ SPORT", "FR| CANAL+", "FR| C8", "FR| Canal Plus Cinéma"];
        var g = ChannelGrouping.Group(raws.Select((n, i) => new IPTVEntry
        {
            Id = $"{i}", Name = n, Url = "u", Group = "FR | TV", Kind = IPTVKind.Live, Playlist = "p", Country = "FR",
        }).ToList());
        var idx = new IPTVSearchIndex(g.Channels, channelNames: true);
        Assert.Equal(["Canal+ Sport", "Canal+ Sport 360"], idx.Search("canal + sport").Select(e => e.Name).Take(2));
        Assert.Equal("Canal+", idx.Search("canal plus")[0].Name);
        Assert.Equal("Canal+ Sport", idx.Search("c+ sport")[0].Name);
        Assert.Equal("Canal+ Cinéma", idx.Search("canalplus cinema")[0].Name);
    }

    [Fact]
    public void FavoritesAndCountryRiseWithinATie()
    {
        var list = new[] { ("a", "Eurosport 1", "DE"), ("b", "Eurosport 1", "FR") }.Select(x => new IPTVEntry
        {
            Id = x.Item1, Name = x.Item2, Url = "u", Group = "Sport", Kind = IPTVKind.Live, Playlist = "p", Country = x.Item3,
        }).ToList();
        var idx = new IPTVSearchIndex(list, channelNames: true);
        Assert.Equal("b", idx.Search("eurosport", country: "FR")[0].Id);
        Assert.Equal("a", idx.Search("eurosport", favorites: new HashSet<string> { "a" })[0].Id);
    }
}

public class VODMatchTests
{
    static TMDbSearchResult R(int id, string title, int? year) => new(id, MediaKind.Movie, title, year, "", null);

    [Fact]
    public void SameFilmUnderProviderSpellingsHasOneKey()
    {
        var k = new[] { "FR | Dune (2021) [MULTI]", "|FR| DUNE 4K (2021)", "VF - Dune - 2021", "Dune (2021) FHD" }
            .Select(t => VODMatch.Key(IPTVKind.Movie, t, VODTitle.Year(t))).ToHashSet();
        Assert.Single(k);
        Assert.NotEqual(VODMatch.Key(IPTVKind.Movie, "Dune", 1984), VODMatch.Key(IPTVKind.Movie, "Dune", 2021));
    }

    [Fact]
    public void PicksTheRightYearAndTitle()
    {
        var res = new[] { R(1, "Dune", 1984), R(2, "Dune", 2021), R(3, "Dune : Deuxième partie", 2024) };
        Assert.Equal(2, VODMatch.Best(res, "FR | Dune (2021)", 2021)?.Id);
        Assert.Equal(1, VODMatch.Best(res, "Dune", 1984)?.Id);
        Assert.Equal(9, VODMatch.Best([R(9, "Rocky II", 1979)], "Rocky 2", 1979)?.Id);
        Assert.Equal(4, VODMatch.Best([R(4, "Le Parrain", 1972)], "Le Parrain", null)?.Id);
        Assert.Null(VODMatch.Best([R(5, "Fast & Furious", 2009)], "Fast and Furious", 2009)?.Id);
        Assert.Equal(5, VODMatch.Best([R(5, "Fast & Furious", 2009)], "Fast et Furious", 2009)?.Id);
    }

    [Fact]
    public void RefusesWhenUnsure()
    {
        Assert.Null(VODMatch.Best([R(1, "Dune", 1984)], "Dune", 2021));             // mauvaise année
        Assert.Null(VODMatch.Best([R(1, "Avatar", 2009)], "Avatar Legends", null));  // titre seulement voisin
        Assert.Null(VODMatch.Best([R(1, "Mon voisin Totoro", 1988)], "Totoro", 1988));
        Assert.Equal(1, VODMatch.Best([R(1, "Avatar", 2009)], "Avatar Extended", 2009)?.Id);
        Assert.Equal(7, VODMatch.Best([R(7, "Dune", 2021)], "Dune", 2021, new Dictionary<int, string>())?.Id);
        Assert.Equal(8, VODMatch.Best([R(8, "La Cité de la peur", 1994)], "The City of Fear", 1994,
                                      new Dictionary<int, string> { [8] = "The City of Fear" })?.Id);
    }
}

public class VODLookupTests
{
    [Fact]
    public void FastKeyStripsProviderNoise()
    {
        Assert.Equal("dune", VODMatch.FastKey("FR | Dune (2021) [MULTI] 4K").Key);
        Assert.Equal(2021, VODMatch.FastKey("FR | Dune (2021) [MULTI] 4K").Year);
        Assert.Equal("1917", VODMatch.FastKey("1917 (2019)").Key);
        Assert.Equal(2019, VODMatch.FastKey("1917 (2019)").Year);
        Assert.Equal("2012", VODMatch.FastKey("2012").Key);
        Assert.Null(VODMatch.FastKey("2012").Year);
        Assert.Equal("bear", VODMatch.FastKey("|EN| The Bear S01 E02").Key);
        Assert.Equal("fast et furious 5", VODMatch.FastKey("Fast & Furious 5 - 2011 VOSTFR").Key);
        Assert.Equal("rocky 2", VODMatch.FastKey("✦ Rocky II ✦").Key);
        Assert.Equal(2, VODMatch.Episode("The Bear S01 E02")?.Episode);
        Assert.Equal(2, VODMatch.Episode("FR| Lupin S02E10 VF")?.Season);
        Assert.Null(VODMatch.Episode("Seven Samurai"));
    }

    [Fact]
    public void FindFromATMDbFiche()
    {
        var l = new VODLookup([
            new VODRef("1", IPTVKind.Movie, "FR | Dune (2021) 4K"),
            new VODRef("2", IPTVKind.Movie, "|EN| Dune - 2021 VOSTFR"),
            new VODRef("3", IPTVKind.Movie, "Dune (1984)"),
            new VODRef("4", IPTVKind.Movie, "La Cité de la peur", tmdb: 8),
            new VODRef("5", IPTVKind.Series, "Dune: Prophecy"),
        ]);
        Assert.Equal(new HashSet<string> { "1", "2" }, l.Find(IPTVKind.Movie, 438631, ["Dune"], 2021).Select(r => r.Id).ToHashSet());
        Assert.Equal(["3"], l.Find(IPTVKind.Movie, 841, ["Dune"], 1984).Select(r => r.Id));
        Assert.Equal(["4"], l.Find(IPTVKind.Movie, 8, ["The City of Fear"], 1994).Select(r => r.Id));
        Assert.Empty(l.Find(IPTVKind.Series, null, ["Dune"], 2021));
        Assert.Equal(3, l.Search("dune").Count);
    }
}

/// Cas relevés dans une vraie liste de 28 000 chaînes (noms seulement) : groupes « CONTINENT | PAYS THÈME »,
/// préfixes de nom, intertitres décoratifs, Canal+ de plusieurs pays.
public class RealListCasesTests
{
    static readonly (string Group, string Name)[] Rows =
    [
        ("EU | FRANCE GENERALE ", "FR| CANAL+ FHD"), ("EU | FRANCE GENERALE ", "FR| CANAL+ UHD"),
        ("EU | FRANCE GENERALE ", "FR| CANAL+ FHD [BK]"), ("EU | FRANCE GENERALE ", "FR| CANAL+ CINEMA FHD"),
        ("EU | FRANCE CANAL+ SPORTS", "FR| CANAL+ LIVE 1 FHD"), ("EU | FRANCE CANAL+ SPORTS", "FR| CANAL+ LIVE 19 HD"),
        ("EU | FRANCE CANAL+ SPORTS", "FR| CANAL+ SPORT FHD"),
        ("EU | FRANCE GENERALE ", "FR| TF1 UHD"), ("EU | FRANCE GENERALE ", "FR| TF1 HEVC"), ("EU | FRANCE GENERALE ", "FR| TF1 SD"),
        ("EU | FRANCE GENERALE ", "FR| TF1 +1 FHD"), ("EU | FRANCE GENERALE ", "FR| FRANCE 2 FHD"), ("EU | FRANCE GENERALE ", "FR| M6 HD"),
        ("EU | FRANCE INFORMATION", "FR| BFM TV FHD"), ("EU | FRANCE SPORTS ", "FR| BEIN SPORTS 1 FHD"),
        ("AF | AFRICA CANAL+ SPORT", "AF| CANAL+ SPORT 1 HD"), ("AF | AFRICA CANAL +", "AF| TF1 HD"),
        ("AF | AFRICA CANAL +", "✦●✦C+ AFRICA GENERAL✦●✦"), ("EU | FRANCE GENERALE ", "✦●✦| CANAL+ FRANCE |✦●✦"),
        ("VIP | UEFA PPV", "UEFA-PL| CANAL+ SPORT 1 HD"), ("EU | UK GENERAL", "UK| BBC ONE FHD"),
        ("AM | USA NBC", "US| NBC 4 NEW YORK"), ("EU | SWEDEN SVENSK HOCKEY SPORTS", "SW| TV4 HOCKEY"),
        ("24/7 | ARABE", "24/7-AR| BAB AL HARA"), ("Accout Information", "Exp: 2026-12-31"),
    ];

    static ChannelGrouping.Result Grouped => ChannelGrouping.Group(Rows.Select((r, i) => new IPTVEntry
    {
        Id = $"{i}", Name = r.Name, Url = $"u{i}", Group = r.Group, Kind = IPTVKind.Live, Playlist = "p",
        Country = IPTVCountry.Detect(null, r.Group, r.Name),
    }).ToList());

    [Fact]
    public void FranceHasItsChannelsAndNotAfrica()
    {
        var g = Grouped;
        var fr = g.Channels.Where(c => c.Country == "FR").Select(c => c.Name).ToHashSet();
        foreach (var n in new[] { "Canal+", "Canal+ Cinéma", "Canal+ Live 1", "Canal+ Live 19", "Canal+ Sport", "TF1", "France 2", "M6", "BFM TV", "beIN Sports 1" })
            Assert.True(fr.Contains(n), n);
        var africa = g.Channels.Where(c => c.Country == "AFR").Select(c => c.Name).ToList();
        Assert.Contains("Canal+ Sport 1", africa);
        Assert.Contains("TF1", africa);                             // TF1 Afrique : pas fondu avec TF1 France
        Assert.Contains(g.Channels, c => c.Name == "Canal+ Sport 1" && c.Country == "PL");
    }

    [Fact]
    public void VariantsDecorationsAndAccountLines()
    {
        var g = Grouped;
        var canal = g.Channels.First(c => c.Name == "Canal+" && c.Country == "FR");
        Assert.Equal(["4K", "Full HD", "Full HD · secours"], g.Variants[canal.Id].Select(v => v.Label));
        var tf1 = g.Channels.First(c => c.Name == "TF1" && c.Country == "FR");
        Assert.Equal([ChannelQuality.Uhd, ChannelQuality.Unknown, ChannelQuality.Sd], g.Variants[tf1.Id].Select(v => v.Quality));   // 4K, HEVC, SD
        Assert.DoesNotContain(g.Channels, c => c.Name.Contains('✦') || c.Name.Contains("AFRICA GENERAL"));   // intertitres
        Assert.DoesNotContain(g.Channels, c => c.Name.Contains("Exp"));                                        // infos du compte
        Assert.Equal("GB", g.Channels.First(c => c.Name == "BBC One").Country);
        Assert.Equal("US", g.Channels.First(c => c.Name.StartsWith("NBC")).Country);
        Assert.Equal("SE", g.Channels.First(c => c.Name.StartsWith("TV4")).Country);
        Assert.Equal("ARAB", g.Channels.First(c => c.Name.StartsWith("Bab")).Country);
    }

    [Fact]
    public void GroupTitlesDropContinentAndCountry()
    {
        Assert.Equal("GENERALE", IPTVCountry.GroupTitle("EU | FRANCE GENERALE "));
        Assert.Equal("CANAL+ SPORTS", IPTVCountry.GroupTitle("EU | FRANCE CANAL+ SPORTS"));
        Assert.Equal("NBC", IPTVCountry.GroupTitle("AM | USA NBC"));
    }
}
