using System.Text;
using System.Text.Json;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Mêmes cas que SubtitleSyncTests / OpenSubtitlesTests côté Mac.
public class SubtitleSyncTests
{
    const double Ntsc = 24000.0 / 1001;

    [Fact]
    public void ParseAndRank()
    {
        const string json = """
        {"data":[
         {"attributes":{"language":"en","release":"Show.S04E20.720p","download_count":900,"files":[{"file_id":1,"file_name":"a.srt"}]}},
         {"attributes":{"language":"fr","release":"Show.S04E20.VOSTFR","download_count":50,"ai_translated":true,"files":[{"file_id":2}]}},
         {"attributes":{"language":"fr","release":"Show.S04E20.FRENCH","download_count":10,"files":[{"file_id":3}]}},
         {"attributes":{"language":"fr","files":[]}}
        ]}
        """;
        var r = OpenSubtitlesClient.Rank(OpenSubtitlesClient.ParseSearch(json), ["fr", "en"]);
        Assert.Equal([3, 2, 1], r.Select(x => x.Id));
        Assert.True(r[1].MachineTranslated);
    }

    [Fact]
    public void Hash()
    {
        var zero = new byte[OpenSubtitlesHash.Chunk];
        Assert.Equal(200_000UL.ToString("x16"), OpenSubtitlesHash.Hash(200_000, zero, zero));
        var head = new byte[OpenSubtitlesHash.Chunk];
        var tail = new byte[OpenSubtitlesHash.Chunk];
        head[0] = 1; tail[8] = 2;
        Assert.Equal(200_003UL.ToString("x16"), OpenSubtitlesHash.Hash(200_000, head, tail));
        var ff = new byte[OpenSubtitlesHash.Chunk];
        for (var i = 0; i < 8; i++) ff[i] = 0xFF;
        Assert.Equal("0000000000000000", OpenSubtitlesHash.Hash(1, ff, zero));
    }

