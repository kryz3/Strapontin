using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Rangées personnalisées de l'Accueil et nouveau tirage de « Pour toi ».
public class HomeRowsTests
{
    static TMDbSearchResult R(int id, MediaKind kind = MediaKind.Movie) => new(id, kind, $"T{id}", 2020, "", null);

    static HomeRows.Row Row(string id, int lo, int hi, HomeRows.Tier tier = HomeRows.Tier.Mixed, bool keepOwned = false) =>
        new(id, id, Enumerable.Range(lo, hi - lo + 1).Select(i => R(i)).ToList(), tier, keepOwned);

    static readonly HashSet<string> None = [];

    [Fact]
    public void NoDuplicatesAcrossRows()
    {
        var rows = new[] { Row("a", 1, 20, HomeRows.Tier.Top), Row("b", 10, 30), Row("c", 15, 40) };
        var outp = HomeRows.Assemble(rows, None, null, 1);
        var all = outp.SelectMany(r => r.Items).Select(HomeRows.Key).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal("a", outp[0].Id);   // les rangées du haut restent en tête
    }

    [Fact]
    public void ExclusionsAndKeepOwned()
    {
        var exclude = Enumerable.Range(1, 5).Select(i => $"movie:{i}").ToHashSet();
        var outp = HomeRows.Assemble([Row("new", 1, 8, HomeRows.Tier.Top, true), Row("b", 1, 20)], exclude, null, 3);
        Assert.Equal(8, outp[0].Items.Count);   // nouveaux épisodes : on garde ce qu'on possède
        Assert.Equal(2, outp.Count);
        Assert.DoesNotContain(outp[1].Items, i => exclude.Contains(HomeRows.Key(i)));
    }

    [Fact]
    public void TakenTitlesAndShortRowsDropped()
    {
        var outp = HomeRows.Assemble([Row("a", 1, 10), Row("b", 11, 14)], None, new HashSet<string> { "movie:1", "movie:2" }, 2);
        Assert.Equal(["a"], outp.Select(r => r.Id));   // moins de 6 titres : la rangée disparaît
        Assert.DoesNotContain(outp[0].Items, i => i.Id <= 2);
    }

    [Fact]
    public void RowOrderVariesWithSeedButGenreRowsStayLast()
    {
        var rows = Enumerable.Range(0, 6).Select(i => Row($"m{i}", i * 100 + 1, i * 100 + 20)).Append(Row("g", 900, 920, HomeRows.Tier.Genre)).ToList();
        var orders = Enumerable.Range(0, 20).Select(s => string.Join(",", HomeRows.Assemble(rows, None, null, (ulong)s).Select(r => r.Id))).ToHashSet();
        Assert.True(orders.Count > 3);
        Assert.All(orders, o => Assert.EndsWith(",g", o));
        Assert.Equal(HomeRows.Assemble(rows, None, null, 7).Select(r => r.Id), HomeRows.Assemble(rows, None, null, 7).Select(r => r.Id));
    }

    [Fact]
    public void ShuffleKeepsTopNearTop()
    {
        var rng = new SeededRandom(9);
        var outp = HomeRows.ShuffleNear(Enumerable.Range(0, 50).ToList(), 5, ref rng);
        Assert.Equal(Enumerable.Range(0, 50), outp.Order());
        for (var i = 0; i < outp.Count; i++) Assert.True(Math.Abs(i - outp[i]) < 6);
    }

    [Fact]
    public void Gems()
    {
        static TMDbPick P(int id, double vote, double pop, int votes = 1000) => new(id, MediaKind.Movie, "", null, "", null, null, [], vote, votes, pop);
        var g = HomeRows.Gems([P(1, 8.5, 500), P(2, 8.0, 10), P(3, 7.8, 5), P(4, 6.0, 1), P(5, 9.0, 2, 20), P(6, 7.5, 300)]);
        Assert.Equal([2, 3], g.Select(p => p.TmdbId));   // bien notées, assez votées, la moitié la moins populaire
    }

    [Fact]
    public void FrequentPeople()
    {
        var a = new CastMember(1, "A", null, null);
        var b = new CastMember(2, "B", null, null);
        var c = new CastMember(3, "C", null, null);
        var extra = Enumerable.Range(10, 11).Select(i => new CastMember(i, "x", null, null)).ToList();
        var people = HomeRows.FrequentPeople([([a, b], 2), ([a, c], 1), ([b], 1), ([.. extra, c], 5)]);
        Assert.Equal([1, 2], people.Select(p => p.Person.Id));   // C n'apparaît en tête d'affiche qu'une fois
    }

