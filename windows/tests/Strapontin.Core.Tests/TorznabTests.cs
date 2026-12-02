using System.Net;
using System.Text;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Réponses réduites, sur le modèle de vraies réponses Torznab (adresses et clés remplacées).
public class TorznabTests
{
    const string Caps = """
    <?xml version="1.0" encoding="UTF-8"?>
    <caps><server version="1.0" title="Indexeur"/><limits max="100" default="50"/>
    <searching>
      <search available="yes" supportedParams="q,cat,limit,offset,apikey"/>
      <tv-search available="yes" supportedParams="q,season,ep,tvdbid,imdbid,cat,limit,offset,apikey"/>
      <movie-search available="yes" supportedParams="q,imdbid,tmdbid,cat,limit,offset,apikey"/>
    </searching>
    <categories>
      <category id="2000" name="Movies"><subcat id="2040" name="Movies/HD"/></category>
      <category id="5000" name="TV"><subcat id="5040" name="TV/HD"/><subcat id="5070" name="TV/Anime"/></category>
    </categories></caps>
    """;

    const string Feed = """
    <?xml version="1.0" encoding="UTF-8"?>
    <rss version="2.0" xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel><title>Indexeur</title>
    <item>
      <title>The Bear S01 MULTi 1080p WEB H264-FW (The Bear : Sur place ou à emporter)</title>
      <guid isPermaLink="true">https://indexeur.exemple/torrent/the-bear-s01</guid>
      <link>https://indexeur.exemple/api/torrents/the-bear-s01/download?apikey=X</link>
      <pubDate>Fri, 15 May 2026 00:03:39 +0000</pubDate>
      <enclosure url="https://indexeur.exemple/api/torrents/the-bear-s01/download?apikey=X" length="11172781629" type="application/x-bittorrent"/>
      <torznab:attr name="category" value="5000"/><torznab:attr name="seeders" value="34"/>
      <torznab:attr name="leechers" value="0"/><torznab:attr name="infohash" value="47714b98"/>
      <torznab:attr name="downloadvolumefactor" value="0"/><torznab:attr name="season" value="1"/>
    </item>
    <item>
      <title>Dune.Part.Two.2024.MULTI.VF2.1080p.WEBRip.AV1.Opus-H4KIG</title>
      <guid>https://indexeur.exemple/torrent/dune-part-two</guid>
      <link>https://indexeur.exemple/api/torrents/dune-part-two/download?apikey=X</link>
      <enclosure url="https://indexeur.exemple/api/torrents/dune-part-two/download?apikey=X" length="3598813640" type="application/x-bittorrent"/>
      <torznab:attr name="category" value="2000"/><torznab:attr name="seeders" value="19"/>
      <torznab:attr name="infohash" value="4add0db3"/><torznab:attr name="downloadvolumefactor" value="0"/>
      <torznab:attr name="imdb" value="tt15239678"/><torznab:attr name="imdbid" value="15239678"/><torznab:attr name="tmdbid" value="693134"/>
    </item>
    <item>
      <title>Jodorowskys Dune 2013 DOC VOSTFR 1080p WEB H265-FW (Jodorowsky's Dune)</title>
      <guid>https://indexeur.exemple/torrent/jodo</guid><link>https://indexeur.exemple/api/torrents/jodo/download?apikey=X</link>
      <torznab:attr name="size" value="1221579631"/><torznab:attr name="seeders" value="6"/>
    </item>
    </channel></rss>
    """;

    static byte[] B(string s) => Encoding.UTF8.GetBytes(s.Trim());

    [Fact]
    public void ParsesCaps()
    {
        var c = TorznabParser.Caps(B(Caps));
        Assert.True(c.Supports("movie-search", "tmdbid"));
        Assert.False(c.Supports("tv-search", "tmdbid"));
        Assert.Equal([2000, 5000], c.Categories.Select(x => x.Id));
        Assert.Equal([5040, 5070], c.Categories[1].Subcategories.Select(x => x.Id));
    }

