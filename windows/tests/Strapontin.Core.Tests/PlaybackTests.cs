using Strapontin.Core;
using Xunit;
using N = Strapontin.Core.EndCard.NextKind;

namespace Strapontin.Core.Tests;

/// Lecture : chapitres, carte de fin, épisode suivant, pistes, détection d'intro sur des sons fabriqués.
public class PlaybackTests
{
    const double Hour = 2700;   // 45 min

    static PlaybackMarkers Markers((string, double)[] chapters, DetectedMarkers? detected = null, double d = 2700) =>
        new(chapters.Select(c => new Chapter(c.Item1, c.Item2)), detected, d);

    // chapitres

    [Fact]
    public void TitlesInSeveralLanguages()
    {
        foreach (var t in new[] { "Intro", "Opening", "OP", "NCOP1", "Générique de début", "Générique d'ouverture", "Main Title", "Vorspann", "Abertura", "オープニング" })
            Assert.True(ChapterTitle.Role(t) == ChapterRole.Intro, t);
        foreach (var t in new[] { "End Credits", "Ending", "ED", "ED 2", "Outro", "Générique de fin", "Abspann", "Closing Credits", "Titoli di coda", "エンディング" })
            Assert.True(ChapterTitle.Role(t) == ChapterRole.Credits, t);
        foreach (var t in new[] { "Recap", "Previously on…", "Précédemment", "Résumé", "Résumé de l'épisode précédent", "Rückblick", "Resumen", "前回" })
            Assert.True(ChapterTitle.Role(t) == ChapterRole.Recap, t);
        foreach (var t in new[] { "Générique", "Credits" }) Assert.True(ChapterTitle.Role(t) == ChapterRole.Theme, t);
        foreach (var t in new[] { "Épilogue", "Post-credits scene", "Scène post-générique" }) Assert.True(ChapterTitle.Role(t) == ChapterRole.Story, t);
        foreach (var t in new[] { "Chapter 5", "Opération Phénix", "Fred", "Operation", "The Red Wedding", "00:41:12.000", "", "Introducing Mariko", "Part B" })
            Assert.True(ChapterTitle.Role(t) == null, t);
    }

    [Fact]
    public void IntroRecapAndNamedCredits()
    {
        var m = Markers([("Recap", 0), ("Intro", 60), ("Chapter 1", 150), ("End Credits", 2500), ("Chapter 4", 2650)]);
        Assert.Equal(new MediaSpan(0, 60), m.Recap?.Span);
        Assert.Equal(new MediaSpan(60, 150), m.Intro?.Span);
        Assert.Equal(new MediaSpan(2500, 2650), m.Credits?.Span);   // le nommé passe avant le dernier chapitre
        Assert.Equal(MarkerSource.NamedChapter, m.Credits?.Source);
        Assert.Equal(SkipOffer.KindOf.Recap, m.Skip(10)?.Kind);
        Assert.Equal(new SkipOffer(SkipOffer.KindOf.Intro, 150), m.Skip(70));
        Assert.Null(m.Skip(200));
    }

    [Fact]
    public void GeneriqueDependsOnPosition()
    {
        var m = Markers([("Film", 0), ("Générique", 40), ("Suite", 100), ("Générique", 2560)]);
        Assert.Equal(40, m.Intro?.Span.Start);
        Assert.Equal(2560, m.Credits?.Span.Start);
    }

    [Fact]
    public void ShortLastChapterIsCredits() =>
        Assert.Equal(new Marker(new MediaSpan(2580, 2700), MarkerSource.LastChapter),
                     Markers([("Chapter 1", 0), ("Chapter 2", 900), ("Chapter 3", 1700), ("Chapter 4", 2580)]).Credits);