    [Fact]
    public void FeedDrawPushesRecentToTheEnd()
    {
        var ids = Enumerable.Range(1, 30).Select(i => $"movie:{i}").ToList();
        var recent = new HashSet<string> { "movie:1", "movie:2", "movie:3" };
        var a = FeedDraw.Order(ids, x => x, recent, 1);
        Assert.Equal(recent, a.TakeLast(3).ToHashSet());
        Assert.DoesNotContain(a[0], recent);
        var draws = Enumerable.Range(0, 10).Select(s => string.Concat(FeedDraw.Order(ids, x => x, None, (ulong)s).Take(5))).ToHashSet();
        Assert.True(draws.Count > 1);   // chaque ouverture : un autre haut de fil
    }

    [Fact]
    public void DiscoverQueryParams()
    {
        var q = new DiscoverQuery { Genres = [18, 35], Sort = DiscoverQuery.SortOrder.Recent, MinRating = null, MaxRuntime = 100, YearFrom = 2010, YearTo = 2019 };
        var p = q.Params(MediaKind.Movie);
        Assert.Equal("18|35", p["with_genres"]);
        Assert.Equal("primary_release_date.desc", p["sort_by"]);
        Assert.Equal("100", p["with_runtime.lte"]);
        Assert.Equal("2010-01-01", p["primary_release_date.gte"]);
        Assert.Equal("2019-12-31", p["primary_release_date.lte"]);
        Assert.False(p.ContainsKey("vote_average.gte"));
        var tv = new DiscoverQuery { Genres = [18] }.Params(MediaKind.Tv);
        Assert.Equal("popularity.desc", tv["sort_by"]);
        Assert.Equal("6.5", tv["vote_average.gte"]);
        Assert.False(tv.ContainsKey("first_air_date.lte"));
    }
}

/// Classement de « Pour toi » : goûts, exclusions, diversité, découverte.
public class RecommenderTests
{
    static TMDbPick Pick(int id, int[] genres, double vote = 7.5, string? because = null, MediaKind kind = MediaKind.Movie, int year = 2020) =>
        new(id, kind, $"T{id}", year, "", null, null, [.. genres], vote, 1000, 50, because);

    const int Sf = 878, Drama = 18, Comedy = 35, Horror = 27;
    static readonly HashSet<string> None = [];

    static TasteProfile LovesSF => TasteProfile.Build([
        new(MediaKind.Movie, [878], 2015, 3),
        new(MediaKind.Movie, [878, 18], 2018, 2),
        new(MediaKind.Movie, [27], 2010, -3)]);

    [Fact]
    public void TasteAndSharedRecommendationsComeFirst()
    {
        var ranked = Recommender.Rank([
            Pick(1, [Comedy]),
            Pick(2, [Sf], because: "Dune"),
            Pick(2, [Sf], because: "Interstellar"),        // proposé par deux titres aimés
            Pick(3, [Sf], because: "Dune"),
        ], LovesSF, None, discovery: 0);
        Assert.Equal(2, ranked[0].TmdbId);
        Assert.Equal(1, ranked[^1].TmdbId);
        Assert.Equal(3, ranked.Count);                      // doublon fusionné
    }

    [Fact]
    public void RejectedGenresSinkAndExclusionsDisappear()
    {
        var ranked = Recommender.Rank([Pick(10, [Horror]), Pick(11, [Drama]), Pick(12, [Sf])], LovesSF,
                                      new HashSet<string> { Media.MakeKey(MediaKind.Movie, 12) }, discovery: 0);
        Assert.DoesNotContain(ranked, p => p.TmdbId == 12);   // déjà vu / possédé / refusé
        Assert.Equal(10, ranked[^1].TmdbId);                  // genre rejeté en dernier
    }

    [Fact]
    public void DiversityAvoidsThreeOfTheSameGenreInARow()
    {
        var many = Enumerable.Range(1, 6).Select(i => Pick(i, [Sf], because: "Dune")).Concat([Pick(50, [Drama], vote: 6), Pick(51, [Comedy], vote: 6)]);
        var ranked = Recommender.Rank(many, LovesSF, None, discovery: 0);
        var firsts = ranked.Take(5).Select(p => p.GenreIds[0]).ToList();
        for (var i = 2; i < firsts.Count; i++) Assert.False(firsts[i] == firsts[i - 1] && firsts[i] == firsts[i - 2], $"trois {firsts[i]} d'affilée");
    }

    [Fact]
    public void DiscoveryCardShowsUpRegularly()
    {
        // genres principaux alternés : seule la règle « découverte » peut faire passer la comédie en 4ᵉ
        var many = Enumerable.Range(1, 10).Select(i => Pick(i, i % 2 == 0 ? [Sf, Drama] : [Drama, Sf], because: "Dune")).Append(Pick(99, [Comedy], vote: 8));
        var ranked = Recommender.Rank(many, LovesSF, None, discovery: 4);
        Assert.Equal(99, ranked[3].TmdbId);                  // 4ᵉ carte : hors des genres habituels
    }

