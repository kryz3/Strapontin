using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Strapontin.Core;

namespace Strapontin.Mpv;

public sealed record Track(int Id, string Type, string Label, bool Selected, TrackTraits Traits);

/// Réglages du lecteur qui deviennent des options de mpv.
public sealed record PlayerOptions
{
    public string Hwdec { get; init; } = "auto-safe";
    public string AudioLangs { get; init; } = "fre,fra,fr";
    public string SubLangs { get; init; } = "";
    public double Volume { get; init; } = 100;
    public bool HighQuality { get; init; } = true;
    public bool Passthrough { get; init; }
    /// Dossier du journal de mpv (réécrit à chaque lecture), ou rien.
    public string? LogDirectory { get; init; }
    public string? ScreenshotDirectory { get; init; }
}

/// Enveloppe de libmpv : le fichier est lu tel quel (pas de transcodage).
///
/// Comme sur Mac, aucun appel à mpv ne doit bloquer le fil de l'interface : commandes, lectures de propriétés et
/// destruction passent par un fil à part (file série) ; les résultats et les évènements reviennent par le
/// contexte de synchronisation donné (le fil de l'interface), dans l'ordre.
public sealed class MpvPlayer : IDisposable
{
    readonly IntPtr handle;
    readonly BlockingCollection<Action> queue = new();
    readonly Thread worker;
    readonly SynchronizationContext? ui;
    readonly MpvWakeup wakeup;   // gardé en vie : mpv l'appelle depuis ses propres fils
    bool destroyed;              // lu et écrit uniquement sur le fil de mpv

    public event Action<double>? Time;
    public event Action<double>? Duration;
    public event Action<bool>? Pause;
    /// Son coupé / volume, tels que mpv les a : l'icône suit l'état réel.
    public event Action<bool>? Mute;
    public event Action<double>? Volume;
    public event Action? EndOfFile;
    /// (erreur, fin normale) : MPV_EVENT_END_FILE.
    public event Action<bool, bool>? EndFile;
    public event Action? FileLoaded;
    public event Action? LeftEndOfFile;
    public event Action<bool>? Fullscreen;
    /// La sortie vidéo vient d'être (re)configurée.
    public event Action? VideoReconfig;
    /// Message envoyé par une liaison de touche (`script-message …`).
    public event Action<string[]>? ClientMessage;
    /// mpv s'est arrêté de lui-même.
    public event Action? Shutdown;

    /// - vo : sortie vidéo (« gpu-next », « null » pour les tests…).
    /// - wid : fenêtre (HWND) où mpv dessine, sous Windows.
    /// - ui : où rendre les évènements (le fil de l'interface) ; sans lui, sur le fil de mpv.
    public MpvPlayer(PlayerOptions settings, string vo = "gpu-next", long? wid = null, IEnumerable<(string, string)>? options = null,
                     SynchronizationContext? ui = null)
    {
        this.ui = ui;
        handle = Native.mpv_create();
        if (handle == IntPtr.Zero) throw new InvalidOperationException("libmpv n'a pas pu démarrer");
        void Opt(string n, string v) => Native.mpv_set_option_string(handle, Native.U8(n), Native.U8(v));
        Opt("vo", vo);
        if (wid is { } w) Opt("wid", w.ToString(CultureInfo.InvariantCulture));
        if (OperatingSystem.IsWindows()) Opt("gpu-api", "d3d11");    // HDR et Dolby Vision par D3D11
        Opt("hwdec", settings.Hwdec);                                 // auto-safe -> D3D11VA, décodage exact
        Opt("keep-open", "yes");
        Opt("idle", "yes");
        Opt("input-default-bindings", "no");
        Opt("input-media-keys", "no");   // touches multimédia : gérées par l'app (SystemMediaTransportControls)
        Opt("input-vo-keyboard", "no");  // le clavier reste à l'app, même quand la vidéo a le focus
        Opt("osc", "no");
        Opt("sub-auto", "fuzzy");
        Opt("audio-file-auto", "fuzzy");
        Opt("alang", settings.AudioLangs);
        Opt("slang", settings.SubLangs);
        Opt("volume", ((int)settings.Volume).ToString(CultureInfo.InvariantCulture));
        Opt("volume-max", "150");
        Opt("sub-font-size", "44");
        Opt("sub-border-size", "2.5");
        Opt("sub-shadow-offset", "1");
        if (settings.ScreenshotDirectory is { } shots) Opt("screenshot-directory", shots);
        if (settings.HighQuality)
        {
            Opt("profile", "high-quality");
            // mise à l'échelle haut de gamme, rien qui retouche l'image (pas de deband ni de netteté)
            Opt("scale", "ewa_lanczossharp");
            Opt("cscale", "ewa_lanczossharp");
            Opt("dscale", "mitchell");
            Opt("deband", "no");
        }
        if (settings.Passthrough) Opt("audio-spdif", "ac3,eac3,dts,dts-hd,truehd");
        foreach (var (k, v) in options ?? []) Opt(k, v);
        if (settings.LogDirectory is { } logs)
        {
            try { Directory.CreateDirectory(logs); Opt("log-file", Path.Combine(logs, "mpv.log")); } catch (IOException) { }
        }
        var r = Native.mpv_initialize(handle);
        if (r < 0)
        {
            Native.mpv_terminate_destroy(handle);
            throw new InvalidOperationException($"libmpv : {Native.Error(r)}");
        }

        Observe(1, "time-pos", MpvFormat.Double);
        Observe(2, "duration", MpvFormat.Double);
        Observe(3, "pause", MpvFormat.Flag);
        Observe(4, "eof-reached", MpvFormat.Flag);
        Observe(5, "fullscreen", MpvFormat.Flag);
        Observe(6, "mute", MpvFormat.Flag);
        Observe(7, "volume", MpvFormat.Double);

        worker = new Thread(Run) { IsBackground = true, Name = "strapontin-mpv" };
        worker.Start();
        wakeup = _ => { try { queue.Add(DrainEvents); } catch (InvalidOperationException) { } };
        Native.mpv_set_wakeup_callback(handle, wakeup, IntPtr.Zero);
    }

