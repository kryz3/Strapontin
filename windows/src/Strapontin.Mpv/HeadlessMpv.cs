using System.Runtime.InteropServices;

namespace Strapontin.Mpv;

/// Un libmpv à part, sans fenêtre, sans son et sans touche au lecteur : il sert à l'empreinte audio des épisodes
/// et aux vignettes de la barre de temps. Synchrone : à n'utiliser que depuis un fil de travail.
public sealed class HeadlessMpv : IDisposable
{
    readonly IntPtr handle;
    bool disposed;

    HeadlessMpv(IntPtr h) { handle = h; }

    public static HeadlessMpv? Create(IEnumerable<(string, string)> options)
    {
        var h = Native.mpv_create();
        if (h == IntPtr.Zero) return null;
        (string, string)[] baseOptions =
        [
            ("config", "no"), ("load-scripts", "no"), ("ytdl", "no"), ("terminal", "no"),
            ("input-media-keys", "no"), ("input-default-bindings", "no"), ("osc", "no"), ("idle", "yes"),
            ("audio-display", "no"), ("sub-auto", "no"), ("sid", "no"), ("audio-file-auto", "no"),
            ("force-window", "no"), ("vo", "null"),
        ];
        foreach (var (k, v) in baseOptions.Concat(options)) Native.mpv_set_option_string(h, Native.U8(k), Native.U8(v));
        if (Native.mpv_initialize(h) < 0) { Native.mpv_terminate_destroy(h); return null; }
        return new HeadlessMpv(h);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Native.mpv_terminate_destroy(handle);
    }

    public bool Command(params string[] args)
    {
        var a = Native.Args(args);
        try { return Native.mpv_command(handle, a) >= 0; } finally { Native.FreeArgs(a); }
    }

    public void Set(string name, string value) => Native.mpv_set_property_string(handle, Native.U8(name), Native.U8(value));

    public string? Get(string name)
    {
        var c = Native.mpv_get_property_string(handle, Native.U8(name));
        if (c == IntPtr.Zero) return null;
        try { return Native.Str(c); } finally { Native.mpv_free(c); }
    }

    public enum Event { Loaded, Restarted, Ended, Failed, Timeout }

    /// Attend l'un des évènements demandés (ou l'échec du fichier).
    public Event Wait(ISet<Event> wanted, TimeSpan timeout, Func<bool>? cancelled = null)
    {
        var limit = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < limit && cancelled?.Invoke() != true)
        {
            var p = Native.mpv_wait_event(handle, 0.05);
            if (p == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<MpvEvent>(p);
            switch (ev.EventId)
            {
                case MpvEventId.FileLoaded when wanted.Contains(Event.Loaded): return Event.Loaded;
                case MpvEventId.PlaybackRestart when wanted.Contains(Event.Restarted): return Event.Restarted;
                case MpvEventId.EndFile:
                    if (ev.Data == IntPtr.Zero) return Event.Failed;
                    var reason = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data).Reason;
                    if (reason == MpvEndFileReason.Error) return Event.Failed;
                    if (wanted.Contains(Event.Ended)) return Event.Ended;
                    break;
                case MpvEventId.Shutdown: return Event.Failed;
            }
        }
        return Event.Timeout;
    }

    public sealed record Frame(int Width, int Height, int Stride, byte[] Bgr0);

    /// L'image décodée, après les filtres (`screenshot-raw`).
    public Frame? GrabFrame()
    {
        var a = Native.Args(["screenshot-raw", "video"]);
        MpvNode node;
        try { if (Native.mpv_command_ret(handle, a, out node) < 0) return null; }
        finally { Native.FreeArgs(a); }
        try
        {
            if (node.Format != MpvFormat.NodeMap || node.U.List == IntPtr.Zero) return null;
            var list = Marshal.PtrToStructure<MpvNodeList>(node.U.List);
            int w = 0, h = 0, stride = 0;
            string format = "";
            byte[]? pixels = null;
            var size = Marshal.SizeOf<MpvNode>();
            for (var i = 0; i < list.Num; i++)
            {
                var key = Native.Str(Marshal.ReadIntPtr(list.Keys, i * IntPtr.Size));
                var v = Marshal.PtrToStructure<MpvNode>(list.Values + i * size);
                switch (key)
                {
                    case "w": w = (int)v.U.Int64; break;
                    case "h": h = (int)v.U.Int64; break;
                    case "stride": stride = (int)v.U.Int64; break;
                    case "format": if (v.Format == MpvFormat.String) format = Native.Str(v.U.String) ?? ""; break;
                    case "data":
                        if (v.Format == MpvFormat.ByteArray && v.U.ByteArray != IntPtr.Zero)
                        {
                            var ba = Marshal.PtrToStructure<MpvByteArray>(v.U.ByteArray);
                            pixels = new byte[(int)ba.Size];
                            Marshal.Copy(ba.Data, pixels, 0, pixels.Length);
                        }
                        break;
                }
            }
            if (format != "bgr0" || w <= 0 || h <= 0 || pixels == null || pixels.Length < stride * h) return null;
            return new Frame(w, h, stride, pixels);
        }
        finally { Native.mpv_free_node_contents(ref node); }
    }

    /// L'image décodée, après les filtres, en JPEG (écrite par mpv lui-même : pas d'encodeur à embarquer).
    public byte[]? GrabJpeg(int quality = 72)
    {
        var path = Path.Combine(Path.GetTempPath(), $"strapontin-vignette-{Guid.NewGuid():N}.jpg");
        try
        {
            Set("screenshot-format", "jpg");
            Set("screenshot-jpeg-quality", quality.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!Command("screenshot-to-file", path, "video") || !File.Exists(path)) return null;
            return File.ReadAllBytes(path);
        }
        catch (IOException) { return null; }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    /// libmpv est-elle présente ?
    public static bool Available => Native.Available();
}
