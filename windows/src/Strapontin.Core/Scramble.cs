using System.Text;

namespace Strapontin.Core;

/// Le brouillage léger des clés fournies avec l'app (XOR avec « strapontin », puis base64), le même que
/// scripts/bundle.sh côté Mac : la clé n'apparaît pas telle quelle dans le binaire. Ce n'est pas un chiffrement :
/// une clé fournie avec une app reste récupérable.
public static class Scramble
{
    static readonly byte[] Salt = Encoding.UTF8.GetBytes("strapontin");

    static byte[] Xor(byte[] d)
    {
        var o = new byte[d.Length];
        for (var i = 0; i < d.Length; i++) o[i] = (byte)(d[i] ^ Salt[i % Salt.Length]);
        return o;
    }

    public static string Encode(string key) => Convert.ToBase64String(Xor(Encoding.UTF8.GetBytes(key)));

    public static string? Decode(string s)
    {
        try { return Encoding.UTF8.GetString(Xor(Convert.FromBase64String(s))); }
        catch (FormatException) { return null; }
    }
}