    [Fact]
    public void ColdStartUsesQuality()
    {
        var ranked = Recommender.Rank([Pick(1, [Comedy], vote: 6), Pick(2, [Drama], vote: 8.5)], new TasteProfile(), None, discovery: 0);
        Assert.Equal(2, ranked[0].TmdbId);
    }
}

/// Suivi rattaché au titre, quelle que soit la source.
public class WatchStateTests
{
    static WatchPoint P(double pos, double at, bool watched = false) => new(pos, 3000, at, watched);
    static EpisodeKey K(int s, int e) => new(s, e);

    [Fact]
    public void KeysAreTitlesNotSources()
    {
        Assert.Equal("tv:1399:2:5", new TitleKey(MediaKind.Tv, 1399, K(2, 5)).Id);
        Assert.Equal("movie:603", new TitleKey(MediaKind.Movie, 603).Id);
        Assert.Equal(new TitleKey(MediaKind.Tv, 1399, K(2, 5)), TitleKey.FromId("tv:1399:2:5"));
        Assert.Equal("movie:603", new TitleKey(MediaKind.Movie, 603, K(1, 1)).Id);
    }

    [Fact]
    public void ResumeFromTheMostRecentSourceBothWays()
    {
        WatchPoint file = P(600, 100), stream = P(1500, 200);
        Assert.Equal(1500, WatchMerge.Resume(file, stream));          // fichier → streaming
        Assert.Equal(2000, WatchMerge.Resume(P(2000, 300), stream));  // streaming → fichier
        Assert.Equal(0, WatchMerge.Resume(P(0, 400, true), stream));  // vu ailleurs : depuis le début
        Assert.Equal(0, WatchMerge.Resume(P(10, 1)));                 // à peine commencé
    }

    [Fact]
    public void MixedSeasonChainsAcrossSources()
    {
        // S1 E1–E3 en fichiers, E4 en streaming, E5 fichier ; S2 seulement en streaming
        var files = new Dictionary<EpisodeKey, string> { [K(1, 1)] = "/a/1", [K(1, 2)] = "/a/2", [K(1, 3)] = "/a/3", [K(1, 5)] = "/a/5" };
        var streams = new Dictionary<EpisodeKey, string> { [K(1, 4)] = "http://s/4", [K(1, 5)] = "http://s/5", [K(2, 1)] = "http://s/21" };
        var src = CrossSource.Sources(files, streams);
        var known = Enumerable.Range(1, 6).Select(e => K(1, e)).Concat([K(2, 1), K(2, 2)]).ToList();
        Assert.Equal(new CrossSource.Source.Stream("http://s/4"), CrossSource.Next(K(1, 3), known, src)?.Source);
        Assert.Equal(new CrossSource.Source.FileSource("/a/5"), CrossSource.Next(K(1, 4), known, src)?.Source);  // le fichier d'abord
        var six = CrossSource.Next(K(1, 5), known, src);
        Assert.Equal(K(1, 6), six?.Key);
        Assert.Null(six?.Source);                                                                               // à télécharger
        Assert.Equal(new CrossSource.Source.Stream("http://s/21"), CrossSource.Next(K(1, 6), known, src)?.Source);
        Assert.Equal(K(1, 5), CrossSource.Previous(K(2, 1), src)?.Key);
        Assert.Equal(new CrossSource.Source.Stream("http://s/4"), CrossSource.Previous(K(1, 5), src)?.Source);
        Assert.Null(CrossSource.Previous(K(1, 1), src));
    }

    [Fact]
    public void UpNextUsesTheTitleWhateverTheSource()
    {
        var known = Enumerable.Range(1, 10).Select(e => K(1, e)).Append(K(2, 1)).ToList();
        var src = CrossSource.Sources(new Dictionary<EpisodeKey, string> { [K(1, 10)] = "/s1e10" }, new Dictionary<EpisodeKey, string> { [K(2, 1)] = "http://s/21" });
        // S1E10 vu en fichier : à suivre, S2E1 (en streaming)
        var a = CrossSource.UpNext(new Dictionary<EpisodeKey, WatchPoint> { [K(1, 10)] = P(0, 10, true) }, known, src);
        Assert.Equal(K(2, 1), a?.Key);
        Assert.Equal(0, a?.Resume);
        // S2E1 commencé en streaming plus récemment : on le reprend à sa position
        var b = CrossSource.UpNext(new Dictionary<EpisodeKey, WatchPoint> { [K(1, 10)] = P(0, 10, true), [K(2, 1)] = P(900, 20) }, known, src);
        Assert.Equal(K(2, 1), b?.Key);
        Assert.Equal(900, b?.Resume);
        Assert.Null(CrossSource.UpNext(new Dictionary<EpisodeKey, WatchPoint>(), known, src));
        // E4 vu en streaming, E5 lancé automatiquement puis fermé après 3 s : à suivre, E5 (pas E6)
        var c = CrossSource.UpNext(new Dictionary<EpisodeKey, WatchPoint> { [K(1, 4)] = P(0, 10, true), [K(1, 5)] = P(3, 11) }, known, src);
        Assert.Equal(K(1, 5), c?.Key);
        Assert.Equal(0, c?.Resume);
    }

