using System.Text.RegularExpressions;

namespace Strapontin.Core;

// Intro, récap, générique de fin : ce que disent les chapitres et l'empreinte audio. Logique pure, testée.

/// Un passage de la vidéo, en secondes.
public sealed record MediaSpan(double Start, double End)
{
    public double Length => End - Start;
}

public sealed record Chapter(string Title, double Start);

public enum MarkerSource { NamedChapter, LastChapter, Audio }

public sealed record Marker(MediaSpan Span, MarkerSource Source);

/// Ce que l'analyse audio a trouvé dans un épisode.
public sealed record DetectedMarkers(MediaSpan? Intro = null, MediaSpan? Credits = null);

internal enum ChapterRole
{
    Intro, Recap, Credits,
    /// « Générique », « Credits » : début ou fin selon la place du chapitre.
    Theme,
    /// Après le générique (épilogue, scène bonus) : ni l'un ni l'autre.
    Story,
}

internal static class ChapterTitle
{
    public static ChapterRole? Role(string raw)
    {
        // sans accents latins ; les autres écritures telles quelles (« オープニング » perdrait ses marques)
        var latin = raw.EnumerateRunes().All(r => r.Value < 0x0370);
        var t = latin ? Uni.Fold(raw) : raw.ToLowerInvariant();
        t = Regex.Replace(t, @"[\s._:\-–—'’]+", " ").Trim();
        bool Has(string p) => Regex.IsMatch(t, p);

        if (Has(@"post ?(credit|generique)|after (the )?credits|apres (le )?generique|\bepilog(ue|o)?\b")) return ChapterRole.Story;
        if (Has(@"\b(recap|recapitulatif|previously|precedemment|episodes? precedents?|resume (de l|des|du|precedent)|last time on|was bisher geschah|ruckblick|rueckblick|riassunto|resumen|anteriormente|nelle puntate precedenti)\b|^resume$|前回|あらすじ"))
            return ChapterRole.Recap;
        if (Has(@"generique (de |du )?(debut|ouverture)|generique d ouverture|\b(opening|main titles?|title sequence|theme song|vorspann|abertura|apertura|cabecera|sigla iniziale|creditos iniciales)\b|^(nc ?)?op ?\d*$|オープニング|片头"))
            return ChapterRole.Intro;
        if (Has(@"generique (de )?fin|\b(end(ing)? (credits?|titles?|theme)|closing (credits?|titles?)|ending|outro|abspann|nachspann|creditos finales|encerramento|titoli di coda|sigla finale)\b|^(nc ?)?ed ?\d*$|エンディング|片尾"))
            return ChapterRole.Credits;
        if (Has(@"^intro( ?\d+)?$|^introduction$|^intro (start|sequence|credits)$")) return ChapterRole.Intro;
        if (Has(@"\bgeneriques?\b|^credits?( ?\d+)?$|^creditos?$|^sigla$")) return ChapterRole.Theme;
        return null;
    }
}

/// Les repères d'un épisode : chapitres d'abord, puis l'empreinte audio.
public sealed record PlaybackMarkers
{
    public Marker? Intro { get; private set; }
    public Marker? Recap { get; private set; }
    public Marker? Credits { get; private set; }

    public PlaybackMarkers() { }

    public PlaybackMarkers(IEnumerable<Chapter> raw, DetectedMarkers? detected, double d)
    {
        if (d <= 0) return;
        var chapters = raw.Where(c => c.Start >= 0 && c.Start < d).OrderBy(c => c.Start).ToList();
        var spans = chapters.Select((c, i) => new MediaSpan(c.Start, i + 1 < chapters.Count ? chapters[i + 1].Start : d)).ToList();
        var roles = chapters.Select(c => ChapterTitle.Role(c.Title)).ToList();

        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            var early = span.Start < d * 0.4;
            var shortSpan = span.Length >= 3 && span.Length <= 300;
            switch (roles[i])
            {
                case ChapterRole.Recap when early && shortSpan && Recap == null:
                    Recap = new Marker(span, MarkerSource.NamedChapter); break;
                case ChapterRole.Intro when early && shortSpan && Intro == null:
                    Intro = new Marker(span, MarkerSource.NamedChapter); break;
                case ChapterRole.Theme when span.Start < d * 0.35 && shortSpan && Intro == null:
                    Intro = new Marker(span, MarkerSource.NamedChapter); break;
                case ChapterRole.Credits when span.Start >= d * 0.5:
                    Credits ??= new Marker(span, MarkerSource.NamedChapter); break;
                case ChapterRole.Theme when span.Start >= d * 0.65:
                    Credits ??= new Marker(span, MarkerSource.NamedChapter); break;
            }
        }