    [Fact]
    public void HashFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hash-{Guid.NewGuid():N}.bin");
        try
        {
            var d = new byte[300_000];
            d[0] = 5;
            d[300_000 - 8] = 7;
            File.WriteAllBytes(path, d);
            Assert.Equal(300_012UL.ToString("x16"), OpenSubtitlesHash.HashFile(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReleaseSimilarityOrder()
    {
        const string video = "Dune.Part.Two.2024.1080p.BluRay.x264-SPARKS.mkv";
        var same = ReleaseSimilarity.Score("Dune.Part.Two.2024.1080p.BluRay.x264-SPARKS", video);
        var web = ReleaseSimilarity.Score("Dune.Part.Two.2024.1080p.WEB-DL.DDP5.1.H.264-FLUX", video);
        var extended = ReleaseSimilarity.Score("Dune.Part.Two.2024.EXTENDED.1080p.BluRay.x264-OTHER", video);
        Assert.True(same > web);
        Assert.True(same > extended);
        Assert.True(web > extended);
        Assert.Equal(0, ReleaseSimilarity.Score("Dune", ""));
    }

    [Fact]
    public void MergeAndRank()
    {
        SubtitleResult[] main =
        [
            new(1, "fr", "Film.2024.WEB-DL-AAA", 5000, false, false),
            new(2, "fr", "Film.2024.BluRay-BBB", 100, false, false),
        ];
        SubtitleResult[] hashed = [new(3, "fr", "Film.2024.HDTV-CCC", 3, false, false, HashMatch: true)];
        var r = OpenSubtitlesClient.Merge(main, hashed, ["fr"], ["Film.2024.1080p.BluRay.x264-BBB.mkv"]);
        Assert.Equal([3, 2, 1], r.Select(x => x.Id));
    }

    [Fact]
    public void SrtRoundTripAndRetime()
    {
        const string text = "﻿1\r\n00:00:01,500 --> 00:00:03,000\r\nBonjour\r\n\r\n2\r\n00:01:00,000 --> 00:01:02,250\r\nLigne 1\r\nLigne 2\r\n";
        var cues = SRT.Parse(SRT.Decode(Encoding.UTF8.GetBytes(text))!);
        Assert.Equal([new SubtitleCue(1.5, 3, "Bonjour"), new SubtitleCue(60, 62.25, "Ligne 1\nLigne 2")], cues);
        Assert.Equal(cues, SRT.Parse(SRT.Write(cues)));
        Assert.Equal([1, 118], SRT.Retime(cues, -2, 2).Select(c => c.Start));
        Assert.Single(SRT.Retime(cues, -10, 1));
        Assert.Equal("Café", SRT.Decode([0x43, 0x61, 0x66, 0xE9]));
    }

    [Fact]
    public void AlignerFindsOffsetAndFramerate()
    {
        var cuesVideo = new List<SubtitleCue>();
        double t = 5;
        var k = 0;
        while (t < 1500)
        {
            var len = 1.0 + (k * 7 % 5) * 0.6;
            cuesVideo.Add(new SubtitleCue(t, t + len, ""));
            t += len + 1.5 + (k * 13 % 7) * 0.9;
            k++;
        }
        var energies = new float[(int)(1600 * SubtitleAligner.Rate)];
        Array.Fill(energies, 1e-6f);
        foreach (var c in cuesVideo) for (var i = (int)(c.Start * 100); i < (int)(c.End * 100); i++) energies[i] = 1e-2f;
        var speech = SubtitleAligner.Speech([(0, energies)]);

        var ratio = 25 / Ntsc;
        var cuesSub = cuesVideo.Select(c => new SubtitleCue((c.Start - 7) / ratio, (c.End - 7) / ratio, "")).Where(c => c.Start > 0).ToList();
        var r = SubtitleAligner.Align(speech, cuesSub);
        Assert.NotNull(r);
        Assert.Equal(ratio, r!.Ratio, 9);
        Assert.InRange(r.Offset, 6.9, 7.1);
        Assert.True(r.Score > r.UnchangedScore);

        var parts = new List<(double, float[])> { (200.0, energies[20000..50000]), (900.0, energies[90000..120000]) };
        var r2 = SubtitleAligner.Align(SubtitleAligner.Speech(parts), cuesSub);
        Assert.Equal(ratio, r2!.Ratio, 9);
        Assert.InRange(r2.Offset, 6.9, 7.1);
    }

    [Fact]
    public void FftRoundTrip()
    {
        double[] re = [1, 2, 3, 4, 0, 0, 0, 0];
        var im = new double[8];
        Fft.Transform(re, im, false);
        Assert.Equal(10, re[0], 9);
        Fft.Transform(re, im, true);
        Assert.Equal(4, re[3], 9);
        Assert.Equal(0, im[2], 9);
    }

    [Fact]
    public void Framerates()
    {
        Assert.Equal(Ntsc, SubtitleAligner.StandardFps(23.976));
        Assert.Equal(25, SubtitleAligner.StandardFps(50));
        Assert.Null(SubtitleAligner.StandardFps(0));
        Assert.Equal(Ntsc / 25, SubtitleAligner.Ratio(23.976, 25)!.Value, 9);
        Assert.Equal("23,976 → 25 i/s", SubtitleAligner.Label(SubtitleAligner.Ratio(23.976, 25)!.Value));
        Assert.Equal(1, SubtitleAligner.Ratio(25, 50));
        Assert.Single(SubtitleAligner.Candidates(23.976, 25));
        Assert.Equal(3, SubtitleAligner.Candidates(null, 25).Count);
        Assert.Equal(SubtitleAligner.Ratios.Length, SubtitleAligner.Candidates(null, null).Count);
    }

    [Fact]
    public void RankPrefersSameFramerate()
    {
        SubtitleResult[] list =
        [
            new(1, "fr", "Film", 900, false, false, Fps: 23.976),
            new(2, "fr", "Film", 10, false, false, Fps: 25),
        ];
        Assert.Equal([2, 1], OpenSubtitlesClient.Rank(list, ["fr"], videoFps: 25).Select(x => x.Id));
        Assert.Equal([1, 2], OpenSubtitlesClient.Rank(list, ["fr"]).Select(x => x.Id));
        Assert.Equal(25, OpenSubtitlesClient.ParseSearch("""{"data":[{"attributes":{"language":"fr","fps":25.0,"files":[{"file_id":9}]}}]}""")[0].Fps);
    }

    /// HIMYM S06E01 en IPTV : vidéo de 20:43,87, dernière réplique à 21:02,59 ; seul 23,976 → 25 la fait tenir.
    [Fact]
    public void DurationRulesOutUnchangedSpeed()
    {
        SubtitleCue[] cues = [new(0.8, 2, ""), new(1260, 1262.59, "")];
        var all = SubtitleAligner.Ratios.Select(r => r.Ratio).ToList();
        var r = SubtitleAligner.Plausible(all, cues, 1243.87);
        Assert.DoesNotContain(1.0, r);
        Assert.Equal(Ntsc / 25, r[0], 9);
        Assert.Equal([1.0], SubtitleAligner.Plausible([1], cues, 1243.87));
        Assert.Equal(62.1935, SubtitleAligner.MaxOffset(1243.87), 3);
        Assert.Equal(120, SubtitleAligner.MaxOffset(7200));
        SubtitleCue[] credited = [new(1, 2, "Hi"), new(1230, 1240, "Bye"), new(1300, 1305, "Sync by n17t01 - www.addic7ed.com")];
        Assert.Contains(1.0, SubtitleAligner.Plausible([1], credited, 1243.87));
        Assert.Contains(1.0, SubtitleAligner.Plausible(all, credited, 1243.87));
    }

    [Fact]
    public void PaceFromRuntime()
    {
        Assert.Equal(SubtitleAligner.Pace.Accelerated, SubtitleAligner.PaceOf(6905, 120));
        Assert.Equal(SubtitleAligner.Pace.Original, SubtitleAligner.PaceOf(7220, 120));
        Assert.Null(SubtitleAligner.PaceOf(1245.04, 23));
        Assert.Null(SubtitleAligner.PaceOf(1297.2, 23));
        Assert.Null(SubtitleAligner.PaceOf(1245.04, 20));
        Assert.Null(SubtitleAligner.PaceOf(6905, null));
        Assert.Null(SubtitleAligner.PaceOf(200, 120));
        Assert.Null(SubtitleAligner.PaceOf(3000, 120));
    }

    /// Vraies durées mesurées sur How I Met Your Mother en streaming (FR S6 accélérée, FR S7 et EN d'origine).
    [Fact]
    public void AutoRatioOnRealEpisodes()
    {
        var speedup = Ntsc / 25;
        static SubtitleCue[] Cues(double lastEnd) => [new(1, 3, "Kids…"), new(lastEnd - 2, lastEnd, "Bye")];
        static double? Auto(double last, double? sub = null, double? video = null, double duration = 0, int? runtime = 23, bool stream = true) =>
            SubtitleAligner.AutoRatio(Cues(last), sub, video, duration, runtime, stream);
        Assert.Equal(speedup, Auto(1255.4, video: 24.9992, duration: 1245.04)!.Value, 9);
        Assert.Equal(speedup, Auto(1267.3, video: 24.9992, duration: 1241.84)!.Value, 9);
        Assert.Equal(speedup, Auto(1200, video: 25, duration: 1244.84)!.Value, 9);
        Assert.Null(Auto(1200, video: 25, duration: 1244.84, stream: false));
        Assert.Equal(speedup, Auto(1200, sub: 23.976, video: 25, duration: 1244.84)!.Value, 9);
        Assert.Equal(speedup, Auto(1255.4, sub: 25, video: 25, duration: 1245.04)!.Value, 9);
        Assert.Null(Auto(1280, video: 24, duration: 1295.39));
        Assert.Null(Auto(1280, sub: 23.976, video: 24, duration: 1295.39));
        Assert.Null(Auto(1267.3, video: 23.976, duration: 1293.61));
        Assert.Null(Auto(1200, sub: 25, video: 25, duration: 1244.84));
        Assert.Null(Auto(7000, sub: 23.976, video: 25, duration: 7220, runtime: 120));
    }

    [Fact]
    public void DownloadQuotaParsing()
    {
        var i = OpenSubtitlesClient.ParseDownload("""{"link":"https://dl.example/f.srt","file_name":"f.srt","requests":3,"remaining":2,"message":"","reset_time":"23 hours","reset_time_utc":"2026-12-08T09:05:00.000Z"}""");
        Assert.Equal(2, i.Remaining);
        Assert.Equal("f.srt", i.FileName);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 9, 5, 0, TimeSpan.Zero), i.ResetAt);
        var q = OpenSubtitlesClient.ParseDownload("""{"requests":6,"remaining":-1,"message":"You have downloaded your allowed 5 subtitles for 24h","reset_time_utc":"2026-12-08T09:05:00Z"}""");
        Assert.Null(q.Link);
        Assert.Equal(-1, q.Remaining);
        Assert.NotNull(q.ResetAt);
        Assert.Contains("reprise à", OpenSubtitlesException.Quota(q.ResetAt).Message);
        Assert.Equal("quota OpenSubtitles atteint pour aujourd'hui", OpenSubtitlesException.Quota(null).Message);
    }

    [Fact]
    public void RememberedSubtitles()
    {
        var eng = new TrackTraits(3, "eng", null);
        var online = new TrackTraits(9, null, "EN · How.I.Met…", External: true);
        var audio = new TrackTraits(1, "eng", null, Channels: 2);
        var a = RememberedTracks.Remembering(audio, online, true, new RememberedTracks(null, eng));
        Assert.Equal(eng, a.Subtitle);
        Assert.False(a.SubtitleOff);
        Assert.True(RememberedTracks.Remembering(audio, null, true, null).SubtitleOff);
        var b = RememberedTracks.Remembering(audio, null, false, a);
        Assert.Equal(eng, b.Subtitle);
        Assert.NotEqual(true, b.SubtitleOff);
        var old = Json.Deserialize<RememberedTracks>("""{"audio":{"id":1,"channels":2,"external":false,"forced":false}}""");
        Assert.NotNull(old);
        Assert.Null(old!.SubtitleOff);
    }
}