    /// Cas réel (9 déc.) : S7E8 vu en streaming, puis relance de l'app ; rien n'est encore chargé sur la série.
    [Fact]
    public void UpNextBeforeAnythingIsLoaded()
    {
        var watch = Enumerable.Range(1, 8).ToDictionary(e => K(7, e), e => P(0, e, true));
        var none = new Dictionary<EpisodeKey, CrossSource.Source>();
        var guess = CrossSource.UpNext(watch, [], none);
        Assert.Equal(K(7, 9), guess?.Key);
        Assert.Equal(0, guess?.Resume);
        var known = Enumerable.Range(1, 8).Select(e => K(7, e)).Append(K(8, 1)).ToList();
        Assert.Equal(K(8, 1), CrossSource.UpNext(watch, known, none)?.Key);
        Assert.Null(CrossSource.UpNext(watch, Enumerable.Range(1, 8).Select(e => K(7, e)).ToList(), none));
    }
}

/// Cas relevés par l'audit du modèle : numérotation, spéciaux, homonymes, années.
public class ModelAuditTests
{
    static VODEpisode Ep(int s, int e) => new($"{s}-{e}", s, e, "", null, null, null, "u");
    static EpisodeKey K(int s, int e) => new(s, e);

    [Fact]
    public void AbsoluteNumberingIsBroughtBackToSeasons()
    {
        var list = Enumerable.Range(1, 22).Select(e => Ep(1, e)).Concat(Enumerable.Range(23, 22).Select(e => Ep(2, e))).ToList();
        var r = XtreamParser.RenumberAbsolute(list);
        Assert.Equal(Enumerable.Range(1, 22), r.Where(x => x.Season == 2).Select(x => x.Episode));
        Assert.Equal(Enumerable.Range(1, 22), r.Where(x => x.Season == 1).Select(x => x.Episode));
        // saison incomplète chez le fournisseur : ses numéros restent
        var partial = Enumerable.Range(1, 10).Select(e => Ep(1, e)).Concat(Enumerable.Range(5, 4).Select(e => Ep(2, e))).ToList();
        Assert.Equal([5, 6, 7, 8], XtreamParser.RenumberAbsolute(partial).Where(x => x.Season == 2).Select(x => x.Episode));
    }

    [Fact]
    public void SpecialsNeverChainIn()
    {
        var src = CrossSource.Sources(new Dictionary<EpisodeKey, string> { [K(0, 1)] = "/special", [K(1, 1)] = "/s1e1" }, new Dictionary<EpisodeKey, string>());
        Assert.Null(CrossSource.Next(K(1, 1), [K(0, 2)], src)?.Key);
        Assert.Null(CrossSource.Previous(K(1, 1), src));
    }

    [Fact]
    public void HomonymsAndYearsDoNotMix()
    {
        var l = new VODLookup([
            new VODRef("us", IPTVKind.Series, "EN| The Office (2005)", tmdb: 2316),
            new VODRef("uk", IPTVKind.Series, "EN| The Office (2001)", tmdb: 2996),
            new VODRef("noid", IPTVKind.Series, "FR| The Office (2005)"),
            new VODRef("film", IPTVKind.Movie, "The Office (2005)"),
        ]);
        Assert.Equal(new HashSet<string> { "us", "noid" }, l.Find(IPTVKind.Series, 2316, ["The Office"], 2005).Select(r => r.Id).ToHashSet());
        Assert.Equal(["uk"], l.Find(IPTVKind.Series, 2996, ["The Office"], 2001).Select(r => r.Id));
        Assert.DoesNotContain(l.Find(IPTVKind.Series, 2316, ["The Office"], 2005), r => r.Kind == IPTVKind.Movie);
    }

    [Fact]
    public void StreamKeysAreTitles()
    {
        // la clé de suivi d'une lecture en streaming est celle du titre TMDb, pas celle du flux du fournisseur
        Assert.Equal(new TitleKey(MediaKind.Tv, 1100, K(4, 20)), TitleKey.FromId("tv:1100:4:20"));
        Assert.Null(TitleKey.FromId("xm123"));
    }
}
