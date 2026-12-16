using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using Microsoft.UI.Xaml;
using Strapontin.App.Ui;

namespace Strapontin.App;

/// Mises à jour intégrées, l'équivalent de Sparkle sur Mac : les releases GitHub « win-v… » du dépôt compilé dans
/// l'app, un installateur signé (UpdateFeed), vérifié avant d'être lancé. L'installateur remplace l'app puis la
/// relance ; le moteur de téléchargement continue pendant ce temps. Sans dépôt ni clé publique (compilation locale,
/// copie d'essai) le module reste éteint.
sealed class AppUpdater : Observable
{
    public static AppUpdater Shared { get; } = new();

    public static bool Available => !Essai.Enabled && Secrets.FeedRepository is { Length: > 0 } && Secrets.UpdatePublicKey is { Length: > 0 };

    bool checking;
    string? status;
    public bool Checking { get => checking; private set => Set(ref checking, value); }
    /// Dernier résultat d'une vérification demandée (« à jour », erreur…), affiché dans les réglages.
    public string? Status { get => status; private set => Set(ref status, value); }

    public bool AutomaticallyChecks
    {
        get => Defaults.Get<bool?>("autoUpdate") ?? true;
        set { Defaults.Set("autoUpdate", value); Raise(); }
    }

    public string CurrentVersion
    {
        get
        {
            var v = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
            return v.Split('+')[0];
        }
    }

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// Au lancement : une vérification discrète (la fenêtre n'apparaît que s'il y a une nouvelle version).
    public void Start()
    {
        if (!Available || !AutomaticallyChecks) return;
        UiThread.After(TimeSpan.FromSeconds(3), () => _ = CheckForUpdates(false));
    }

    public async Task CheckForUpdates(bool userInitiated)
    {
        if (!Available || Checking) return;
        Checking = true;
        Status = userInitiated ? "Recherche…" : Status;
        try
        {
            var release = await Latest();
            await UiThread.Switch();
            if (release == null || !UpdateFeed.IsNewer(release.Version, CurrentVersion))
            {
                if (userInitiated) Status = $"Strapontin est à jour (version {CurrentVersion}).";
                return;
            }
            Status = $"Version {release.Version} disponible.";
            await Offer(release);
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            if (userInitiated) Status = $"Vérification impossible : {e.Message}";
        }
        finally { Checking = false; }
    }

    static async Task<UpdateRelease?> Latest()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Secrets.FeedRepository}/releases?per_page=30");
        req.Headers.TryAddWithoutValidation("User-Agent", "Strapontin");
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        using var resp = await http.SendAsync(req).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return UpdateFeed.Latest(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    async Task Offer(UpdateRelease release)
    {
        var root = AppWindows.Main?.Content?.XamlRoot;
        var notes = release.Notes.Trim();
        if (notes.Length > 1200) notes = notes[..1200] + "…";
        var install = false;
        await Shell.Ask(root, $"Strapontin {release.Version} est disponible",
            $"Tu as la version {CurrentVersion}." + (notes.Length > 0 ? "\n\n" + notes : "") +
            "\n\nL'installation ferme Strapontin quelques secondes puis le relance ; les téléchargements continuent.",
            [new Shell.Choice("Installer maintenant", () => install = true)], "Plus tard");
        if (install) await Install(release);
    }

    async Task Install(UpdateRelease release)
    {
        Status = "Téléchargement de la mise à jour…";
        var dir = Path.Combine(Path.GetTempPath(), "Strapontin-Update");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, UpdateFeed.InstallerName);
        try
        {
            var data = await Download(release.InstallerUrl);
            var sig = await Download(release.SignatureUrl);
            await UiThread.Switch();
            // jamais lancé si la signature ne correspond pas à la clé compilée dans l'app
            if (!UpdateFeed.Verify(data, sig, Secrets.UpdatePublicKey!))
            {
                Status = "Mise à jour refusée : sa signature ne correspond pas. Rien n'a été installé.";
                await Shell.Tell(AppWindows.Main?.Content?.XamlRoot, "Mise à jour refusée", Status);
                return;
            }
            await File.WriteAllBytesAsync(file, data);
            await UiThread.Switch();
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            Status = $"Téléchargement impossible : {e.Message}";
            return;
        }
        // installation silencieuse ; l'installateur relance Strapontin à la fin
        Process.Start(new ProcessStartInfo(file, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS") { UseShellExecute = true });
        TorrentEngine.Shared.SurvivesRelaunch = true;
        Application.Current.Exit();
    }

    static async Task<byte[]> Download(string url)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Strapontin");
        using var resp = await http.SendAsync(req).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }
}
