using System.Collections.Concurrent;
using Strapontin.Core;
using Strapontin.Mpv;

namespace Strapontin.Services.Tests;

/// Un fil « interface » pour les essais : tout ce que la séance fait passe par lui, comme dans l'app.
sealed class TestUiThread : SynchronizationContext, IDisposable
{
    readonly BlockingCollection<(SendOrPostCallback, object?)> queue = [];
    readonly Thread thread;

    public TestUiThread()
    {
        thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (cb, state) in queue.GetConsumingEnumerable()) cb(state);
        }) { IsBackground = true, Name = "essai-interface" };
        thread.Start();
    }

    public override void Post(SendOrPostCallback d, object? state) { try { queue.Add((d, state)); } catch (InvalidOperationException) { } }

    /// Exécute sur le fil et attend le résultat.
    public T Run<T>(Func<T> f)
    {
        var done = new TaskCompletionSource<T>();
        Post(_ => { try { done.SetResult(f()); } catch (Exception e) { done.SetException(e); } }, null);
        return done.Task.GetAwaiter().GetResult();
    }

    public void Dispose() => queue.CompleteAdding();
}

/// Fenêtre factice : mpv sans sortie vidéo ni son.
sealed class FakeHost(MpvPlayer mpv) : IPlayerHost
{
    public MpvPlayer Mpv { get; } = mpv;
    public bool Closed1 { get; private set; }
    public void SetTitle(string title) { }
    public void ToggleFullScreen() { }
    public void SetMini(bool on) { }
    public void HideCursor() { }
    public string? PickSubtitleFile() => null;
    public void NowPlaying(string title, string? subtitle, double duration, double position, bool paused) { }
    public void Closed() => Closed1 = true;
    public void ShowLibrary() { }
    public void Snapshot(string path) { }
    public string WindowInfo => "-";
}

public class SessionTests
{
    /// La vraie séance de lecture avec libmpv : à la fin de l'épisode 1, l'épisode 2 s'enchaîne et le 1 est « vu ».
    /// Ne tourne que là où libmpv et la vidéo d'essai sont fournis (CI Windows) ; ailleurs, rien n'est vérifié.
    [Fact]
    public void NextEpisodePlaysAtTheEnd()
    {
        if (Setup.Videos.Count < 2 || !HeadlessMpv.Available) return;
        using var ui = new TestUiThread();
        UiThread.Context = ui;
        try
        {
            FakeHost? host = null;
            PlayerSession.HostFactory = (s, title, options, vo) =>
                host = new FakeHost(new MpvPlayer(AppSettings.Shared.PlayerOptions with { HighQuality = false }, "null", null,
                                                  [.. options, ("ao", "null")], ui));
            ui.Run(() =>
            {
                var store = LibraryStore.Shared;
                var item = store.Items.First(i => i.Files.Any(f => f.Path == Setup.Videos[0]));
                // presque à la fin : il reste quelques secondes
                store.SaveProgress(Setup.Videos[0], 14, 20, finished: false);
                Playback.Play(store.Items.First(i => i.Id == item.Id), store.Files.First(f => f.Path == Setup.Videos[0]), resume: true);
                return 0;
            });
            var deadline = DateTime.UtcNow.AddSeconds(40);
            string? playing = null;
            while (DateTime.UtcNow < deadline)
            {
                playing = ui.Run(() => PlayerSession.Current?.Item?.Path);
                if (playing == Setup.Videos[1]) break;
                Thread.Sleep(250);
            }
            Assert.Equal(Setup.Videos[1], playing);
            Assert.True(ui.Run(() => LibraryStore.Shared.Files.First(f => f.Path == Setup.Videos[0]).Watched));
            ui.Run(() => { PlayerSession.Current?.Close(); return 0; });
            var closeBy = DateTime.UtcNow.AddSeconds(10);
            while (!(host?.Closed1 ?? true) && DateTime.UtcNow < closeBy) Thread.Sleep(100);
            Assert.True(host?.Closed1);
        }
        finally
        {
            UiThread.Context = null;
            PlayerSession.HostFactory = null;
        }
    }
}