        if (Credits == null && spans.Count > 0 && LastChapterIsCredits(spans[^1], roles[^1], chapters.Select(c => c.Start).ToList(), d))
            Credits = new Marker(spans[^1], MarkerSource.LastChapter);
        if (Intro == null && detected?.Intro is { } s && s.End < d) Intro = new Marker(s, MarkerSource.Audio);
        if (Credits == null && detected?.Credits is { } c && c.Start < d)
            Credits = new Marker(new MediaSpan(c.Start, Math.Min(d, c.End)), MarkerSource.Audio);
    }

    /// Dernier chapitre = générique s'il commence dans les 15 derniers % et dure moins de 5 min.
    internal static bool LastChapterIsCredits(MediaSpan last, ChapterRole? role, IReadOnlyList<double> starts, double d)
    {
        if (role != null || starts.Count < 2 || last.Start < d * 0.85 || last.Length < 5 || last.Length >= 300) return false;
        // chapitres posés toutes les N minutes par l'outil d'encodage : le dernier ne veut rien dire
        var gaps = starts.Zip(starts.Skip(1), (a, b) => b - a).ToList();
        if (gaps.Count >= 2 && gaps.Max() - gaps.Min() < 1.5 && last.Length <= gaps.Max() + 1.5) return false;
        return true;
    }

    /// Le bouton à montrer à cette position.
    public SkipOffer? Skip(double t)
    {
        MediaSpan? Inside(Marker? m) => m?.Span is { } s && t >= s.Start && t < s.End - 1 ? s : null;
        // détection audio : un cheveu avant la fin mesurée, pour ne jamais manger le début de la scène
        double Target(Marker? m, MediaSpan s) => m?.Source == MarkerSource.Audio ? Math.Max(s.Start, s.End - 0.3) : s.End;
        if (Inside(Recap) is { } r) return new SkipOffer(SkipOffer.KindOf.Recap, Target(Recap, r));
        if (Inside(Intro) is { } i) return new SkipOffer(SkipOffer.KindOf.Intro, Target(Intro, i));
        return null;
    }

    /// Vu : à partir du générique s'il est connu, sinon à 92 %.
    public static bool IsWatched(double position, double duration, double? creditsStart)
    {
        if (duration <= 0) return false;
        if (creditsStart is { } c) return position >= c;
        return position / duration > 0.92;
    }
}

public sealed record SkipOffer(SkipOffer.KindOf Kind, double Target)
{
    public enum KindOf { Intro, Recap }
}

/// La carte « Épisode suivant » : quand elle paraît, son compte à rebours, quoi faire à la fin.
/// Le compte suit la position de lecture : en pause il s'arrête.
public sealed class EndCard
{
    public enum NextKind
    {
        Ready,
        /// Pas dans la bibliothèque : on propose, on n'enchaîne jamais.
        NotOwned,
        None,
    }

    public enum AtEnd { PlayNext, Stay, Close }

    public const double Countdown = 10;
    public const double FallbackWindow = 30;

    public bool Visible { get; private set; }
    public int? SecondsLeft { get; private set; }
    /// 0…1 du compte à rebours.
    public double? Fraction { get; private set; }
    public bool Dismissed { get; private set; }
    /// Une scène suit le générique : proposer de le passer plutôt que d'enchaîner.
    public double? SceneAfter { get; private set; }
    /// Pendant la scène qui suit le générique : la carte se replie.
    public bool Compact { get; private set; }
    public bool Ended { get; private set; }

    double? anchor;
    double? last;
    NextKind? lastNext;

