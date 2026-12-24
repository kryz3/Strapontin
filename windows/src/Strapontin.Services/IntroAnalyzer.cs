using System.Security.Cryptography;
using System.Text;
using Strapontin.Core;
using Strapontin.Mpv;

namespace Strapontin.Services;

/// Intros et génériques repérés à l'oreille, saison par saison, en arrière-plan après le scan.
///
/// Le résultat est dans intro-markers.json (jamais dans library.json : une autre version doit pouvoir le relire),
/// les empreintes dans les caches. Pendant une lecture, seule la saison regardée est analysée.
public sealed class IntroAnalyzer
{
    public static IntroAnalyzer Shared { get; } = new();

    sealed class Entry
    {
        public long Size { get; set; }
        public DetectedMarkers Markers { get; set; } = new();
    }

    sealed class Saved
    {
        public int Version { get; set; }
        public Dictionary<string, Entry> Files { get; set; } = [];
        public Dictionary<string, string> Seasons { get; set; } = [];   // saison → signature de ses fichiers
    }

    sealed record Job(string Id, string Signature, List<MediaFile> Files);

    sealed class Running(Job job, CancellationTokenSource cancel)
    {
        public Job Job { get; } = job;
        public CancellationTokenSource Cancel { get; } = cancel;
    }

    Dictionary<string, Entry> entries = [];
    Dictionary<string, string> done = [];
    List<Job> queue = [];
    Running? running;
    string? watching;
    bool playing;
    CancellationTokenSource? retry;
    readonly string statePath;
    readonly string cacheDir;

    IntroAnalyzer()
    {
        statePath = Path.Combine(LibraryStore.Shared.SupportDir, "intro-markers.json");
        cacheDir = Path.Combine(LibraryStore.Shared.CacheDir, "empreintes");
        try
        {
            if (Json.Load<Saved>(statePath) is { } s && s.Version == AudioExtractor.Version)
            {
                entries = s.Files;
                done = s.Seasons;
            }
        }
        catch { }
    }

    public DetectedMarkers? Markers(MediaFile file) =>
        entries.TryGetValue(file.Path, out var e) && e.Size == file.Size ? e.Markers : null;

    /// Après chaque scan.
    public void Schedule()
    {
        if (!AppSettings.Shared.DetectIntros) { queue = []; return; }
        var groups = new Dictionary<string, List<MediaFile>>();
        foreach (var f in LibraryStore.Shared.Files.Where(f => f.Episode != null && f.Season != null))
        {
            var g = Group(f);
            if (!groups.TryGetValue(g, out var l)) groups[g] = l = [];
            l.Add(f);
        }

        var tooYoung = false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        queue = groups.Select(kv =>
        {
            var (id, files) = (kv.Key, kv.Value);
            if (files.Select(f => f.Episode).Distinct().Count() < 2) return null;
            var signature = string.Join("\n", files.Select(f => $"{f.Path}|{f.Size}|{f.Episode ?? 0}").Order(StringComparer.Ordinal));
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(signature))[..8]);
            if (done.GetValueOrDefault(id) == digest || running?.Job.Signature == digest) return null;
            // fichier en cours de copie : on repasse
            if (files.Any(f => now - f.Mtime < 30)) { tooYoung = true; return null; }
            return new Job(id, digest, files);
        })
        .OfType<Job>()
        // la saison la plus récemment touchée d'abord
        .OrderByDescending(j => j.Files.Max(f => f.Added))
        .ToList();

        retry?.Cancel();
        retry = null;
        if (tooYoung)
        {
            var r = retry = new CancellationTokenSource();
            _ = Task.Delay(TimeSpan.FromSeconds(35), r.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled) UiThread.Post(Schedule);
            }, TaskScheduler.Default);
        }
        Next();
    }

    /// Lecture commencée : sa saison passe devant, les autres attendent la fin de la lecture.
    public void PlaybackStarted(MediaFile? file)
    {
        playing = true;
        watching = file == null ? null : Group(file);
        if (running is { } r && r.Job.Id != watching) r.Cancel.Cancel();
        Next();
    }

    public void PlaybackEnded()
    {
        playing = false;
        watching = null;
        Next();
    }

    static string Group(MediaFile f) => $"{f.MediaKey ?? "u:" + f.GuessTitle.ToLowerInvariant()}|s{f.Season ?? 0}";

    void Next()
    {
        if (running != null || !AppSettings.Shared.DetectIntros) return;
        var i = playing ? queue.FindIndex(j => j.Id == watching) : (queue.Count > 0 ? 0 : -1);
        if (i < 0) return;
        var job = queue[i];
        queue.RemoveAt(i);
        var dir = cacheDir;
        var languages = AppSettings.Shared.AudioLangs;
        var cts = new CancellationTokenSource();
        running = new Running(job, cts);
        var token = cts.Token;
        var task = Task.Factory.StartNew(() =>
        {
            var eps = new List<EpisodeAudio>();
            var complete = true;
            foreach (var f in job.Files)
            {
                if (token.IsCancellationRequested) return ((Dictionary<string, DetectedMarkers>, bool)?)null;
                var r = Fingerprints(f, dir, languages, () => token.IsCancellationRequested);
                if (r == null || AudioFingerprint.FromData(r.Head) is not { } head || AudioFingerprint.FromData(r.Tail) is not { } tail)
                {
                    complete = false;
                    continue;
                }
                eps.Add(new EpisodeAudio(f.Path, f.Episode ?? 0, r.Duration, head, tail));
            }
            var found = SeasonAudioDetector.Detect(eps, () => token.IsCancellationRequested);
            return token.IsCancellationRequested ? null : (found, complete);
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        task.ContinueWith(t =>
        {
            var result = t.IsCompletedSuccessfully ? t.Result : null;
            UiThread.Post(() =>
            {
                running = null;
                if (result is { } res)
                {
                    foreach (var f in job.Files)
                        if (res.Item1.TryGetValue(f.Path, out var m)) entries[f.Path] = new Entry { Size = f.Size, Markers = m };
                    // un fichier illisible (disque débranché…) : la saison sera refaite au prochain scan
                    if (res.Item2) done[job.Id] = job.Signature;
                    Save();
                }
                else
                {
                    queue.Add(job);
                }
                Next();
            });
        }, TaskScheduler.Default);
    }

    /// Empreintes d'un fichier, gardées en cache (durée, début, fin).
    static AudioExtractor.Result? Fingerprints(MediaFile f, string dir, string languages, Func<bool> cancelled)
    {
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{f.Path}|{f.Size}|{languages}|{AudioExtractor.Version}"))[..16]);
        var path = Path.Combine(dir, id + ".empreinte");
        if (File.Exists(path)) try
        {
            using var rd = new BinaryReader(File.OpenRead(path));
            var duration = rd.ReadDouble();
            var head = rd.ReadBytes(rd.ReadInt32());
            var tail = rd.ReadBytes(rd.ReadInt32());
            return new AudioExtractor.Result(duration, head, tail);
        }
        catch { }
        if (AudioExtractor.Fingerprints(f.Path, languages, cancelled) is not { } r) return null;
        try
        {
            Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            using (var w = new BinaryWriter(File.Create(tmp)))
            {
                w.Write(r.Duration);
                w.Write(r.Head.Length); w.Write(r.Head);
                w.Write(r.Tail.Length); w.Write(r.Tail);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
        return r;
    }

    void Save()
    {
        try { Json.Save(statePath, new Saved { Version = AudioExtractor.Version, Files = entries, Seasons = done }); }
        catch { }
    }
}