    [Fact]
    public void ParsesItems()
    {
        var items = TorznabParser.Items(B(Feed));
        Assert.Equal(3, items.Count);
        var bear = items[0];
        Assert.Equal("The Bear S01 MULTi 1080p WEB H264-FW", bear.ReleaseName);
        Assert.Equal("The Bear : Sur place ou à emporter", bear.SiteTitle);
        Assert.Equal(11172781629, bear.Size);
        Assert.Equal(34, bear.Seeders);
        Assert.Equal(1, bear.Season);
        Assert.True(bear.IsFreeleech);
        Assert.NotNull(bear.Published);
        Assert.Equal("tt15239678", items[1].ImdbId);
        Assert.Equal(693134, items[1].TmdbId);
        Assert.Equal(1221579631, items[2].Size);
    }

    [Fact]
    public void HTMLIsNotTorznab() =>
        Assert.ThrowsAny<Exception>(() => TorznabParser.Items(B("<!DOCTYPE html><html><title>Page introuvable</title></html>")));

    [Fact]
    public void ParsesReleaseInfo()
    {
        var pack = ReleaseInfo.Parse("The Bear S01 MULTi 1080p WEB H264-FW");
        Assert.True(pack.IsSeasonPack);
        Assert.Equal(1, pack.Season);
        Assert.Equal("The Bear", pack.Title);
        Assert.Equal(ReleaseLanguage.Multi, pack.Language);
        Assert.Equal(1080, pack.Resolution);

        var ep = ReleaseInfo.Parse("The.Bear.S03E02.VOSTFR.2160p.WEB.H265-XXX");
        Assert.False(ep.IsSeasonPack);
        Assert.Equal(2, ep.Episode);
        Assert.Equal(ReleaseLanguage.Vostfr, ep.Language);
        Assert.Equal(2160, ep.Resolution);

        var movie = ReleaseInfo.Parse("Dune.Deuxieme.Partie.2024.MULTI.VFF.2160P.WEB-DL.DV.EAC3.HEVC-Psaro");
        Assert.Null(movie.Season);
        Assert.Equal(2024, movie.Year);
        Assert.Equal(2160, movie.Resolution);

        // noms de releases réels, vus dans un flux Torznab
        Assert.Equal(ReleaseLanguage.French, ReleaseInfo.Parse("Elles.deux.2024.VOF.1080p.HDTV.AAC.2.0.H264").Language);
        Assert.Equal(ReleaseLanguage.Multi, ReleaseInfo.Parse("Trump.contre.la.loi.2025.MULTiVOF.1080p.WEB.H265").Language);
        Assert.Equal(ReleaseLanguage.Vostfr, ReleaseInfo.Parse("Franz.2025.VOSFR.1080p.EAC3.5.1.x264").Language);
        Assert.Equal(480, ReleaseInfo.Parse("Underworld.2003.MULTi.VF2.SD.BDRip.AAC.2.0.x264-Xavy").Resolution);
    }

    [Fact]
    public void MatchesTVByTmdbId()
    {
        var f = new Follow(new Media(136315, MediaKind.Tv, "The Bear : Sur place ou à emporter") { OriginalTitle = "The Bear" });
        var it = new TorznabItem { Title = "Ours.S01E01.MULTi.1080p.WEB-GRP", Guid = "x", Size = 1, Categories = [5000], TmdbId = 136315 };
        Assert.True(AutoGrab.Matches(it, f));          // titre exotique, mais bon tmdbid de série
        it.Categories = [2000];
        Assert.False(AutoGrab.Matches(it, f));         // même numéro, mais c'est un film
    }

    [Fact]
    public void AutoGrabPicksFollowedOnly()
    {
        var items = TorznabParser.Items(B(Feed));
        var dune = new Media(693134, MediaKind.Movie, "Dune : Deuxième partie") { Year = 2024 };
        var bear = new Media(136315, MediaKind.Tv, "The Bear : Sur place ou à emporter") { OriginalTitle = "The Bear" };
        var follows = new List<Follow> { new(dune), new(bear) };

        var d = AutoGrab.Decide(items, follows, new Dictionary<string, HashSet<EpisodeKey>>(), new HashSet<string>(), [], new GrabPreferences());
        Assert.Equal(new HashSet<string> { "https://indexeur.exemple/torrent/dune-part-two", "https://indexeur.exemple/torrent/the-bear-s01" },
                     d.Select(x => x.Item.Guid).ToHashSet());

        // déjà un épisode de la saison 1 sur le disque : pas de pack S01
        var d2 = AutoGrab.Decide(items, follows, new Dictionary<string, HashSet<EpisodeKey>> { [bear.Key] = [new(1, 3)] },
                                 new HashSet<string> { dune.Key }, [], new GrabPreferences());
        Assert.Empty(d2);
    }

