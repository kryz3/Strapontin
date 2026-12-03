using System.Text.RegularExpressions;
using Strapontin.Core;

namespace Strapontin.Services;

/// D'où peut venir la vidéo d'un titre : un fichier téléchargé, ou une version en streaming. Toujours dans cet
/// ordre (la meilleure d'abord) ; la reprise est celle du titre, quelle que soit la source choisie.
public sealed record SourceOption(bool IsFile, string Target, string Label)
{
    public string Id => (IsFile ? "f:" : "s:") + Target;
    /// Le mot du bouton : « Fichier » ou « Streaming ».
    public string Short => IsFile ? "Fichier" : "Streaming";
}

public static partial class Sources
{
    /// « Full HD · MULTI » d'après un nom de fichier ou de version (rien si on ne sait pas).
    public static string Detail(string name)
    {
        var d = IPTVVOD.SourceLabel(name);
        return d == "Standard" ? "" : d;
    }

    /// Les sources connues tout de suite (sans réseau) : fichiers, versions en streaming déjà chargées.
    public static List<SourceOption> Now(TitleKey k, IReadOnlyList<string> titles, int? year)
    {
        var outp = Watch.Files(k).Select(f =>
        {
            var d = Detail(f.FileName);
            return new SourceOption(true, f.Path, "Fichier téléchargé" + (d.Length == 0 ? "" : $" · {d}"));
        }).ToList();
        switch (k.Kind)
        {
            case MediaKind.Movie:
                foreach (var r in IPTVVOD.Find(MediaKind.Movie, k.TmdbId, titles, year))
                    if (IPTVStore.Shared.Url(r) is { } u) outp.Add(new SourceOption(false, u, StreamLabel(r.Name)));
                break;
            case MediaKind.Tv:
                if (k.Episode is not { } e) break;
                foreach (var r in SeriesStreams.Of(k.TmdbId).Refs)
                    if (IPTVStore.Shared.Episodes.GetValueOrDefault(r.Id)?.FirstOrDefault(x => x.Season == e.Season && x.Episode == e.Episode) is { } ep)
                        outp.Add(new SourceOption(false, ep.Url, StreamLabel(r.Name)));
                break;
        }
        return Arrange(Dedupe(outp), k);
    }

    /// Fichier d'abord (s'il est téléchargé), sauf si on a choisi le streaming pour ce titre ; les versions en
    /// streaming dans l'ordre de Mes préférences (langue, puis qualité), celle choisie pour ce titre en tête.
    public static List<SourceOption> Arrange(IEnumerable<SourceOption> list, TitleKey k)
    {
        var prefs = MyPrefs.Shared;
        var c = prefs.Choice(k.MediaKey);
        var all = list.ToList();
        var files = all.Where(o => o.IsFile).ToList();
        var streams = StreamRank.Order(all.Where(o => !o.IsFile), o => o.Label, o => VersionLabel(o.Label),
                                       prefs.Language(k.MediaKey), prefs.Quality(k.MediaKey), c?.StreamVersion);
        return c?.Source == TitleChoice.SourceKind.Stream ? [.. streams, .. files] : [.. files, .. streams];
    }

    [GeneratedRegex(@" \(\d+\)$")]
    private static partial Regex DupNumber();

    /// « Full HD · VOSTFR » : ce qui distingue une version en streaming (sans le numéro ajouté aux doublons).
    public static string VersionLabel(string label)
    {
        var l = label.Replace("Streaming", "").Trim();
        if (l.StartsWith('·')) l = l[1..].Trim();
        return DupNumber().Replace(l, "");
    }

    /// Un choix fait à la main (menu « Lire depuis », colonne Source du lecteur) est retenu pour le titre.
    public static void Remember(SourceOption o, TitleKey k, IReadOnlyList<SourceOption> among)
    {
        if (among.Count <= 1) return;
        var hasFile = among.Any(x => x.IsFile);
        MyPrefs.Shared.Update(k.MediaKey, c =>
        {
            if (o.IsFile) return c with { Source = null, StreamVersion = null };
            // le streaming quand un fichier existe : on le retient ; sinon seule la version compte
            var v = VersionLabel(o.Label);
            return c with { Source = hasFile ? TitleChoice.SourceKind.Stream : c.Source, StreamVersion = v.Length == 0 ? null : v };
        });
    }

    /// Toutes les sources, en chargeant au besoin les épisodes de chaque version de la série.
    public static async Task<List<SourceOption>> All(TitleKey k, IReadOnlyList<string> titles, int? year)
    {
        if (k.Kind == MediaKind.Tv && k.Episode is { } e)
        {
            var s = SeriesStreams.Of(k.TmdbId);
            await s.Load(k.TmdbId, titles, year);
            foreach (var r in s.Refs.ToList()) await s.Episode(e.Season, e.Episode, r);
        }
        return Now(k, titles, year);
    }

    public static string StreamLabel(string name)
    {
        var d = Detail(name);
        return "Streaming" + (d.Length == 0 ? "" : $" · {d}");
    }

    static List<SourceOption> Dedupe(List<SourceOption> list)
    {
        var seen = new HashSet<string>();
        // deux versions au même libellé : le nom du fournisseur ne dit rien à l'utilisateur, on numérote
        var count = new Dictionary<string, int>();
        return list.Where(o => seen.Add(o.Id)).Select(o =>
        {
            count[o.Label] = count.GetValueOrDefault(o.Label) + 1;
            return count[o.Label] > 1 ? o with { Label = $"{o.Label} ({count[o.Label]})" } : o;
        }).ToList();
    }

    /// Lire ce titre depuis cette source, à la position du titre.
    public static void Play(SourceOption o, TitleKey k, string title)
    {
        if (o.IsFile)
        {
            if (LibraryStore.Shared.Items.FirstOrDefault(i => i.Files.Any(f => f.Path == o.Target)) is not { } item) return;
            Playback.Play(item, item.Files.First(f => f.Path == o.Target), resume: true);
        }
        else
        {
            IPTVVOD.Play(o.Target, k.MediaKey, title, k.Episode == null ? null : PlayItem.Stream(o.Target, title, k).Subtitle,
                         Watch.StreamKey(k));
        }
    }
}