    [Fact]
    public void LongLastChapterIsNot()
    {
        Assert.Null(Markers([("Chapter 1", 0), ("Chapter 2", 900), ("Chapter 3", 2100)]).Credits);
        // dans les 15 derniers %, mais 5 min ou plus
        Assert.Null(Markers([("Chapter 1", 0), ("Chapter 2", 1000), ("Chapter 3", 2340)]).Credits);
        // moins de 5 min, mais trop tôt dans un épisode court
        Assert.Null(Markers([("Chapter 1", 0), ("Chapter 2", 400), ("Chapter 3", 1000)], d: 1260).Credits);
    }

    [Fact]
    public void EvenlySpacedChaptersAreNotCredits()
    {
        var every5 = Enumerable.Range(0, 9).Select(i => ("Chapter", i * 300.0)).ToArray();
        Assert.Null(Markers(every5, d: 2640).Credits);
    }

    [Fact]
    public void EpilogueAndSingleChapterAreNotCredits()
    {
        Assert.Null(Markers([("A", 0), ("B", 700), ("Épilogue", 2600)]).Credits);
        Assert.Null(Markers([("Chapter 1", 0)]).Credits);
    }

    [Fact]
    public void AudioComesAfterChapters()
    {
        var found = new DetectedMarkers(new MediaSpan(30, 90), new MediaSpan(2600, 2700));
        var none = Markers([], found);
        Assert.Equal(MarkerSource.Audio, none.Intro?.Source);
        Assert.Equal(89.7, none.Skip(40)?.Target ?? 0, 3);
        Assert.Equal(2600, none.Credits?.Span.Start);
        Assert.Equal(MarkerSource.LastChapter, Markers([("A", 0), ("B", 800), ("C", 2560)], found).Credits?.Source);
        Assert.Equal(MarkerSource.Audio, Markers([("A", 0), ("B", 2000)], found).Credits?.Source);
    }

    [Fact]
    public void Watched()
    {
        Assert.True(PlaybackMarkers.IsWatched(1100, 1260, 1090));    // 87 %
        Assert.False(PlaybackMarkers.IsWatched(2550, 2700, 2600));   // 94 %, avant le générique
        Assert.True(PlaybackMarkers.IsWatched(2550, 2700, null));
        Assert.False(PlaybackMarkers.IsWatched(10, 0, null));
    }

    // carte de fin

    static readonly MediaSpan Credits = new(2580, 2700);

    /// Lecture continue de `from` à `to` ; renvoie le moment de l'enchaînement.
    static double? Play(EndCard card, double from, double to, MediaSpan? credits, N next = N.Ready, bool autoplay = true)
    {
        for (var t = from; t <= to; t += 0.5)
            if (card.Update(t, Hour, credits, next, autoplay)) return t;
        return null;
    }

    [Fact]
    public void CountdownFromCreditsStart()
    {
        var c = new EndCard();
        Assert.Null(Play(c, 2570, 2579.5, Credits));
        Assert.False(c.Visible);
        Assert.Null(Play(c, 2580, 2580, Credits));
        Assert.True(c.Visible);
        Assert.Equal(10, c.SecondsLeft);
        Assert.Equal(2590, Play(c, 2580.5, 2600, Credits));
    }

    [Fact]
    public void PauseHoldsCountdown()
    {
        var c = new EndCard();
        Play(c, 2580, 2584, Credits);
        for (var i = 0; i < 50; i++) Assert.False(c.Update(2584, Hour, Credits, N.Ready, true));
        Assert.Equal(6, c.SecondsLeft);
    }

    [Fact]
    /// Générique non repéré (streaming) : 10 s de compte à partir de 30 s avant la fin, puis on enchaîne.
    public void UnknownCreditsChainAfterTenSeconds()
    {
        Assert.Equal(2670, EndCard.Start(Hour, null));
        var c = new EndCard();
        Assert.Null(Play(c, 2660, 2669.5, null));
        Assert.False(c.Visible);
        Assert.Null(Play(c, 2670, 2670, null));
        Assert.True(c.Visible);
        Assert.Equal(10, c.SecondsLeft);
        Assert.Equal(2680, Play(c, 2670.5, 2699.5, null));
    }

