using System.Globalization;
using System.Text;

namespace Strapontin.Core;

/// Recherche dans le catalogue et la bibliothèque (barre d'outils et Découvrir).
public static class CatalogSearch
{
    /// Sans accents ni majuscules : « shogun » trouve « Shōgun », « amelie » trouve « Amélie ».
    public static string Fold(string s)
    {
        var d = s.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLower(CultureInfo.GetCultureInfo("fr-FR"));
    }

    /// Les titres qui correspondent exactement d'abord, puis ceux qui commencent par la recherche ; sinon l'ordre de TMDb
    /// (qui renvoie les films avant les séries : la série « Shōgun » finissait derrière « Shogun Cop »).
    public static List<TMDbSearchResult> Rank(IEnumerable<TMDbSearchResult> results, string query)
    {
        var q = Fold(query.Trim());
        int Score(TMDbSearchResult r) { var t = Fold(r.Title); return t == q ? 0 : t.StartsWith(q, StringComparison.Ordinal) ? 1 : 2; }
        return results.Select((r, i) => (r, i)).OrderBy(x => Score(x.r)).ThenBy(x => x.i).Select(x => x.r).ToList();
    }
}
