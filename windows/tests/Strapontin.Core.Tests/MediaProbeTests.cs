using System.Text;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Mêmes fichiers fabriqués que les tests Mac.
public class MediaProbeTests
{
    /// Élément EBML : identifiant + taille sur 1 octet (ou 8 si `long`) + contenu.
    static byte[] El(byte[] id, byte[] body) => [.. id, (byte)(0x80 | body.Length), .. body];

    static byte[] ElLong(byte[] id, byte[] body)
    {
        var size = new byte[8];
        size[0] = 0x01;
        var n = body.Length;
        for (var i = 7; i > 0; i--) { size[i] = (byte)(n & 0xFF); n >>= 8; }
        return [.. id, .. size, .. body];
    }

    static byte[] Track(byte type, string? lang, string? name = null)
    {
        var b = El([0x83], [type]);
        if (lang != null) b = [.. b, .. El([0x22, 0xB5, 0x9C], Encoding.UTF8.GetBytes(lang))];
        if (name != null) b = [.. b, .. El([0x53, 0x6E], Encoding.UTF8.GetBytes(name))];
        return El([0xAE], b);
    }

    static byte[] Mkv(params byte[][] tracks)
    {
        var header = El([0x1A, 0x45, 0xDF, 0xA3], El([0x42, 0x82], Encoding.ASCII.GetBytes("matroska")));
        var info = El([0x15, 0x49, 0xA9, 0x66], [0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40]);
        var tr = ElLong([0x16, 0x54, 0xAE, 0x6B], [.. tracks.SelectMany(x => x)]);
        var cluster = ElLong([0x1F, 0x43, 0xB6, 0x75], new byte[64]);
        // segment de taille inconnue, comme beaucoup d'encodeurs
        return [.. header, 0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, .. info, .. tr, .. cluster];
    }

    [Fact]
    public void MatroskaTracks()
    {
        var d = Mkv(Track(1, null), Track(2, "fre", "VFF"), Track(2, null), Track(17, "fre", "Français forcés"), Track(17, "eng"));
        var m = Assert.IsType<MediaProbe.Outcome.Tracks>(MediaProbe.Read(d)).Value;
        Assert.Equal(["fre", "eng"], m.Audio.Select(t => t.Language));   // sans langue : anglais, par défaut en Matroska
        Assert.Equal([true, false], m.Subtitles.Select(t => t.Forced));
        Assert.Equal("Son : français, anglais · Sous-titres : français (forcés), anglais", m.Summary);
        Assert.True(m.Has("fr").Audio);
        Assert.False(m.Has("fr").Subtitles);   // forcés seulement
    }

    [Fact]
    public void EnglishOnly()
    {
        var m = Assert.IsType<MediaProbe.Outcome.Tracks>(MediaProbe.Read(Mkv(Track(1, null), Track(2, "eng")))).Value;
        Assert.Equal("Son : anglais · Sous-titres : aucun", m.Summary);
        Assert.False(m.Has("fre").Audio || m.Has("fre").Subtitles);
    }

    [Fact]
    public void TruncatedNeedsMore()
    {
        var full = Mkv(Track(2, "eng"));
        Assert.IsType<MediaProbe.Outcome.NeedMore>(MediaProbe.Read(full[..40]));
        Assert.IsType<MediaProbe.Outcome.NeedMore>(MediaProbe.Read(new byte[4096]));   // fichier pas encore écrit
        Assert.IsType<MediaProbe.Outcome.Unsupported>(MediaProbe.Read(Encoding.UTF8.GetBytes("hello world, not a video")));
    }

    [Fact]
    public void HasStartUsesPieces()
    {
        // 2 fichiers de 300 octets, morceaux de 100 : le 2e commence au morceau 3
        var c = new TorrentContent([new("a/Notes.txt", 300, 300), new("a/S01E01.mkv", 300, 100)], [0b1111_0000], 100, "/x", true, 0.6);
        Assert.Equal(1, c.FirstVideo);
        Assert.True(c.HasStart(1, 100));
        Assert.False(c.HasStart(1, 150));
    }
}
