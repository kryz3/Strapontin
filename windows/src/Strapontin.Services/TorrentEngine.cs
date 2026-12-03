using System.Diagnostics;
using System.Text.Json.Nodes;
using Strapontin.Core;

namespace Strapontin.Services;

/// Le moteur de téléchargement : Transmission embarqué dans Strapontin (par défaut, rien à installer ni régler),
/// ou qBittorrent si on préfère le sien.
///
/// Le démon Transmission tourne sans fenêtre, écoute seulement 127.0.0.1, avec un mot de passe tiré au hasard gardé
/// dans le dossier de l'app. Les fichiers en cours vont dans un dossier à part : la bibliothèque ne voit un film
/// qu'une fois complet. Par défaut il continue à partager quand Strapontin est fermé (bon pour le ratio).
public sealed class TorrentEngine : Observable
{
    public static TorrentEngine Shared { get; } = new();

    public enum Backend { Builtin, Qbittorrent }

    Backend backend;
    bool keepSeeding;
    string status = "";
    ITorrentClient? cached;
    Task<TransmissionClient>? starting;

    public Backend Current
    {
        get => backend;
        set { if (Set(ref backend, value)) { Defaults.Set("torrentBackend", value == Backend.Builtin ? "Intégré" : "qBittorrent"); cached = null; } }
    }
    public bool KeepSeeding { get => keepSeeding; set { if (Set(ref keepSeeding, value)) Defaults.Set("keepSeeding", value); } }
    public string Status { get => status; private set => Set(ref status, value); }

    /// Port RPC local. Réglable (« torrentPort ») pour faire tourner une copie d'essai à côté de la vraie app.
    public int Port => Defaults.Get<int?>("torrentPort") is int p and > 0 ? p : 9192;
    /// Port d'écoute des pairs (0 = celui de Transmission), même usage.
    public int PeerPort => Defaults.Get<int?>("torrentPeerPort") ?? 0;

    public string ConfigDir { get; } = Path.Combine(AppPaths.Data, "Transmission");
    public string IncompleteDir { get; }

    TorrentEngine()
    {
        backend = Defaults.Get<string>("torrentBackend") == "qBittorrent" ? Backend.Qbittorrent : Backend.Builtin;
        keepSeeding = Defaults.Get<bool?>("keepSeeding") ?? true;
        IncompleteDir = Path.Combine(ConfigDir, "En cours");
        try { Directory.CreateDirectory(IncompleteDir); } catch (IOException) { }
    }

    /// Prêt à télécharger ? (qBittorrent doit être branché dans ses réglages ; l'intégré l'est toujours)
    public bool Available => backend == Backend.Builtin ? DaemonBinary != null : AppSettings.Shared.QbitEnabled;

    /// Dossier par défaut des téléchargements : le premier dossier de la bibliothèque.
    public string DefaultDownloadDir => AppSettings.Shared.Folders.FirstOrDefault() ?? AppPaths.Downloads;

    /// Oublie le client : le prochain appel en recrée un (réglages qBittorrent modifiés, changement de moteur).
    public void Reset() => cached = null;

    public async Task<ITorrentClient> Client()
    {
        if (cached != null) return cached;
        switch (backend)
        {
            case Backend.Qbittorrent:
                var s = AppSettings.Shared;
                if (!s.QbitEnabled) throw new EngineException("Branche qBittorrent dans les réglages, ou repasse sur le moteur intégré.");
                return cached = new QbitClient(s.QbitURL, s.QbitUser, s.QbitPassword);
            default:
                var c = await StartDaemon();
                return cached = c;
        }
    }