    /// Indexeur générique : adresse complète de l'API (espaces et « / » final retirés), catégories réglables.
    [Fact]
    public void GenericIndexerSettings()
    {
        var c = new TorznabClient("  https://indexeur.exemple/api/  ", " k ", [2040], []);
        Assert.Equal("https://indexeur.exemple/api", c.Endpoint);
        Assert.Equal([2040], c.MovieCategories);
        Assert.Equal(TorznabClient.DefaultTVCategories, c.TvCategories);
    }
}

/// Cas réel : la fiche de la série « Lanterns » disait « rien sur l'indexeur » alors qu'il y avait la saison 1.
/// L'indexeur donnait tmdbid et tvdbid pour ces releases, mais pas d'imdbid : la recherche par imdbid renvoyait 0 résultat.
/// Extrait réel de la réponse (clé retirée).
public class LanternsTests
{
    const string Caps = """
    <?xml version="1.0" encoding="UTF-8"?>
    <caps><server version="1.0" title="Indexeur"/><limits max="100" default="50"/>
    <searching>
      <search available="yes" supportedParams="q,cat,limit,offset,apikey"/>
      <tv-search available="yes" supportedParams="q,season,ep,tvdbid,imdbid,cat,limit,offset,apikey"/>
      <movie-search available="yes" supportedParams="q,imdbid,tmdbid,cat,limit,offset,apikey"/>
    </searching>
    <categories><category id="5000" name="TV"/></categories></caps>
    """;

    const string Empty = """
    <?xml version="1.0" encoding="UTF-8"?>
    <rss version="2.0" xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel><title>Indexeur</title></channel></rss>
    """;

    const string Lanterns = """
    <?xml version="1.0" encoding="UTF-8"?>
    <rss version="2.0" xmlns:atom="http://www.w3.org/2005/Atom" xmlns:torznab="http://torznab.com/schemas/2015/feed">
      <channel><title>Indexeur</title>
    <item>
      <title>Lanterns.S01E03.Mis.au.ban.MULTi.1080p.WEB.EAC3.5.1.H264-BYOR</title>
      <guid isPermaLink="true">https://indexeur.exemple/torrent/lanterns-s01e03-mis-au-ban-multi-1080p-web-eac3-5-1-h264-byor-46095696</guid>
      <link>https://indexeur.exemple/api/torrents/lanterns-s01e03-mis-au-ban-multi-1080p-web-eac3-5-1-h264-byor-46095696/download?apikey=CLE</link>
      <pubDate>Sat, 17 Oct 2026 12:59:49 +0000</pubDate>
      <torznab:attr name="category" value="5000"/>
      <torznab:attr name="size" value="2225886265"/>
      <torznab:attr name="seeders" value="33"/>
      <torznab:attr name="infohash" value="4609569600000000000000000000000000000001"/>
      <torznab:attr name="downloadvolumefactor" value="0"/>
      <torznab:attr name="tmdbid" value="95350"/>
      <torznab:attr name="tvdbid" value="376098"/>
      <torznab:attr name="season" value="1"/>
      <torznab:attr name="episode" value="3"/>
    </item>
    <item>
      <title>Lanterns.S01.MULTi.1080p.WEB.EAC3.5.1.H264-BYOR</title>
      <guid isPermaLink="true">https://indexeur.exemple/torrent/lanterns-s01-multi-1080p-web-eac3-5-1-h264-byor-b53a937b</guid>
      <link>https://indexeur.exemple/api/torrents/lanterns-s01-multi-1080p-web-eac3-5-1-h264-byor-b53a937b/download?apikey=CLE</link>
      <pubDate>Fri, 09 Oct 2026 02:28:08 +0000</pubDate>
      <torznab:attr name="category" value="5000"/>
      <torznab:attr name="size" value="18679130713"/>
      <torznab:attr name="seeders" value="50"/>
      <torznab:attr name="infohash" value="b53a937b00000000000000000000000000000002"/>
      <torznab:attr name="downloadvolumefactor" value="0"/>
      <torznab:attr name="tmdbid" value="95350"/>
      <torznab:attr name="tvdbid" value="376098"/>
      <torznab:attr name="season" value="1"/>
    </item>
    </channel></rss>
    """;

