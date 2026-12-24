using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Strapontin.App.Ui;

/// Images de l'app : affiches et fonds locaux (cache de la bibliothèque), images TMDb, logos IPTV.
/// Gardées décodées en mémoire (les 400 dernières) ; une seule requête en vol par adresse. Une affiche déjà vue
/// s'affiche sans attendre, comme sur Mac.
static class Images
{
    const int Limit = 400;
    static readonly Dictionary<string, (BitmapImage Image, long Used)> cache = [];
    static readonly Dictionary<string, Task<BitmapImage?>> inflight = [];
    static readonly HashSet<string> missing = [];
    static long clock;
    static readonly HttpClient http = MakeClient();

    static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        return c;
    }

    /// Après un retéléchargement des visuels : les images absentes ont pu être mémorisées comme « rien ».
    public static void Forget()
    {
        cache.Clear();
        missing.Clear();
        Revision++;
        RevisionChanged?.Invoke();
    }

    public static int Revision { get; private set; }
    public static event Action? RevisionChanged;

    public static BitmapImage? Cached(string? key)
    {
        if (key == null || !cache.TryGetValue(key, out var hit)) return null;
        cache[key] = (hit.Image, ++clock);
        return hit.Image;
    }

    /// Une image par adresse (http…) ou chemin local ; null si elle n'existe pas ou ne se charge pas.
    public static Task<BitmapImage?> Load(string? key, int decodeWidth = 0)
    {
        if (string.IsNullOrEmpty(key) || missing.Contains(key)) return Task.FromResult<BitmapImage?>(null);
        if (Cached(key) is { } hit) return Task.FromResult<BitmapImage?>(hit);
        if (inflight.TryGetValue(key, out var t)) return t;
        t = Fetch(key, decodeWidth);
        inflight[key] = t;
        return t;
    }

    /// Préchargement (survol d'une affiche, rangée qui apparaît).
    public static void Prefetch(string? key) { if (key != null && Cached(key) == null) _ = Load(key); }

    static async Task<BitmapImage?> Fetch(string key, int decodeWidth)
    {
        BitmapImage? img = null;
        try
        {
            byte[]? data;
            if (key.StartsWith("http", StringComparison.Ordinal))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, key);
                // logos IPTV : même User-Agent que pour la playlist (certains serveurs refusent les clients inconnus)
                if (!key.Contains("tmdb.org", StringComparison.Ordinal))
                    req.Headers.TryAddWithoutValidation("User-Agent", LiveOptions.DefaultUserAgent);
                using var resp = await http.SendAsync(req).ConfigureAwait(false);
                data = resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false) : null;
                if (data == null) Trace(key, $"HTTP {(int)resp.StatusCode}");
            }
            else
            {
                data = File.Exists(key) ? await File.ReadAllBytesAsync(key).ConfigureAwait(false) : null;
            }
            await UiThread.Switch();
            if (data is { Length: > 0 })
            {
                img = await Img.FromBytes(data, decodeWidth);
                if (img == null) Trace(key, $"décodage impossible ({data.Length} octets)");
            }
        }
        catch (Exception e) { await UiThread.Switch(); Trace(key, $"{e.GetType().Name} {e.Message}"); }
        inflight.Remove(key);
        if (img == null) { missing.Add(key); return null; }
        cache[key] = (img, ++clock);
        if (cache.Count > Limit)
        {
            foreach (var old in cache.OrderBy(kv => kv.Value.Used).Take(cache.Count - Limit).Select(kv => kv.Key).ToList())
                cache.Remove(old);
        }
        return img;
    }

    /// Copie d'essai : les premières images ratées, dans le journal (sans l'adresse complète des logos).
    static int traced;
    static void Trace(string key, string why)
    {
        if (!Essai.Enabled || traced++ >= 6) return;
        var where = key.StartsWith("http", StringComparison.Ordinal) ? new Uri(key).Host + new Uri(key).AbsolutePath : Path.GetFileName(key);
        Essai.Say($"image ratée {where} : {why}");
    }

    /// Une image qui apparaît en fondu quand elle arrive ; vide en attendant (le fond de la carte se voit).
    public static Image View(string? key, Stretch stretch = Stretch.UniformToFill, int decodeWidth = 0, Action? failed = null)
    {
        var img = new Image { Stretch = stretch };
        Bind(img, key, decodeWidth, failed);
        return img;
    }

    public static void Bind(Image img, string? key, int decodeWidth = 0, Action? failed = null)
    {
        img.Tag = key;
        if (Cached(key) is { } hit) { img.Source = hit; img.Opacity = 1; return; }
        img.Source = null;
        if (key == null) { failed?.Invoke(); return; }
        img.Opacity = 0;
        img.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(250) };
        _ = Apply(img, key, decodeWidth, failed);
    }

    static async Task Apply(Image img, string key, int decodeWidth, Action? failed)
    {
        var bmp = await Load(key, decodeWidth);
        if (!Equals(img.Tag, key)) return;   // l'image montre déjà autre chose
        if (bmp == null) { failed?.Invoke(); return; }
        img.Source = bmp;
        img.Opacity = 1;
    }

    /// Affiche locale d'une fiche de la bibliothèque (téléchargée par le scan), sinon celle de TMDb.
    public static string? Poster(Media? m)
    {
        if (m?.PosterPath == null) return null;
        var local = LibraryStore.Shared.PosterPath(m);
        return File.Exists(local) ? local : TMDbClient.ImageUrl(m.PosterPath, "w342");
    }

    public static string? Backdrop(Media? m, string size = "w1280")
    {
        if (m?.BackdropPath == null) return null;
        var local = LibraryStore.Shared.BackdropPath(m);
        return File.Exists(local) ? local : TMDbClient.ImageUrl(m.BackdropPath, size);
    }
}
