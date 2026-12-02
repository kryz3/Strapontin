namespace Strapontin.Core;

/// Visuels d'une fiche gardés sur le disque (affiche, grand fond) : ceux qui manquent sont retéléchargés.
/// Une fiche de la bibliothèque n'affiche que ses copies locales ; si elles manquent (cache vidé…), rien ne les
/// faisait revenir et la page restait sans image.
public static class Artwork
{
    public sealed record Missing(string Path, string Size, string Destination);

    /// Ce qu'il faut télécharger pour que chaque fiche ait son affiche et son fond sur le disque.
    public static List<Missing> MissingFor(IEnumerable<Media> media, Func<Media, string> posterPath, Func<Media, string> backdropPath,
                                           Func<string, bool> exists)
    {
        var outp = new List<Missing>();
        foreach (var m in media)
        {
            if (m.PosterPath is { } p && !exists(posterPath(m))) outp.Add(new Missing(p, "w500", posterPath(m)));
            if (m.BackdropPath is { } b && !exists(backdropPath(m))) outp.Add(new Missing(b, "w1280", backdropPath(m)));
        }
        return outp;
    }
}