    /// Simule l'indexeur : rien par imdbid (comme en vrai pour Lanterns), la saison 1 par tvdbid ou par titre.
    static RecordingHandler Stub() => new((_, q) => (HttpStatusCode.OK, "application/xml",
        (q.GetValueOrDefault("t") == "caps" ? Caps
         : q.GetValueOrDefault("tvdbid") == "376098" || q.GetValueOrDefault("q") == "Lanterns" ? Lanterns : Empty).Trim()));

    static Media LanternsMedia => new(95350, MediaKind.Tv, "Lanterns") { ImdbId = "tt26545992" };

    /// Fiche déjà en bibliothèque (pas de tvdbid enregistré) : l'imdbid ne donne rien, le titre si.
    [Fact]
    public async Task FallsBackToTitleWhenImdbIdFindsNothing()
    {
        var h = Stub();
        var c = new TorznabClient("https://stub.test/api/torznab", "x", handler: h);
        var items = await c.SearchTV("Lanterns", null, 1, null, "tt26545992");
        Assert.Equal(2, items.Count);
        Assert.Contains(h.Queries, q => q.GetValueOrDefault("imdbid") == "tt26545992");
        Assert.Contains(h.Queries, q => q.GetValueOrDefault("q") == "Lanterns" && q.GetValueOrDefault("season") == "1");
        // et les deux sont bien gardés pour la fiche : bonne œuvre (tmdbid), saison 1, un pack et un épisode
        var f = new Follow(LanternsMedia);
        Assert.All(items, i => Assert.True(AutoGrab.Matches(i, f)));
        Assert.Equal([1, 1], items.Select(i => ReleaseInfo.Parse(i.ReleaseName).Season));
        Assert.True(ReleaseInfo.Parse(items[1].ReleaseName).IsSeasonPack);
        // même titre, autre œuvre : l'année du nom écarte la série de 1980 pour la fiche de 2024
        var shogun = new Media(126308, MediaKind.Tv, "Shōgun") { OriginalTitle = "Shōgun", Year = 2024 };
        var old = new TorznabItem { Title = "Shogun.1980.S01.MULTi.1080p.BluRay.x264-OLD", Guid = "a", Size = 1, Categories = [5000] };
        var @new = new TorznabItem { Title = "Shogun.2024.S01.MULTi.1080p.WEB.H264-FW", Guid = "b", Size = 1, Categories = [5000] };
        Assert.False(AutoGrab.Matches(old, new Follow(shogun)));
        Assert.True(AutoGrab.Matches(@new, new Follow(shogun)));
        // pas de faux positif : une autre série ne les récupère pas
        Assert.DoesNotContain(items, i => AutoGrab.Matches(i, new Follow(new Media(136315, MediaKind.Tv, "The Bear"))));
    }

    /// Avec le tvdbid : les trois recherches (tvdbid, imdbid, titre) sont faites et réunies sans doublon.
    [Fact]
    public async Task AllSourcesMergedWithoutDuplicates()
    {
        var h = Stub();
        var c = new TorznabClient("https://stub.test/api/torznab", "x", handler: h);
        var items = await c.SearchTV("Lanterns", null, 1, null, "tt26545992", 376098);
        Assert.Equal(2, items.Count);   // les mêmes 2 releases via tvdbid et via le titre : pas en double
        var searches = h.Queries.Where(q => q.GetValueOrDefault("t") == "tvsearch");
        Assert.Equal(["376098", "tt26545992", "Lanterns"],
                     searches.Select(q => q.GetValueOrDefault("tvdbid") ?? q.GetValueOrDefault("imdbid") ?? q.GetValueOrDefault("q") ?? ""));
    }
}