    [Fact]
    public void UnknownCreditsCanStillBeWatched()
    {
        var c = new EndCard();
        _ = Play(c, 2670, 2673, null);
        c.Dismiss();
        Assert.Null(Play(c, 2673.5, 2699.5, null));
        Assert.Equal(EndCard.AtEnd.Stay, c.ReachedEnd(N.Ready, true));
    }

    [Fact]
    public void DismissWatchesCreditsWithoutChaining()
    {
        var c = new EndCard();
        Play(c, 2580, 2583, Credits);
        c.Dismiss();
        Assert.Null(Play(c, 2583.5, 2699, Credits));
        Assert.False(c.Visible);
        Assert.Equal(EndCard.AtEnd.Stay, c.ReachedEnd(N.Ready, true));
        // revenir avant le générique (mpv quitte la fin) efface le refus
        c.LeftEnd();
        Play(c, 2000, 2000, Credits);
        Assert.False(c.Dismissed);
    }

    [Fact]
    public void AutoplayOffAndNotOwnedNeverChain()
    {
        var off = new EndCard();
        Assert.Null(Play(off, 2580, 2699, Credits, autoplay: false));
        Assert.True(off.Visible);
        Assert.Null(off.SecondsLeft);
        Assert.Equal(EndCard.AtEnd.Stay, off.ReachedEnd(N.Ready, false));

        var missing = new EndCard();
        Assert.Null(Play(missing, 2580, 2699, Credits, N.NotOwned));
        Assert.True(missing.Visible);
        Assert.Null(missing.SecondsLeft);
        Assert.Equal(EndCard.AtEnd.Stay, missing.ReachedEnd(N.NotOwned, true));

        var last = new EndCard();
        Play(last, 2580, 2600, Credits, N.None);
        Assert.False(last.Visible);
        Assert.Equal(EndCard.AtEnd.Close, last.ReachedEnd(N.None, true));
    }

    [Fact]
    public void SceneAfterCreditsIsNotSkipped()
    {
        var c = new EndCard();
        var middle = new MediaSpan(2500, 2600);
        Assert.Null(Play(c, 2500, 2699, middle));
        Assert.True(c.Visible);
        Assert.True(c.Compact);
        var d = new EndCard();
        d.Update(2510, Hour, middle, N.Ready, true);
        Assert.Equal(2600, d.SceneAfter);
        Assert.False(d.Compact);
        Assert.Equal(EndCard.AtEnd.PlayNext, c.ReachedEnd(N.Ready, true));
    }

    /// Sitcom : 5 s de scène après un générique entendu. Rien n'est coupé, même pas ces 5 s.
    [Fact]
    public void SitcomTagAfterCreditsIsWatched()
    {
        var c = new EndCard();
        var heard = new MediaSpan(2655, 2695);
        Assert.Null(Play(c, 2655, 2699.5, heard));
        Assert.Null(c.SceneAfter);   // la scène est déjà là
        Assert.True(c.Compact);
        Assert.Equal(EndCard.AtEnd.PlayNext, c.ReachedEnd(N.Ready, true));
    }

    [Fact]
    public void OnlyCertainCreditsAreCut()
    {
        var named = new Marker(new MediaSpan(2600, 2700), MarkerSource.NamedChapter);
        var heard = new Marker(new MediaSpan(2600, 2698.5), MarkerSource.Audio);
        var heardEarly = new Marker(new MediaSpan(2600, 2690), MarkerSource.Audio);
        var lastChapter = new Marker(new MediaSpan(2600, 2700), MarkerSource.LastChapter);
        Assert.True(EndCard.EndsWithCredits(named, Hour));
        Assert.True(EndCard.EndsWithCredits(heard, Hour));
        Assert.False(EndCard.EndsWithCredits(heardEarly, Hour));
        Assert.False(EndCard.EndsWithCredits(lastChapter, Hour));
        Assert.False(EndCard.EndsWithCredits(null, Hour));
    }

