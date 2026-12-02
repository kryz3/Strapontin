namespace Strapontin.Core;

/// Surveille un flux en direct et décide quoi faire quand il se fige, s'arrête ou échoue : fonction pure,
/// appelée deux fois par seconde par le lecteur, testable sans réseau.
///
/// Réparation graduée, sans action de l'utilisateur : se recaler au bord du direct, puis rouvrir le flux, puis un
/// débit plus bas (HLS), puis une autre adresse de la même chaîne ; avec des délais croissants et une limite :
/// jamais de boucle infinie.
public sealed class LiveWatchdog
{
    public sealed record Observation(double Time, double? Position, bool UserPaused = false, double? CacheSeconds = null,
                                     bool Ended = false, bool Failed = false);

    public enum Action { SeekToLive, Reload, LowerBitrate, AlternateSource, /** Abandon : « Chaîne indisponible » + « Réessayer ». */ GiveUp }

    /// Tolérances : figé au-delà de `StallAfter` s sans progression ; démarrage toléré `StartupGrace` s.
    public double StallAfter { get; set; } = 5;
    public double StartupGrace { get; set; } = 15;
    /// Après une réparation, le flux répondait il y a peu : on attend moins longtemps avant l'essai suivant.
    public double ReopenGrace { get; set; } = 8;
    public int MaxAttempts { get; set; } = 10;
    /// Délais avant chaque essai successif.
    public double[] Backoff { get; set; } = [0, 1, 2, 4, 8, 15, 30];
    public bool HasLowerBitrate { get; set; }
    public bool HasAlternate { get; set; }

    double? startedAt;
    double grace = 15;
    double? lastPosition;
    double? lastProgressAt;
    int attempts;
    double nextAttemptAt;
    double? incidentAt;
    /// Durée de la dernière panne réparée (s), pour le journal.
    public double? LastRecovery { get; private set; }
    public bool IsRecovering => incidentAt != null;

    /// Nouvelle ouverture du flux (au lancement ou après une réparation) : délai de démarrage à nouveau.
    public void Opened(double t)
    {
        grace = incidentAt == null ? StartupGrace : ReopenGrace;
        startedAt = t;
        lastPosition = null;
        lastProgressAt = null;
    }

    public Action? Observe(Observation o)
    {
        startedAt ??= o.Time;
        // la lecture avance : tout va bien, et une panne en cours est réparée
        if (o.Position is { } p && lastPosition is { } last && p > last + 0.05)
        {
            lastProgressAt = o.Time;
            lastPosition = p;
            if (incidentAt is { } since)
            {
                LastRecovery = o.Time - since;
                incidentAt = null;
                attempts = 0;
            }
            return null;
        }
        if (lastPosition == null && o.Position is { } p2) { lastPosition = p2; lastProgressAt = o.Time; }
        // pause voulue : rien à réparer (une erreur ou une fin de flux passe avant)
        if (o.UserPaused && !o.Failed && !o.Ended) { lastProgressAt = o.Time; return null; }

        bool broken;
        if (o.Failed || o.Ended) broken = true;
        else if (lastProgressAt is { } since2) broken = o.Time - since2 > StallAfter;
        else broken = o.Time - (startedAt ?? o.Time) > grace;   // n'a jamais démarré
        if (!broken) return null;
        if (incidentAt == null) { incidentAt = o.Time; nextAttemptAt = o.Time; }
        if (o.Time < nextAttemptAt) return null;
        if (attempts >= MaxAttempts) return Action.GiveUp;

        var step = attempts;
        attempts++;
        nextAttemptAt = o.Time + Backoff[Math.Min(step + 1, Backoff.Length - 1)];
        // l'échelle : recaler au bord du direct (seulement pour un figeage avec des données en réserve), rouvrir,
        // puis l'autre adresse de la chaîne dès le 2e essai s'il y en a une, débit plus bas, et on alterne en espaçant
        if (step == 0) return !o.Failed && !o.Ended && (o.CacheSeconds ?? 0) > 1 ? Action.SeekToLive : Action.Reload;
        if (step == 1) return HasAlternate ? Action.AlternateSource : (HasLowerBitrate ? Action.LowerBitrate : Action.Reload);
        if (step == 2 && HasLowerBitrate && HasAlternate) return Action.LowerBitrate;
        return HasAlternate && step % 2 == 1 ? Action.AlternateSource : Action.Reload;
    }

    /// « Réessayer » après un abandon.
    public void Reset()
    {
        attempts = 0;
        incidentAt = null;
        nextAttemptAt = 0;
        startedAt = null;
        lastPosition = null;
        lastProgressAt = null;
    }
}

/// Options mpv / ffmpeg adaptées au direct : reconnexion automatique, cache court, démarrage rapide.
public static class LiveOptions
{
    /// User-Agent par défaut vers les serveurs IPTV : beaucoup coupent la connexion aux clients inconnus
    /// et n'acceptent que les lecteurs courants.
    public const string DefaultUserAgent = "VLC/3.0.20 LibVLC/3.0.20";

    public static List<(string Key, string Value)> Mpv(string? userAgent, string? referer)
    {
        var lavf = new List<string> { "reconnect=1", "reconnect_streamed=1", "reconnect_on_network_error=1",
                                      "reconnect_on_http_error=4xx,5xx", "reconnect_delay_max=4", "rw_timeout=10000000" };
        if (!string.IsNullOrEmpty(referer)) lavf.Add($"referer={referer}");
        var outp = new List<(string, string)>
        {
            ("stream-lavf-o", string.Join(",", lavf)),
            ("cache", "yes"),
            ("demuxer-max-bytes", "64MiB"),
            ("demuxer-readahead-secs", "8"),
            ("cache-pause-initial", "no"),
            ("cache-pause-wait", "1"),
            ("hls-bitrate", "max"),
            ("network-timeout", "10"),
            ("user-agent", string.IsNullOrEmpty(userAgent) ? DefaultUserAgent : userAgent),
        };
        if (!string.IsNullOrEmpty(referer)) outp.Add(("referrer", referer));
        return outp;
    }
}
