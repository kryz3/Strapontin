namespace Strapontin.Core;

/// Une source de releases : un indexeur Torznab, ou un site public lu d'après sa définition.
public interface IIndexerSource
{
    List<int> MovieCategories { get; }
    List<int> TvCategories { get; }
    Task<List<TorznabItem>> Search(string query, IEnumerable<int>? categories = null, int limit = 100, int offset = 0);
    Task<List<TorznabItem>> SearchMovie(string title, int? year, int? tmdbId, string? imdbId);
    Task<List<TorznabItem>> SearchTV(string title, IEnumerable<string>? otherTitles, int? season, int? episode,
                                     string? imdbId, int? tvdbId = null);
    Task<TorrentPayload> FetchTorrent(TorznabItem item);
}

public enum IndexerKind
{
    /// API Torznab : l'indexeur lui-même, ou Jackett / Prowlarr.
    Torznab,
    /// Site public lu dans l'app, d'après sa définition Prowlarr / Jackett (pas de clé).
    Site,
}

/// Réglages d'une source, enregistrés avec l'app (la clé, elle, est dans son propre fichier). Mêmes champs que sur Mac.
public sealed record IndexerConfig
{
    /// La source reprise des versions à un seul indexeur : sa clé reste dans « indexer-key ».
    public const string PrimaryId = "principal";

    public string Id { get; init; } = System.Guid.NewGuid().ToString();
    public string Name { get; set; } = "";
    public IndexerKind Kind { get; set; } = IndexerKind.Torznab;
    /// URL complète de l'API Torznab ; pour un site, son adresse (vide = la première de la définition).
    public string Endpoint { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// Catégories Newznab, séparées par des virgules (vide = 2000 pour les films, 5000 pour les séries).
    public string MovieCategories { get; set; } = "";
    public string TvCategories { get; set; } = "";
    /// Venue de la configuration de compilation, tant qu'on n'y a pas touché.
    public bool FromBuild { get; set; }
    /// Site : nom de la définition chez Prowlarr (ou adresse du fichier), et son contenu YAML.
    public string? DefinitionId { get; set; }
    public string? Definition { get; set; }

    /// Réglages des versions à un seul indexeur → première source de la liste. Rien de réglé = liste vide.
    public static List<IndexerConfig> Migrate(string? endpoint, string? movieCategories, string? tvCategories, bool fromBuild, bool hasKey)
    {
        var e = (endpoint ?? "").Trim();
        if (e.Length == 0 && !hasKey) return [];
        var host = Uri.TryCreate(e, UriKind.Absolute, out var u) ? u.Host : "";
        return [new() { Id = PrimaryId, Name = host.Length > 0 ? host : "Indexeur", Endpoint = e,
                        MovieCategories = movieCategories ?? "", TvCategories = tvCategories ?? "", FromBuild = fromBuild }];
    }

    public static List<int> Categories(string s) =>
        s.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var n) ? (int?)n : null).OfType<int>().ToList();
}

/// Plusieurs sources interrogées ensemble, dans l'ordre de priorité. Une source en panne ne fait jamais échouer la
/// recherche : on garde ce que les autres ont trouvé (sources de secours), et l'erreur n'est levée que si toutes ont
/// échoué. Les doublons (même empreinte, ou même nom de release) sont gardés une fois, chez la source la plus prioritaire.
public sealed class IndexerPool(IReadOnlyList<IndexerPool.Entry> entries)
{
    public sealed record Entry(string Id, string Name, IIndexerSource Source);

    public IReadOnlyList<Entry> Entries { get; } = entries;
    /// Sources en échec lors de la dernière recherche : nom → message.
    public IReadOnlyList<(string Name, string Message)> Failures { get; private set; } = [];

    /// Recherche libre (`query` vide = derniers ajouts). `kind` null = films et séries.
    public Task<List<TorznabItem>> Search(string query, MediaKind? kind, int limit = 100) => Gather(s =>
    {
        List<int> cats = kind == MediaKind.Movie ? s.MovieCategories : kind == MediaKind.Tv ? s.TvCategories : [.. s.MovieCategories, .. s.TvCategories];
        return s.Search(query, cats, limit);
    });

    public IReadOnlyList<string> Names => [.. Entries.Select(e => e.Name)];