    /// Dernier chapitre « plausible » : la carte paraît à son début, mais on attend la vraie fin.
    [Fact]
    public void PlausibleLastChapterWaitsForTheEnd()
    {
        var c = new EndCard();
        var last = new MediaSpan(2580, 2700);
        for (var t = 2580.0; t <= 2699.5; t += 0.5) Assert.False(c.Update(t, Hour, last, N.Ready, true, certain: false));
        Assert.True(c.Visible);
        Assert.Equal(1, c.SecondsLeft);
        var early = new EndCard();
        early.Update(2581, Hour, last, N.Ready, true, certain: false);
        Assert.True(early.Visible);
        Assert.Null(early.SecondsLeft);   // compte affiché dans les 30 dernières secondes seulement
        Assert.Equal(EndCard.AtEnd.PlayNext, c.ReachedEnd(N.Ready, true));
    }

    [Fact]
    public void EndSurvivesTheLastFrameAndClearsOnSeekBack()
    {
        var c = new EndCard();
        Play(c, 2690, 2699.5, Credits, N.NotOwned);
        Assert.Equal(EndCard.AtEnd.Stay, c.ReachedEnd(N.NotOwned, true));
        Play(c, 2695, 2695, Credits, N.NotOwned);   // la dernière image est un peu avant
        Assert.True(c.Ended);
        c.LeftEnd();
        Assert.False(c.Ended);
    }

    [Fact]
    public void SeekIntoCreditsRestartsCountdown()
    {
        var c = new EndCard();
        Play(c, 2580, 2586, Credits);
        Assert.False(c.Update(2650, Hour, Credits, N.Ready, true));
        Assert.Equal(10, c.SecondsLeft);
    }

    [Fact]
    public void EpisodeArrivingDuringCreditsStartsAFreshCountdown()
    {
        var c = new EndCard();
        Assert.Null(Play(c, 2580, 2640, Credits, N.NotOwned));
        Assert.False(c.Update(2640.5, Hour, Credits, N.Ready, true));
        Assert.Equal(10, c.SecondsLeft);
    }

    // épisode précédent

    static MediaFile F(string name) => new($"/s/{name}.mkv", "/s", 1, 0, FilenameParser.Parse($"/s/{name}.mkv")) { Added = 0 };

    [Fact]
    public void PreviousEpisodeWithinSeasonAndAcrossSeasons()
    {
        MediaFile s1e9 = F("Show.S01E09"), s1e10 = F("Show.S01E10"), s2e1 = F("Show.S02E01"), s2e3 = F("Show.S02E03");
        var all = new[] { s1e9, s1e10, s2e1, s2e3 };
        Assert.Equal(s2e1.Path, PreviousEpisode.Before(s2e3, all)?.Path);    // trou : le plus proche avant
        Assert.Equal(s1e10.Path, PreviousEpisode.Before(s2e1, all)?.Path);   // saison d'avant
        Assert.Null(PreviousEpisode.Before(s1e9, all));                      // premier épisode
    }

    [Fact]
    public void PreviousEpisodeSkipsSpecialsAndDoubleEpisodes()
    {
        MediaFile special = F("Show.S00E01"), s1e1 = F("Show.S01E01"), dbl = F("Show.S01E02E03"), s1e4 = F("Show.S01E04");
        var all = new[] { special, s1e1, dbl, s1e4 };
        Assert.Equal(dbl.Path, PreviousEpisode.Before(s1e4, all)?.Path);
        Assert.Equal(s1e1.Path, PreviousEpisode.Before(dbl, all)?.Path);
        Assert.Null(PreviousEpisode.Before(s1e1, all));                      // pas les spéciaux
    }

    // épisode suivant

