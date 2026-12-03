using System.Text.Json;
using System.Text.Json.Nodes;
using Strapontin.Core;

namespace Strapontin.Services;

/// Réglages persistés (settings.json dans le dossier de l'app), mêmes clés et mêmes valeurs par défaut que le Mac.
public sealed class AppSettings : Observable
{
    public static AppSettings Shared { get; } = new();
    // une propriété : Shared (au-dessus) est construit avant les champs statiques déclarés après lui
    static string FilePath => AppPaths.File("settings.json");
    readonly JsonObject raw;
    bool loading = true;

    List<string> folders;
    string tmdbKey, tmdbLanguage, omdbKey, hwdec, audioLangs, subLangs, openSubtitlesKey, onlineSubLangs, qbitURL, qbitUser, qbitPassword;
    int rescanMinutes;
    bool highQuality, autoplayNext, detectIntros, passthrough, qbitEnabled;
    double volume;

    public List<string> Folders { get => folders; set { if (Set(ref folders, value)) Save(); } }
    /// Clé TMDb saisie dans les réglages (vide = celle fournie à la compilation, voir Secrets).
    public string TMDbKey { get => tmdbKey; set { if (Set(ref tmdbKey, value)) Save(); } }
    /// La clé réellement utilisée.
    public string EffectiveTMDbKey => TMDbKey.Trim() is { Length: > 0 } k ? k : Secrets.TMDbKey;
    public string TMDbLanguage { get => tmdbLanguage; set { if (Set(ref tmdbLanguage, value)) Save(); } }
    public string OmdbKey { get => omdbKey; set { if (Set(ref omdbKey, value)) Save(); } }
    public int RescanMinutes { get => rescanMinutes; set { if (Set(ref rescanMinutes, value)) Save(); } }

    public string Hwdec { get => hwdec; set { if (Set(ref hwdec, value)) Save(); } }
    public bool HighQuality { get => highQuality; set { if (Set(ref highQuality, value)) Save(); } }
    /// Enchaîner l'épisode suivant tout seul.
    public bool AutoplayNext { get => autoplayNext; set { if (Set(ref autoplayNext, value)) Save(); } }
    /// Repérer intros et génériques à l'oreille, en arrière-plan.
    public bool DetectIntros { get => detectIntros; set { if (Set(ref detectIntros, value)) Save(); } }
    public bool Passthrough { get => passthrough; set { if (Set(ref passthrough, value)) Save(); } }
    public string AudioLangs { get => audioLangs; set { if (Set(ref audioLangs, value)) Save(); } }
    public string SubLangs { get => subLangs; set { if (Set(ref subLangs, value)) Save(); } }
    /// Sous-titres en ligne (OpenSubtitles.com) : clé API et langues cherchées, dans l'ordre.
    public string OpenSubtitlesKey { get => openSubtitlesKey; set { if (Set(ref openSubtitlesKey, value)) Save(); } }
    public string OnlineSubLangs { get => onlineSubLangs; set { if (Set(ref onlineSubLangs, value)) Save(); } }
    public string EffectiveOpenSubtitlesKey => OpenSubtitlesKey.Trim() is { Length: > 0 } k ? k : Secrets.OpenSubtitlesKey;
    public double Volume { get => volume; set { if (Set(ref volume, value)) Save(); } }

    public bool QbitEnabled { get => qbitEnabled; set { if (Set(ref qbitEnabled, value)) Save(); } }
    public string QbitURL { get => qbitURL; set { if (Set(ref qbitURL, value)) Save(); } }
    public string QbitUser { get => qbitUser; set { if (Set(ref qbitUser, value)) Save(); } }
    public string QbitPassword { get => qbitPassword; set { if (Set(ref qbitPassword, value)) Save(); } }

    /// Réglages lus par d'autres parties de l'app (moteur, indexeur…) sans propriété dédiée ici.
    public string? Get(string key) => raw[key]?.GetValueKind() == JsonValueKind.String ? raw[key]!.GetValue<string>() : raw[key]?.ToJsonString();
    public bool? GetBool(string key) => raw[key]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? raw[key]!.GetValue<bool>() : null;
    public void SetValue(string key, JsonNode? value) { raw[key] = value; Save(); Raise(key); }

    AppSettings()
    {
        raw = Json.Load<JsonObject>(FilePath) ?? [];
        string S(string k, string d) => raw[k]?.GetValueKind() == JsonValueKind.String ? raw[k]!.GetValue<string>() : d;
        bool B(string k, bool d) => raw[k]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? raw[k]!.GetValue<bool>() : d;
        double D(string k, double d) => raw[k]?.GetValueKind() == JsonValueKind.Number ? raw[k]!.GetValue<double>() : d;
        folders = raw["folders"] is JsonArray a ? a.Select(x => x?.GetValue<string>()).OfType<string>().ToList() : [.. AppPaths.DefaultFolders];
        if (Essai.Enabled)
            Essai.Say($"réglages {FilePath} : {(File.Exists(FilePath) ? $"{raw.Count} clés" : "absent")}, dossiers {string.Join(" | ", folders)}");
        tmdbKey = S("tmdbKey", "");
        tmdbLanguage = S("tmdbLanguage", "fr-FR");
        omdbKey = S("omdbKey", "");
        rescanMinutes = (int)D("rescanMinutes", 15);
        hwdec = S("hwdec", "auto-safe");
        highQuality = B("highQuality", true);
        autoplayNext = B("autoplayNext", true);
        detectIntros = B("detectIntros", true);
        passthrough = B("passthrough", false);
        audioLangs = S("audioLangs", "fre,fra,fr,eng,en");
        subLangs = S("subLangs", "fre,fra,fr");
        openSubtitlesKey = S("openSubtitlesKey", "");
        onlineSubLangs = S("onlineSubLangs", "fr,en");
        volume = D("volume", 100);
        qbitEnabled = B("qbitEnabled", false);
        qbitURL = S("qbitURL", "http://127.0.0.1:8080");
        qbitUser = S("qbitUser", "admin");
        qbitPassword = S("qbitPassword", "");
        loading = false;
    }

    void Save()
    {
        if (loading) return;
        raw["folders"] = new JsonArray(folders.Select(f => (JsonNode)f).ToArray());
        raw["tmdbKey"] = tmdbKey;
        raw["tmdbLanguage"] = tmdbLanguage;
        raw["omdbKey"] = omdbKey;
        raw["rescanMinutes"] = rescanMinutes;
        raw["hwdec"] = hwdec;
        raw["highQuality"] = highQuality;
        raw["autoplayNext"] = autoplayNext;
        raw["detectIntros"] = detectIntros;
        raw["passthrough"] = passthrough;
        raw["audioLangs"] = audioLangs;
        raw["subLangs"] = subLangs;
        raw["openSubtitlesKey"] = openSubtitlesKey;
        raw["onlineSubLangs"] = onlineSubLangs;
        raw["volume"] = volume;
        raw["qbitEnabled"] = qbitEnabled;
        raw["qbitURL"] = qbitURL;
        raw["qbitUser"] = qbitUser;
        raw["qbitPassword"] = qbitPassword;
        Json.Save(FilePath, raw);
    }

    /// Les options du lecteur tirées des réglages.
    public Strapontin.Mpv.PlayerOptions PlayerOptions => new()
    {
        Hwdec = Hwdec, AudioLangs = AudioLangs, SubLangs = SubLangs, Volume = Volume, HighQuality = HighQuality,
        Passthrough = Passthrough, LogDirectory = AppPaths.Logs,
        ScreenshotDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
    };
}
