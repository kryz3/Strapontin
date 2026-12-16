using Microsoft.UI.Dispatching;
using Strapontin.App.Interop;
using Strapontin.Mpv;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static Strapontin.App.Interop.Win32;

namespace Strapontin.App.Player;

/// La fenêtre de lecture Windows d'une séance (`PlayerSession`) : vidéo, mpv, contrôles par-dessus, touches
/// multimédia du système.
sealed class PlayerHost : IPlayerHost
{
    readonly PlayerSession session;
    readonly PlayerSurface surface;
    readonly bool hidden;

    public MpvPlayer Mpv => surface.Mpv;
    public PlayerSurface Surface => surface;

    /// Branché par l'app au démarrage.
    public static void Install(Func<PlayerSession, PlayerHost, object?>? controls = null)
    {
        Controls = controls;
        PlayerSession.HostFactory = (s, title, options, vo) => new PlayerHost(s, title, options, vo);
    }

    /// Fabrique les contrôles posés sur la vidéo (voir PlayerControls).
    static Func<PlayerSession, PlayerHost, object?>? Controls;

    PlayerHost(PlayerSession session, string title, IReadOnlyList<(string, string)> options, string vo)
    {
        this.session = session;
        hidden = Essai.Enabled && !Essai.RealRendering;
        surface = new PlayerSurface(title, options, vo, hidden);
        surface.CloseRequested = session.Close;
        if (Controls?.Invoke(session, this) is Microsoft.UI.Xaml.UIElement ui) surface.Overlay.Root.Children.Add(ui);
        // écran allumé pendant la lecture
        SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED);
        MediaKeys.Attach(session);
    }

    public void SetTitle(string title) => surface.Video.Title = title;

    public void ToggleFullScreen()
    {
        if (surface.Video.IsMini) SetMini(false);
        surface.Video.SetFullscreen(!surface.Video.IsFullscreen);
        session.FullScreenChanged(surface.Video.IsFullscreen);
    }

    public void SetMini(bool on)
    {
        surface.Video.SetMini(on);
        if (session.Model.Mini != on) session.Model.Mini = on;
    }

    public void HideCursor() => surface.Overlay.HideCursor();

    public string? PickSubtitleFile() => FilePicker.Open(surface.Overlay.Handle, "Sous-titres", ["srt", "ass", "ssa", "vtt", "sub"]);

    public void NowPlaying(string title, string? subtitle, double duration, double position, bool paused) =>
        MediaKeys.Update(title, subtitle, duration, position, paused);

    public void Closed()
    {
        MediaKeys.Detach(session);
        SetThreadExecutionState(ES_CONTINUOUS);
        surface.CloseWindows();
    }

    public void ShowLibrary() => AppWindows.ShowMain();

    public string WindowInfo => surface.Video.Describe();

    /// La fenêtre telle qu'on la voit (vidéo et contrôles), en PNG.
    public void Snapshot(string path)
    {
        if (hidden) { Essai.Say("pas de fenêtre"); return; }
        var r = surface.Video.ScreenBounds;
        var bits = CaptureScreen(r);
        _ = Save(path, bits, r.Width, r.Height);
    }

    static async Task Save(string path, byte[] bgra, int w, int h)
    {
        using var stream = new InMemoryRandomAccessStream();
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, bgra);
        await enc.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        using var reader = new DataReader(stream);
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        await File.WriteAllBytesAsync(path, bytes);
        Essai.Say($"capture {Path.GetFileName(path)}");
    }
}