    static EpisodeInfo Info(string? air) => new(null, null, null) { AirDate = air };

    static Dictionary<int, Dictionary<int, EpisodeInfo>> Tmdb => new()
    {
        [1] = new() { [1] = Info("2025-01-01"), [2] = Info("2025-01-08"), [3] = Info("2025-01-15") },
        [2] = new() { [1] = Info("2026-01-01"), [2] = Info("2026-12-25") },
    };

    /// Résumé comparable : le chemin du fichier suivant, l'épisode manquant ou rien.
    static string Next(string current, string[] others, bool online = true)
    {
        var n = NextEpisode.After(F(current), new[] { current }.Concat(others).Select(F), online ? [1, 2] : [],
                                  online ? Tmdb : new Dictionary<int, Dictionary<int, EpisodeInfo>>(), "2026-11-22");
        return n switch
        {
            NextEpisode.InLibrary l => l.File.Path,
            NextEpisode.Missing m => $"manque {m.Key}",
            _ => "rien",
        };
    }

    static string Path(string name) => F(name).Path;

    [Fact]
    public void NextEpisodeOnline()
    {
        Assert.Equal(Path("X.S01E02"), Next("X.S01E01", ["X.S01E02"]));
        Assert.Equal("manque S01E02", Next("X.S01E01", ["X.S01E03"]));
        Assert.Equal(Path("X.S02E01"), Next("X.S01E03", ["X.S02E01"]));
        Assert.Equal("manque S02E01", Next("X.S01E03", []));
        Assert.Equal("rien", Next("X.S02E01", []));   // pas encore diffusé
        Assert.Equal(Path("X.S01E03"), Next("X.S01E01E02", ["X.S01E03"]));
        // deux versions du même épisode ne s'enchaînent pas
        Assert.Equal(Path("X.S01E02"), Next("X.S01E01.720p", ["X.S01E01.1080p", "X.S01E02"]));
        Assert.Equal(Path("X.S01E02.720p"), Next("X.S01E01.720p", ["X.S01E02.1080p", "X.S01E02.720p"]));
    }

    [Fact]
    public void NextEpisodeOffline()
    {
        Assert.Equal("manque S01E02", Next("X.S01E01", ["X.S01E03"], false));
        Assert.Equal(Path("X.S02E01"), Next("X.S01E03", ["X.S02E01"], false));
        Assert.Equal("rien", Next("X.S01E03", [], false));
    }

    // pistes

    [Fact]
    public void TracksFollowLanguageNotNumber()
    {
        var vo = new TrackTraits(2, "eng", "VO", Channels: 6);
        var next = new[] { new TrackTraits(1, "en", "VO", Channels: 6), new TrackTraits(2, "fre", "VFF", Channels: 6) };
        Assert.Equal(new TrackChoice.Track(1), TrackChoice.Matching(vo, next, false));

        var quebec = new TrackTraits(1, "fre", "VFQ");
        var french = new[] { new TrackTraits(1, "fra", "VFF"), new TrackTraits(2, "fra", "VFQ 5.1") };
        Assert.Equal(new TrackChoice.Track(2), TrackChoice.Matching(quebec, french, false));

        var forced = new TrackTraits(1, "fre", "Forced", Forced: true);
        var full = new TrackTraits(1, "fr", "Complets");
        Assert.Equal(new TrackChoice.Off(), TrackChoice.Matching(forced, [full], true));
        Assert.Equal(new TrackChoice.Track(3), TrackChoice.Matching(full, [forced, new TrackTraits(3, "fre", "Full")], true));
        Assert.Equal(new TrackChoice.Off(), TrackChoice.Matching(null, [full], true));
        Assert.Equal(new TrackChoice.Automatic(), TrackChoice.Matching(vo, [full], false));
    }

    // empreinte audio, sur des sons fabriqués

