using Strapontin.Core;

namespace Strapontin.Services;

/// « Mes préférences » (langue, qualité, tailles) et les choix propres à chaque film ou série, qui passent avant.
/// Une seule source pour la fiche, le téléchargement (à la main ou automatique via Ma liste), l'ordre des versions en
/// streaming et les pistes du lecteur.
public sealed class MyPrefs : Observable
{
    public static MyPrefs Shared { get; } = new();
    const string MineKey = "myPreferences", ChoicesKey = "titleChoices";

    MyPreferences mine;
    Dictionary<string, TitleChoice> choices;
    bool migrating;

    public MyPreferences Mine
    {
        get => mine;
        set
        {
            var old = mine;
            if (!Set(ref mine, value)) return;
            MineChanged(old);
        }
    }

    public IReadOnlyDictionary<string, TitleChoice> Choices => choices;

    MyPrefs()
    {
        mine = Defaults.Get<MyPreferences>(MineKey) ?? new MyPreferences();   // réglé juste après par la migration
        choices = Defaults.Get<Dictionary<string, TitleChoice>>(ChoicesKey) ?? [];
    }

    /// Première ouverture avec « Mes préférences » : on reprend les réglages d'avant, sans rien écraser.
    public void MigrateIfNeeded()
    {
        if (Defaults.Has(MineKey)) { PushToTracker(); return; }
        var tracker = TrackerModel.Shared;
        var m = new MyPreferences
        {
            Language = LanguagePrefExt.Migrated(tracker.Prefs.Languages),
            Quality = tracker.Prefs.Quality,
        };
        if (tracker.Prefs.MaxSizeGB > 0) m.MaxMovieGB = tracker.Prefs.MaxSizeGB;
        if (tracker.Prefs.MaxEpisodeGB > 0) m.MaxEpisodeGB = tracker.Prefs.MaxEpisodeGB;
        foreach (var f in tracker.Follows)
            if (f.Quality is { } q) choices[f.Id] = (choices.GetValueOrDefault(f.Id) ?? new TitleChoice()) with { Quality = q };
        SaveChoices();
        migrating = true;
        Mine = m;
        migrating = false;
    }

    void MineChanged(MyPreferences old)
    {
        Defaults.Set(MineKey, mine);
        // la langue choisie règle aussi les pistes du lecteur (sauf à la migration : les codes d'avant restent)
        if (!migrating && mine.Language != old.Language)
        {
            AppSettings.Shared.AudioLangs = mine.Language.AudioCodes();
            AppSettings.Shared.SubLangs = mine.Language.SubtitleCodes();
        }
        PushToTracker();
    }

    /// Les préférences générales de téléchargement suivent « Mes préférences ».
    void PushToTracker()
    {
        var t = TrackerModel.Shared;
        var p = t.Prefs.Applying(mine, null);
        if (!Same(p, t.Prefs)) t.Prefs = p;
    }

    static bool Same(GrabPreferences a, GrabPreferences b) => Json.Serialize(a) == Json.Serialize(b);

    // MARK: choix par titre (clé « movie:ID » ou « tv:ID » : une série vaut pour tous ses épisodes)

    public TitleChoice? Choice(string key) => choices.TryGetValue(key, out var c) && !c.IsEmpty ? c : null;

    public void Update(string key, Func<TitleChoice, TitleChoice> change)
    {
        var c = change((choices.GetValueOrDefault(key) ?? new TitleChoice()) with { });
        if (c.IsEmpty) choices.Remove(key); else choices[key] = c;
        if (key.StartsWith("tv:", StringComparison.Ordinal) || key.StartsWith("movie:", StringComparison.Ordinal))
            TrackerModel.Shared.SyncQuality(c.Quality, key);
        SaveChoices();
        Raise(nameof(Choices));
    }

    /// « Réinitialiser les choix pour ce titre » : retour aux préférences générales, pistes du lecteur comprises.
    public void Reset(string key)
    {
        choices.Remove(key);
        TrackerModel.Shared.SyncQuality(null, key);
        SeriesTracks.Clear(key);
        SaveChoices();
        Raise(nameof(Choices));
    }

    void SaveChoices() => Defaults.Set(ChoicesKey, choices);

    public LanguagePref Language(string? key) => (key is null ? null : Choice(key)?.Language) ?? mine.Language;
    public QualityChoice Quality(string? key) => (key is null ? null : Choice(key)?.Quality) ?? mine.Quality;

    /// Préférences de téléchargement pour ce titre.
    public GrabPreferences Grab(string key) => TrackerModel.Shared.Prefs.Applying(mine, Choice(key));

    /// Codes audio et sous-titres pour mpv : ceux de la langue choisie pour ce titre, sinon ceux des réglages.
    public (string Audio, string Subs, string Matching) TrackCodes(string? key)
    {
        if (key is not null && Choice(key)?.Language is { } l) return (l.AudioCodes(), l.SubtitleCodes(), l.SubsWithMatchingAudio());
        var s = AppSettings.Shared;
        return (s.AudioLangs, s.SubLangs, mine.Language.SubsWithMatchingAudio());
    }

    /// Une ligne discrète pour la fiche : « Pour cette série : VOSTFR · Streaming · 4K si disponible ».
    public string? Summary(string key, MediaKind kind)
    {
        var parts = new List<string>();
        var c = Choice(key);
        if (c?.Language is { } l) parts.Add(l.Short());
        if (c?.Source == TitleChoice.SourceKind.Stream) parts.Add("Streaming" + (c.StreamVersion is { } v ? $" {v}" : ""));
        else if (c?.StreamVersion is { } v2) parts.Add($"version {v2} en streaming");
        else if (c?.Source == TitleChoice.SourceKind.File) parts.Add("Fichier");
        if (c?.Quality is { } q) parts.Add(q.Label());
        if (SeriesTracks.Get(key) is { } t)
        {
            if (t.Audio?.Language is { } a) parts.Add($"audio {a}");
            if (t.Subtitle?.Language is { } s) parts.Add($"sous-titres {s}");
            else if (t.Subtitle == null && t.Audio != null) parts.Add("sans sous-titres");
        }
        if (parts.Count == 0) return null;
        return (kind == MediaKind.Tv ? "Pour cette série : " : "Pour ce film : ") + string.Join(" · ", parts);
    }
}

/// Pistes retenues par titre (« tv:ID » pour toute une série, « movie:ID »), choisies dans le lecteur.
public static class SeriesTracks
{
    const string Key = "seriesTracks";

    static Dictionary<string, RememberedTracks> All() => Defaults.Get<Dictionary<string, RememberedTracks>>(Key) ?? [];

    public static void Clear(string mediaKey)
    {
        var all = All();
        if (all.Remove(mediaKey)) Defaults.Set(Key, all);
    }

    public static RememberedTracks? Get(string mediaKey) => All().GetValueOrDefault(mediaKey);

    public static void Set(string mediaKey, RememberedTracks tracks)
    {
        var all = All();
        all[mediaKey] = tracks;
        Defaults.Set(Key, all);
    }
}