    public static double Start(double duration, MediaSpan? credits) => credits?.Start ?? duration - Math.Min(FallbackWindow, duration / 4);

    /// Ce qu'on sait coupable sans rien perdre : un générique nommé ou entendu qui va jusqu'à la fin du fichier
    /// (à 2 s près). Un dernier chapitre « plausible » ne suffit pas.
    public static bool EndsWithCredits(Marker? credits, double d) =>
        credits is { } c && c.Source != MarkerSource.LastChapter && d - c.Span.End <= 2;

    /// À chaque avancée de la lecture. true : c'est le moment d'enchaîner.
    /// - certain : ce qui reste après le début du générique n'est que du générique (voir `EndsWithCredits`).
    ///   Sinon le compte va jusqu'à la vraie fin du fichier : rien n'est coupé.
    public bool Update(double t, double d, MediaSpan? credits, NextKind next, bool autoplay, bool certain = true)
    {
        if (d <= 0) return false;
        try
        {
            var start = Start(d, credits);
            // arrivé entre-temps (téléchargement fini) : le compte part de maintenant, jamais d'un enchaînement immédiat
            if (lastNext != next) { if (anchor != null) anchor = t; lastNext = next; }
            if (!(t >= start || Ended))
            {
                Dismissed = false;
                anchor = null;
                Show(null);
                Visible = false;
                SceneAfter = null;
                Compact = false;
                return false;
            }
            // arrivée dans le générique ou saut dedans : le compte repart
            if (anchor == null) anchor = t; else if (last is { } l && Math.Abs(t - l) > 2) anchor = t;
            // quelque chose suit le générique (scène, bonus) : on ne le coupe pas, la carte se fait discrète pendant
            double? scene = credits is { } c && d - c.End > 2 ? c.End : null;
            SceneAfter = scene is { } sc && t < sc - 1 ? sc : null;
            Compact = scene is { } sc2 && t >= sc2 - 0.5;
            // générique repéré et seul jusqu'à la fin : coupé après 10 s. Pas de générique repéré (streaming) : pareil,
            // 10 s à partir de 30 s avant la fin (au plus 20 s perdues ; « Regarder le générique » reste possible)
            var cut = (certain && scene == null && credits != null) || credits == null;

            Visible = next != NextKind.None && (!Dismissed || (Ended && next == NextKind.Ready));
            if (!Visible || next != NextKind.Ready || !autoplay || Dismissed || Ended || anchor is not { } a)
            {
                Show(null);
                return false;
            }
            if (cut)
            {
                var end = Math.Min(a + Countdown, d);
                Show((end - t, end - a));
                return end < d - 0.5 && t >= end;
            }
            // pas sûr de ce qui reste : on compte jusqu'à la vraie fin, et on ne l'affiche qu'à 30 s
            Show(d - t <= FallbackWindow ? (d - t, Math.Min(FallbackWindow, d - start)) : null);
            return false;
        }
        finally { last = t; }
    }

    void Show((double Left, double Total)? v)
    {
        SecondsLeft = v is { } x ? Math.Max(0, (int)Math.Ceiling(x.Left)) : null;
        Fraction = v is { } y ? (y.Total > 0 ? Math.Min(1, Math.Max(0, 1 - y.Left / y.Total)) : 1) : null;
    }

    /// Revenu en arrière depuis la fin. (Pas déduit de la position : mpv recule un peu en s'arrêtant sur la dernière image.)
    public void LeftEnd() => Ended = false;

    /// « Regarder le générique ».
    public void Dismiss()
    {
        Dismissed = true;
        Visible = false;
        Show(null);
    }

    public AtEnd ReachedEnd(NextKind next, bool autoplay)
    {
        Show(null);
        switch (next)
        {
            case NextKind.None:
                Visible = false;
                return AtEnd.Close;
            case NextKind.NotOwned:
                if (Dismissed) { Visible = false; return AtEnd.Close; }
                break;
            case NextKind.Ready:
                if (autoplay && !Dismissed) return AtEnd.PlayNext;
                break;
        }
        Ended = true;
        Visible = true;
        SceneAfter = null;
        Compact = false;
        return AtEnd.Stay;
    }
}