    sealed class Seeded(ulong state)
    {
        public ulong Next()
        {
            state += 0x9E3779B97F4A7C15;
            var z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            return z ^ (z >> 31);
        }
        public float In(float lo, float hi) => lo + (float)((Next() >> 40) / (double)(1UL << 24)) * (hi - lo);
    }

    /// « Musique » non périodique : trois notes tirées au hasard toutes les 0,3 s.
    static float[] Music(double seconds, ulong seed)
    {
        var r = new Seeded(seed);
        int note = (int)(0.3 * 8000), total = (int)(seconds * 8000);
        var outp = new List<float>(total + note);
        while (outp.Count < total)
        {
            var f = new[] { r.In(300, 2000), r.In(300, 2000), r.In(300, 2000) };
            for (var i = 0; i < note; i++)
            {
                var t = i / 8000f;
                float v = 0;
                foreach (var x in f) v += MathF.Sin(2 * MathF.PI * x * t);
                outp.Add(v * 0.12f + r.In(-0.02f, 0.02f));
            }
        }
        return outp.Take(total).ToArray();
    }

    static EpisodeAudio Episode(int n, double? introAt, bool sameCredits = true, float gain = 1, string? id = null)
    {
        var head = Music(75, (ulong)(1000 + n));
        if (introAt is { } at)
        {
            var intro = Music(20, 7);
            var start = (int)(at * 8000);
            for (var i = 0; i < intro.Length; i++) head[start + i] = intro[i] * gain;
        }
        var tail = Music(35, (ulong)(2000 + n)).Concat(Music(25, sameCredits ? 9UL : (ulong)(3000 + n))).ToArray();
        return new EpisodeAudio(id ?? $"e{n}", n, 150, AudioFingerprint.FromSamples(head), AudioFingerprint.FromSamples(tail));
    }

    [Fact]
    public void DetectsSharedIntroAtDifferentOffsets()
    {
        var eps = new[] { Episode(1, 5), Episode(2, 23.04, gain: 0.5f), Episode(3, 41.37), Episode(4, null, sameCredits: false) };
        var found = SeasonAudioDetector.Detect(eps);
        foreach (var (id, at) in new[] { ("e1", 5.0), ("e2", 23.04), ("e3", 41.37) })
        {
            Assert.InRange(found[id].Intro?.Start ?? -99, at - 1, at + 1);
            Assert.InRange(found[id].Intro?.End ?? -99, at + 19, at + 21);
            // fin analysée : 60 dernières secondes, le générique commence 35 s dedans
            Assert.InRange(found[id].Credits?.Start ?? -99, 125 - 1.2, 125 + 1.2);
            Assert.InRange(found[id].Credits?.End ?? -99, 150 - 0.1, 150 + 0.1);
        }
        Assert.Null(found["e4"].Intro);
        Assert.Null(found["e4"].Credits);
    }

    [Fact]
    public void NothingInCommonMeansNoButton()
    {
        var found = SeasonAudioDetector.Detect([Episode(1, null, sameCredits: false), Episode(2, null, sameCredits: false)]);
        Assert.Null(found["e1"].Intro);
        Assert.Null(found["e1"].Credits);
    }

    [Fact]
    public void SameEpisodeTwiceIsNeverCompared()
    {
        var found = SeasonAudioDetector.Detect([Episode(1, 5), Episode(1, 5, id: "copie")]);
        Assert.Null(found["e1"].Intro);
        Assert.Null(found["copie"].Credits);
    }

    [Fact]
    public void SilenceIsNotAMatch()
    {
        var quiet = AudioFingerprint.FromSamples(new float[8000 * 40]);
        Assert.Null(AudioFingerprint.CommonSpan(quiet, quiet, SeasonAudioDetector.IntroLength));
    }

    [Fact]
    public void FingerprintRoundTrip()
    {
        var f = AudioFingerprint.FromSamples(Music(3, 1));
        Assert.Equal(f.Words, AudioFingerprint.FromData(f.Data)!.Words);
    }
}
