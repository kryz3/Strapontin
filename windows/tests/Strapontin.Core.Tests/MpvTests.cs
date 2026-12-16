using System.Diagnostics;
using Strapontin.Core;
using Strapontin.Mpv;
using Xunit;

namespace Strapontin.Core.Tests;

/// Vidéo d'essai fabriquée par ffmpeg (mire + la 440 Hz, piste anglaise, deux chapitres), une fois pour tous les tests.
public sealed class SampleVideo : IDisposable
{
    public string? Path { get; }
    readonly string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"strapontin-mpv-{Guid.NewGuid():N}");

    public SampleVideo()
    {
        if (!HeadlessMpv.Available) return;
        Directory.CreateDirectory(dir);
        var meta = System.IO.Path.Combine(dir, "chapitres.txt");
        File.WriteAllText(meta, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=60000\ntitle=Episode\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=60000\nEND=70000\ntitle=End Credits\n");
        var outp = System.IO.Path.Combine(dir, "essai.mkv");
        try
        {
            var p = Process.Start(new ProcessStartInfo("ffmpeg",
            [
                "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
                "-i", meta, "-map_metadata", "2", "-map", "0:v", "-map", "1:a", "-t", "70", "-c:v", "libx264", "-preset", "ultrafast",
                "-c:a", "aac", "-metadata:s:a:0", "language=eng", outp,
            ]) { RedirectStandardError = true })!;
            p.WaitForExit(120_000);
            if (p.ExitCode == 0 && File.Exists(outp)) Path = outp;
        }
        catch (System.ComponentModel.Win32Exception) { }   // pas de ffmpeg : tests sautés
    }

    public void Dispose() { try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}

/// libmpv pour de vrai (libmpv.so.2 sous Linux, libmpv-2.dll sous Windows), sans écran ni son.
/// Sans libmpv ou sans ffmpeg sur la machine, ces tests ne vérifient rien et le disent dans la sortie.
public class MpvTests(SampleVideo video) : IClassFixture<SampleVideo>
{
    bool Ready()
    {
        if (video.Path != null) return true;
        Console.WriteLine("MpvTests : libmpv ou ffmpeg absent, rien de vérifié");
        return false;
    }

    static readonly HashSet<HeadlessMpv.Event> Loaded = [HeadlessMpv.Event.Loaded];
    static readonly HashSet<HeadlessMpv.Event> Restarted = [HeadlessMpv.Event.Restarted];

    [Fact]
    public void HeadlessOpensAndGrabsAFrame()
    {
        if (!Ready()) return;
        using var mpv = HeadlessMpv.Create([("ao", "null"), ("pause", "yes"), ("start", "5")])!;
        Assert.NotNull(mpv);
        mpv.Command("loadfile", video.Path!, "replace");
        Assert.Equal(HeadlessMpv.Event.Loaded, mpv.Wait(Loaded, TimeSpan.FromSeconds(30)));
        Assert.InRange(double.Parse(mpv.Get("duration")!, System.Globalization.CultureInfo.InvariantCulture), 69, 71);
        Assert.Equal(HeadlessMpv.Event.Restarted, mpv.Wait(Restarted, TimeSpan.FromSeconds(30)));
        var f = mpv.GrabFrame();
        Assert.NotNull(f);
        Assert.Equal(320, f.Width);
        Assert.Equal(180, f.Height);
        Assert.True(f.Bgr0.Length >= f.Stride * f.Height);
        Assert.Contains(f.Bgr0, b => b != 0);   // une vraie image, pas du noir
    }

    [Fact]
    public void MissingFileFails()
    {
        if (!Ready()) return;
        using var mpv = HeadlessMpv.Create([("ao", "null")])!;
        mpv.Command("loadfile", "/nulle/part/absent.mkv", "replace");
        Assert.Equal(HeadlessMpv.Event.Failed, mpv.Wait(Loaded, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void AudioFingerprintsFromARealFile()
    {
        if (!Ready()) return;
        var r = AudioExtractor.Fingerprints(video.Path!, "eng");
        Assert.NotNull(r);
        Assert.InRange(r.Duration, 69, 71);
        var head = AudioFingerprint.FromData(r.Head)!;
        var tail = AudioFingerprint.FromData(r.Tail)!;
        // début : le quart, au moins 35 s (70 s / 2 plafonné à 90) ; fin : 0,4 × 70 = 28 s
        Assert.InRange(head.Words.Length * AudioFingerprint.SecondsPerFrame, 30, 36);
        Assert.InRange(tail.Words.Length * AudioFingerprint.SecondsPerFrame, 22, 29);
        Assert.Contains(head.Words, w => w != 0);   // le son a bien été entendu
    }

    [Fact]
    public async Task PlayerReportsEventsTracksAndChapters()
    {
        if (!Ready()) return;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var times = new List<double>();
        double duration = 0;
        var p = new MpvPlayer(new PlayerOptions { HighQuality = false }, vo: "null", options: [("ao", "null")]);
        p.FileLoaded += () => loaded.TrySetResult();
        p.Duration += d => duration = d;
        p.Time += t => { lock (times) times.Add(t); };
        p.Load(video.Path!, 30);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var tracks = await p.Tracks();
        var audio = Assert.Single(tracks, t => t.Type == "audio");
        Assert.StartsWith("Anglais", audio.Label);
        Assert.Equal("eng", audio.Traits.Language);
        Assert.Single(tracks, t => t.Type == "video");

        var (chapters, d) = await p.Chapters();
        Assert.Equal(["Episode", "End Credits"], chapters.Select(c => c.Title));
        Assert.InRange(d, 69, 71);
        var markers = new PlaybackMarkers(chapters, null, d);
        Assert.Equal(MarkerSource.NamedChapter, markers.Credits?.Source);

        await Task.Delay(1500);
        lock (times) Assert.Contains(times, t => t >= 29.5);   // reprise à 30 s
        Assert.InRange(duration, 69, 71);
        Assert.StartsWith("H.264", await p.TechInfo());   // « H.264 / AVC / … · 320×180 · … »

        var done = new TaskCompletionSource();
        p.Destroy(() => done.SetResult());
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        p.Command("seek", "10");   // après destruction : sans effet, sans plantage
    }

    [Fact]
    public void LanguageNamesInFrench()
    {
        Assert.Equal("Anglais", Iso639.Name("eng"));
        Assert.Equal("Français", Iso639.Name("fre"));
        Assert.Equal("Français", Iso639.Name("fra"));
        Assert.Equal("Japonais", Iso639.Name("jpn"));
        Assert.Equal("Allemand", Iso639.Name("ger"));
        Assert.Equal("Portugais", Iso639.Name("pt-BR"));
        Assert.Equal("qaa", Iso639.Name("qaa"));
    }
}