    void Observe(ulong id, string name, MpvFormat f) => Native.mpv_observe_property(handle, id, Native.U8(name), f);

    void Run()
    {
        foreach (var work in queue.GetConsumingEnumerable())
        {
            try { work(); }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine($"mpv : {e}"); }
        }
    }

    void Post(Action a)
    {
        if (ui != null) ui.Post(_ => a(), null);
        else a();
    }

    void Enqueue(Action a)
    {
        try { queue.Add(a); } catch (InvalidOperationException) { }   // déjà détruit
    }

    /// Arrête mpv, puis appelle `done` (sur le fil de l'interface).
    public void Destroy(Action? done = null)
    {
        Enqueue(() =>
        {
            if (!destroyed)
            {
                destroyed = true;
                Native.mpv_set_wakeup_callback(handle, null, IntPtr.Zero);
                Native.mpv_terminate_destroy(handle);
            }
            Post(() => done?.Invoke());
            queue.CompleteAdding();
        });
    }

    public void Dispose() => Destroy();

    void DrainEvents()
    {
        while (!destroyed)
        {
            var p = Native.mpv_wait_event(handle, 0);
            if (p == IntPtr.Zero) return;
            var ev = Marshal.PtrToStructure<MpvEvent>(p);
            switch (ev.EventId)
            {
                case MpvEventId.None:
                    return;
                case MpvEventId.Shutdown:
                    Post(() => Shutdown?.Invoke());
                    return;
                case MpvEventId.FileLoaded:
                    Post(() => FileLoaded?.Invoke());
                    break;
                case MpvEventId.EndFile when ev.Data != IntPtr.Zero:
                {
                    // fin d'un fichier ou d'un flux : erreur (réseau, HTTP…) ou fin normale
                    var end = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                    bool error = end.Reason == MpvEndFileReason.Error, eof = end.Reason == MpvEndFileReason.Eof;
                    Post(() => EndFile?.Invoke(error, eof));
                    break;
                }
                case MpvEventId.VideoReconfig:
                    Post(() => VideoReconfig?.Invoke());
                    break;
                case MpvEventId.ClientMessage when ev.Data != IntPtr.Zero:
                {
                    var msg = Marshal.PtrToStructure<MpvEventClientMessage>(ev.Data);
                    var args = new string[msg.NumArgs];
                    for (var i = 0; i < msg.NumArgs; i++) args[i] = Native.Str(Marshal.ReadIntPtr(msg.Args, i * IntPtr.Size)) ?? "";
                    Post(() => ClientMessage?.Invoke(args));
                    break;
                }
                case MpvEventId.PropertyChange when ev.Data != IntPtr.Zero:
                {
                    var prop = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);
                    if (prop.Data == IntPtr.Zero) break;
                    var name = Native.Str(prop.Name);
                    if (prop.Format == MpvFormat.Double)
                    {
                        var v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.Data));
                        Post(() =>
                        {
                            if (name == "time-pos") Time?.Invoke(v);
                            else if (name == "duration") Duration?.Invoke(v);
                            else if (name == "volume") Volume?.Invoke(v);
                        });
                    }
                    else if (prop.Format == MpvFormat.Flag)
                    {
                        var v = Marshal.ReadInt32(prop.Data) != 0;
                        Post(() =>
                        {
                            switch (name)
                            {
                                case "pause": Pause?.Invoke(v); break;
                                case "eof-reached": if (v) EndOfFile?.Invoke(); else LeftEndOfFile?.Invoke(); break;
                                case "fullscreen": Fullscreen?.Invoke(v); break;
                                case "mute": Mute?.Invoke(v); break;
                            }
                        });
                    }
                    break;
                }
            }
        }
    }

    // accès à mpv (toujours sur le fil de mpv) ; après Destroy, le handle est libéré : un clic tardif ne fait rien

    void CommandNow(IReadOnlyList<string> args)
    {
        if (destroyed) return;
        var a = Native.Args(args);
        try { Native.mpv_command(handle, a); } finally { Native.FreeArgs(a); }
    }

    string? GetNow(string name)
    {
        if (destroyed) return null;
        var c = Native.mpv_get_property_string(handle, Native.U8(name));
        if (c == IntPtr.Zero) return null;
        try { return Native.Str(c); } finally { Native.mpv_free(c); }
    }

    /// Exécute `work` sur le fil de mpv et rend son résultat sur le fil de l'interface.
    void Read<T>(Func<T> work, Action<T> done) => Enqueue(() => { var v = work(); Post(() => done(v)); });

    /// Même chose, en tâche.
    public Task<T> ReadAsync<T>(Func<MpvPlayer, T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() => { try { tcs.SetResult(work(this)); } catch (Exception e) { tcs.SetException(e); } });
        return tcs.Task;
    }

    // commandes

    public void Command(params string[] args) => Enqueue(() => CommandNow(args));

    public void Set(string name, string value) => Enqueue(() =>
    {
        if (!destroyed) Native.mpv_set_property_string(handle, Native.U8(name), Native.U8(value));
    });

    public void Get(string name, Action<string?> done) => Read(() => GetNow(name), done);
    public Task<string?> GetAsync(string name) => ReadAsync(p => p.GetNow(name));

    static string F(double v) => v.ToString(CultureInfo.InvariantCulture);

    public void Load(string path, double start)
    {
        Set("start", start > 5 ? start.ToString("0.0", CultureInfo.InvariantCulture) : "none");
        Command("loadfile", path, "replace");
        Set("pause", "no");
    }

    public void TogglePause() => Command("cycle", "pause");
    public void SeekRelative(double s) => Command("seek", F(s), "relative");
    public void SeekAbsolute(double s, bool exact = false) => Command("seek", F(s), exact ? "absolute+exact" : "absolute");
    public void SetVolume(double v) => Set("volume", ((int)v).ToString(CultureInfo.InvariantCulture));
    public void ToggleMute() => Command("cycle", "mute");
    public void ToggleStats() => Command("script-binding", "stats/display-stats-toggle");

    /// Chapitres du fichier ouvert et sa durée.
    public Task<(List<Chapter> Chapters, double Duration)> Chapters() => ReadAsync(p =>
    {
        var n = int.TryParse(p.GetNow("chapter-list/count"), out var c) ? c : 0;
        var outp = new List<Chapter>();
        for (var i = 0; i < n; i++)
        {
            if (!double.TryParse(p.GetNow($"chapter-list/{i}/time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) continue;
            outp.Add(new Chapter(p.GetNow($"chapter-list/{i}/title") ?? "", t));
        }
        var d = double.TryParse(p.GetNow("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var dd) ? dd : 0;
        return (outp, d);
    });

    public Task<List<Track>> Tracks() => ReadAsync(p =>
    {
        var n = int.TryParse(p.GetNow("track-list/count"), out var c) ? c : 0;
        var outp = new List<Track>();
        for (var i = 0; i < n; i++)
        {
            var pre = $"track-list/{i}/";
            if (p.GetNow(pre + "type") is not { } type || !int.TryParse(p.GetNow(pre + "id"), out var id)) continue;
            var parts = new List<string>();
            var lang = p.GetNow(pre + "lang");
            var title = p.GetNow(pre + "title");
            if (lang != null) parts.Add(LanguageName(lang));
            if (title != null) parts.Add(title);
            if (p.GetNow(pre + "codec") is { } codec) parts.Add(codec.ToUpperInvariant());
            var channels = p.GetNow(pre + "demux-channel-count");
            if (type == "audio" && channels != null) parts.Add(channels == "1" ? "1 canal" : $"{channels} canaux");
            var forced = p.GetNow(pre + "forced") == "yes";
            var external = p.GetNow(pre + "external") == "yes";
            if (forced) parts.Add("forcé");
            if (external) parts.Add("externe");
            var traits = new TrackTraits(id, lang, title, forced, external, int.TryParse(channels, out var ch) ? ch : null);
            outp.Add(new Track(id, type, parts.Count == 0 ? $"Piste {id}" : string.Join(" · ", parts), p.GetNow(pre + "selected") == "yes", traits));
        }
        return outp;
    });

    /// Nom de la langue en français (« Anglais »), d'après le code ISO 639 de la piste.
    public static string LanguageName(string code) => Iso639.Name(code);

    public void Select(Track? track, string type) => Set(type == "audio" ? "aid" : "sid", track?.Id.ToString(CultureInfo.InvariantCulture) ?? "no");

    /// Résumé technique pour vérifier que la lecture est directe.
    public Task<string> TechInfo() => ReadAsync(p =>
    {
        var codec = p.GetNow("video-codec") ?? "?";
        string w = p.GetNow("video-params/w") ?? "?", h = p.GetNow("video-params/h") ?? "?";
        var pix = p.GetNow("video-params/pixelformat") ?? "?";
        var hw = p.GetNow("hwdec-current") ?? "no";
        var gamma = p.GetNow("video-params/gamma") ?? "?";
        var vo = p.GetNow("current-vo") ?? "?";
        return $"{codec} · {w}×{h} · {pix} · {gamma} · décodage {(hw == "no" ? "logiciel" : hw)} · rendu {vo}";
    });
}
