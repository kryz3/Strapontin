using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Strapontin.Core;

/// Une version Windows publiée : le tag GitHub (« win-v1.2.0 »), ses notes, l'installateur et sa signature.
public sealed record UpdateRelease(string Version, string Tag, string Notes, string InstallerUrl, string SignatureUrl, long Size);

/// Mises à jour de la version Windows : les releases GitHub du dépôt, taguées « win-v… », portent l'installateur et
/// sa signature (ECDSA P-256 sur SHA-256, format DER, celle que produit `openssl dgst -sha256 -sign`). L'app
/// n'installe jamais un fichier dont la signature ne correspond pas à la clé publique compilée dedans.
/// (.NET n'a pas d'Ed25519 intégré ; ECDSA P-256 l'est, sans bibliothèque à ajouter.)
public static class UpdateFeed
{
    public const string TagPrefix = "win-v";
    public const string InstallerName = "Strapontin-Setup-x64.exe";
    public const string SignatureName = InstallerName + ".sig";

    /// La plus récente version publiée (ni brouillon ni préversion) qui a un installateur signé ; null sinon.
    /// `json` : la réponse de `GET /repos/{dépôt}/releases`.
    public static UpdateRelease? Latest(string json)
    {
        if (JsonNode.Parse(json) is not JsonArray list) return null;
        UpdateRelease? best = null;
        foreach (var r in list.OfType<JsonObject>())
        {
            if (r["draft"]?.GetValue<bool>() == true || r["prerelease"]?.GetValue<bool>() == true) continue;
            var tag = r["tag_name"]?.GetValue<string>() ?? "";
            if (!tag.StartsWith(TagPrefix, StringComparison.Ordinal) || Parse(tag[TagPrefix.Length..]) == null) continue;
            string? installer = null, signature = null;
            long size = 0;
            foreach (var a in (r["assets"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var name = a["name"]?.GetValue<string>();
                var url = a["browser_download_url"]?.GetValue<string>();
                if (name == InstallerName) { installer = url; size = a["size"]?.GetValue<long>() ?? 0; }
                else if (name == SignatureName) signature = url;
            }
            if (installer == null || signature == null) continue;
            var version = tag[TagPrefix.Length..];
            if (best == null || Compare(version, best.Version) > 0)
                best = new UpdateRelease(version, tag, r["body"]?.GetValue<string>() ?? "", installer, signature, size);
        }
        return best;
    }

    /// « 1.2.10 » → [1, 2, 10] ; ce qui suit un « - » ou un « + » est ignoré. null si ce n'est pas un numéro.
    static int[]? Parse(string v)
    {
        var core = v.Split('-', '+')[0];
        var parts = core.Split('.');
        if (parts.Length == 0 || parts.Length > 4) return null;
        var n = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++) if (!int.TryParse(parts[i], out n[i]) || n[i] < 0) return null;
        return n;
    }

    /// Compare deux numéros de version (1.10 > 1.9) ; un numéro illisible compte comme le plus ancien.
    public static int Compare(string a, string b)
    {
        var x = Parse(a);
        var y = Parse(b);
        if (x == null || y == null) return (x == null ? 0 : 1) - (y == null ? 0 : 1);
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    public static bool IsNewer(string candidate, string current) => Compare(candidate, current) > 0;

    /// La signature de `data` est-elle bien celle de la clé publique (SubjectPublicKeyInfo en base64) ?
    public static bool Verify(byte[] data, byte[] signature, string publicKeyBase64)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64.Trim()), out _);
            if (key.KeySize != 256) return false;
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return false; }
    }
}