    /// Le binaire : à côté de l'app (dossier engine), sinon une variable d'environnement (développement).
    public string? DaemonBinary
    {
        get
        {
            var exe = OperatingSystem.IsWindows() ? "transmission-daemon.exe" : "transmission-daemon";
            string?[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "engine", exe),
                Environment.GetEnvironmentVariable("STRAPONTIN_TRANSMISSION"),
                OperatingSystem.IsWindows() ? null : "/usr/bin/transmission-daemon",
            ];
            return candidates.FirstOrDefault(p => p != null && File.Exists(p));
        }
    }

    /// Windows ne laisse pas remplacer un programme en cours d'exécution : le démon (qui continue pendant une mise à
    /// jour, ou pour partager) tourne depuis une copie du dossier engine dans les données, une par version du moteur.
    /// L'installateur peut alors remplacer tout le dossier de l'app sans l'arrêter.
    static string Staged(string shipped)
    {
        if (!OperatingSystem.IsWindows()) return shipped;
        try
        {
            var src = Path.GetDirectoryName(shipped)!;
            var files = Directory.GetFiles(src);
            var stamp = files.Sum(f => new FileInfo(f).Length) ^ File.GetLastWriteTimeUtc(shipped).Ticks;
            var root = Path.Combine(AppPaths.Data, "Engine");
            var dest = Path.Combine(root, stamp.ToString("x"));
            var exe = Path.Combine(dest, Path.GetFileName(shipped));
            if (!File.Exists(exe))
            {
                var tmp = dest + ".tmp";
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                Directory.CreateDirectory(tmp);
                foreach (var f in files) File.Copy(f, Path.Combine(tmp, Path.GetFileName(f)));
                Directory.Move(tmp, dest);
            }
            // les copies d'anciennes versions du moteur (celle qui tourne encore est verrouillée : elle reste)
            foreach (var old in Directory.GetDirectories(root).Where(d => d != dest))
                try { Directory.Delete(old, true); } catch (Exception) { }
            return exe;
        }
        catch (Exception) { return shipped; }   // disque plein, droits… : depuis l'app, comme avant
    }

    string Credentials()
    {
        var path = Path.Combine(ConfigDir, "rpc-password");
        if (SecretFile.Read(path) is { } p) return p;
        var np = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        SecretFile.Write(np, path);
        return np;
    }

    string PidPath => Path.Combine(ConfigDir, "daemon.pid");

    /// Le démon noté dans daemon.pid, s'il tourne encore (et si c'est bien transmission, pas un numéro réattribué).
    Process? Daemon()
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(PidPath).Trim(), out var pid)) return null;
            var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.StartsWith("transmission", StringComparison.OrdinalIgnoreCase) ? p : null;
        }
        catch (Exception) { return null; }
    }

    /// Un démon d'avant répond mais refuse notre mot de passe (fichier effacé…) : on l'arrête pour en relancer un.
    async Task KillStaleDaemon()
    {
        if (Daemon() is not { } p) return;
        try { p.Kill(); } catch (Exception) { }
        for (var i = 0; i < 20 && !p.HasExited; i++) await Task.Delay(250);
    }

    Task<TransmissionClient> StartDaemon()
    {
        if (starting != null) return starting;
        starting = StartDaemonNow();
        _ = starting.ContinueWith(_ => UiThread.Post(() => starting = null), TaskScheduler.Default);
        return starting;
    }

    async Task<TransmissionClient> StartDaemonNow()
    {
        var password = Credentials();
        var c = new TransmissionClient("lecteur", password, $"http://127.0.0.1:{Port}/transmission/rpc");
        // déjà lancé (Strapontin relancé alors que le moteur partageait encore)
        try
        {
            await c.Version();
            await Configure(c);
            return c;
        }
        catch (TransmissionException e) when (e.Message == TransmissionException.BadLogin().Message)
        {
            await KillStaleDaemon();
        }
        catch (Exception)
        {
            // Pas de réponse ne veut pas dire absent : un démon occupé (vérification d'un gros torrent…) répond
            // en retard. En relancer un second donnait des démons en double, incapables de prendre le port.
            if (Daemon() != null || LocalPort.IsListening(Port))
            {
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(500);
                    try { await c.Version(); await Configure(c); return c; } catch (Exception) { }
                }
                throw new EngineException("Le moteur de téléchargement est occupé et ne répond pas encore ; nouvel essai dans un instant.");
            }
        }

        if (DaemonBinary is not { } shipped)
            throw new EngineException("Le moteur de téléchargement est absent de l'app. Réinstalle Strapontin, ou passe sur qBittorrent dans les réglages.");
        WriteSettings(password);
        UiThread.Post(() => Status = "Démarrage du moteur…");
        var bin = Staged(shipped);
        var psi = new ProcessStartInfo(bin)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(bin)!,
        };
        // au premier plan, sans fenêtre ; il survit à la fermeture de Strapontin (pas d'objet de tâche Windows), ce qui
        // permet de continuer à partager. Sinon AppWillTerminate() l'arrête.
        foreach (var a in new[] { "--foreground", "--config-dir", ConfigDir, "--logfile", Path.Combine(ConfigDir, "transmission.log") })
            psi.ArgumentList.Add(a);
        var proc = Process.Start(psi) ?? throw new EngineException("Le moteur de téléchargement n'a pas démarré.");
        try { File.WriteAllText(PidPath, proc.Id.ToString()); } catch (IOException) { }
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            try
            {
                await c.Version();
                await Configure(c);
                UiThread.Post(() => Status = "");
                return c;
            }
            catch (Exception) { }
        }
        UiThread.Post(() => Status = "");
        throw new EngineException($"Le moteur de téléchargement n'a pas démarré. Journal : {Path.Combine(ConfigDir, "transmission.log")}");
    }

    /// settings.json n'est lu qu'au démarrage du démon (et réécrit par lui à l'arrêt) : on l'écrit avant de lancer.
    void WriteSettings(string password)
    {
        var path = Path.Combine(ConfigDir, "settings.json");
        var s = Json.Load<JsonObject>(path) ?? [];
        s["rpc-enabled"] = true; s["rpc-port"] = Port; s["rpc-bind-address"] = "127.0.0.1";
        s["rpc-whitelist-enabled"] = true; s["rpc-whitelist"] = "127.0.0.1";
        s["rpc-authentication-required"] = true; s["rpc-username"] = "lecteur"; s["rpc-password"] = password;
        s["incomplete-dir"] = IncompleteDir; s["incomplete-dir-enabled"] = true; s["rename-partial-files"] = true;
        s["download-dir"] = DefaultDownloadDir; s["start-added-torrents"] = true;
        s["ratio-limit-enabled"] = false; s["idle-seeding-limit-enabled"] = false;
        s["message-level"] = 2;
        if (PeerPort > 0) { s["peer-port"] = PeerPort; s["peer-port-random-on-start"] = false; }
        Directory.CreateDirectory(ConfigDir);
        Json.Save(path, s);
    }

    /// Réglages qui peuvent changer pendant que le démon tourne (dossier de la bibliothèque déplacé, etc.).
    async Task Configure(TransmissionClient c) => await c.SetSession(new JsonObject
    {
        ["download-dir"] = DefaultDownloadDir, ["incomplete-dir"] = IncompleteDir,
        ["incomplete-dir-enabled"] = true, ["rename-partial-files"] = true,
    });

    /// Relance pour une mise à jour : le moteur continue, la nouvelle version s'y rebranche.
    public bool SurvivesRelaunch { get; set; }

    /// À la fermeture de l'app : moteur intégré arrêté seulement si on ne veut pas continuer à partager.
    public void AppWillTerminate()
    {
        if (backend != Backend.Builtin || keepSeeding || SurvivesRelaunch || cached is not TransmissionClient c) return;
        Task.Run(c.Shutdown).Wait(TimeSpan.FromSeconds(2));
    }
}

public sealed class EngineException(string message) : Exception(message);