    /// `otherTitles` : le titre français d'un film étranger, etc. Les sites qui nomment leurs releases dans leur langue
    /// ne trouvent rien avec le seul titre original.
    public Task<List<TorznabItem>> SearchMovie(string title, int? year, int? tmdbId, string? imdbId, IEnumerable<string>? otherTitles = null)
    {
        var seen = new HashSet<string> { title.ToLowerInvariant() };
        var others = (otherTitles ?? []).Where(x => x.Length > 0 && seen.Add(x.ToLowerInvariant())).ToList();
        return Gather(async s =>
        {
            var all = await s.SearchMovie(title, year, tmdbId, imdbId);
            var ids = all.Select(x => x.Id).ToHashSet();
            foreach (var other in others)
            {
                List<TorznabItem> more;
                try { more = await s.SearchMovie(other, year, null, null); } catch (Exception) { continue; }
                foreach (var it in more) if (ids.Add(it.Id)) all.Add(it);
            }
            return all;
        });
    }

    public Task<List<TorznabItem>> SearchTV(string title, IEnumerable<string>? otherTitles, int? season, int? episode,
                                            string? imdbId, int? tvdbId = null)
    {
        var others = otherTitles?.ToList();
        return Gather(s => s.SearchTV(title, others, season, episode, imdbId, tvdbId));
    }

    /// Le .torrent (ou le magnet) chez la source qui a donné ce résultat.
    public Task<TorrentPayload> FetchTorrent(TorznabItem item)
    {
        var e = Entries.FirstOrDefault(x => x.Id == item.SourceId) ?? Entries.FirstOrDefault() ?? throw TorznabException.NoKey();
        return e.Source.FetchTorrent(item);
    }

    /// Au-delà, une source est laissée de côté pour cette recherche (les autres ne l'attendent pas indéfiniment).
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(25);

    public sealed class NoAnswer() : Exception("aucune réponse");
    public sealed class SourceTimeout() : Exception("pas de réponse à temps");

    /// Ce que chaque source a répondu à la dernière recherche (« Site : 12 en 1,3 s », « Site : échec (…) »), pour le journal.
    public IReadOnlyList<string> Report { get; private set; } = [];

    static async Task<T> WithTimeout<T>(TimeSpan limit, Func<Task<T>> op)
    {
        var work = op();
        var done = await Task.WhenAny(work, Task.Delay(limit));
        if (done != work) { _ = work.ContinueWith(x => _ = x.Exception, TaskScheduler.Default); throw new SourceTimeout(); }
        return await work;
    }

    async Task<List<TorznabItem>> Gather(Func<IIndexerSource, Task<List<TorznabItem>>> op)
    {
        if (Entries.Count == 0) throw TorznabException.NoKey();
        var limit = Timeout;
        var tasks = Entries.Select(async e =>
        {
            var t0 = System.Diagnostics.Stopwatch.StartNew();
            try { return (e, (List<TorznabItem>?)await WithTimeout(limit, () => op(e.Source)), (Exception?)null, t0.Elapsed.TotalSeconds); }
            catch (Exception ex) { return (e, null, ex, t0.Elapsed.TotalSeconds); }
        }).ToList();
        var outcomes = await Task.WhenAll(tasks);
        var lists = new List<List<TorznabItem>>();
        var failed = new List<(string, string)>();
        var lines = new List<string>();
        Exception? first = null;
        foreach (var (e, items, ex, dt) in outcomes)
        {
            var took = string.Create(System.Globalization.CultureInfo.GetCultureInfo("fr-FR"), $" en {dt:0.0} s");
            if (items != null)
            {
                lists.Add([.. items.Select(it => it with { SourceId = e.Id })]);
                lines.Add($"{e.Name} : {items.Count}{took}");
            }
            else
            {
                var err = ex ?? new NoAnswer();
                failed.Add((e.Name, err.Message));
                lines.Add($"{e.Name} : échec ({err.Message}){took}");
                first ??= err;
            }
        }
        Failures = failed;
        Report = lines;
        if (lists.Count == 0 && first != null) throw first;
        return Merge(lists);
    }

    /// Réunit les listes dans l'ordre de priorité, sans doublon.
    public static List<TorznabItem> Merge(IEnumerable<List<TorznabItem>> lists)
    {
        var seen = new HashSet<string>();
        var output = new List<TorznabItem>();
        foreach (var list in lists)
            foreach (var it in list)
            {
                var keys = new List<string> { "n:" + it.ReleaseName.ToLowerInvariant() };
                if (it.InfoHash is { } h) keys.Add("h:" + h.ToLowerInvariant());
                if (keys.Any(seen.Contains)) continue;
                seen.UnionWith(keys);
                output.Add(it);
            }
        return output;
    }
}
