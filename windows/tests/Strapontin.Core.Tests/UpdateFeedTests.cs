using System.Security.Cryptography;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

public class UpdateFeedTests
{
    static string Release(string tag, bool draft = false, bool pre = false, bool signed = true) => $$"""
        {"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(pre ? "true" : "false")}},"body":"Notes {{tag}}",
         "assets":[{"name":"Strapontin-Setup-x64.exe","size":1234,"browser_download_url":"https://example.org/{{tag}}/setup.exe"}
                   {{(signed ? $",{{\"name\":\"Strapontin-Setup-x64.exe.sig\",\"browser_download_url\":\"https://example.org/{tag}/setup.sig\"}}" : "")}}]}
        """;

    [Fact]
    public void PicksTheNewestSignedWindowsRelease()
    {
        var json = "[" + string.Join(",", Release("v0.2.0"), Release("win-v1.9.0"), Release("win-v1.10.0"), Release("win-v2.0.0", draft: true),
            Release("win-v3.0.0", pre: true), Release("win-v4.0.0", signed: false)) + "]";
        var r = UpdateFeed.Latest(json);
        Assert.NotNull(r);
        Assert.Equal("1.10.0", r!.Version);
        Assert.Equal("https://example.org/win-v1.10.0/setup.exe", r.InstallerUrl);
        Assert.Equal("https://example.org/win-v1.10.0/setup.sig", r.SignatureUrl);
        Assert.Equal(1234, r.Size);
        Assert.Equal("Notes win-v1.10.0", r.Notes);
    }

    [Fact]
    public void NothingWithoutAWindowsRelease()
    {
        Assert.Null(UpdateFeed.Latest("[" + Release("v1.0.0") + "]"));
        Assert.Null(UpdateFeed.Latest("[]"));
        Assert.Null(UpdateFeed.Latest("{}"));
    }

    [Theory]
    [InlineData("1.10.0", "1.9.9", true)]
    [InlineData("1.2", "1.2.0", false)]
    [InlineData("1.2.1", "1.2", true)]
    [InlineData("2.0.0-beta", "1.9", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0.0", "inconnue", true)]
    [InlineData("n'importe", "1.0.0", false)]
    public void ComparesVersions(string candidate, string current, bool newer) => Assert.Equal(newer, UpdateFeed.IsNewer(candidate, current));

    [Fact]
    public void AcceptsOnlyTheRightSignature()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var data = new byte[4096];
        Random.Shared.NextBytes(data);
        var sig = key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Assert.True(UpdateFeed.Verify(data, sig, pub));

        var tampered = (byte[])data.Clone();
        tampered[100] ^= 1;
        Assert.False(UpdateFeed.Verify(tampered, sig, pub));

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(UpdateFeed.Verify(data, sig, Convert.ToBase64String(other.ExportSubjectPublicKeyInfo())));
        Assert.False(UpdateFeed.Verify(data, sig, "pas une clé"));
        Assert.False(UpdateFeed.Verify(data, [1, 2, 3], pub));
    }

    [Fact]
    public void RefusesAKeyOfAnotherSize()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var data = new byte[] { 1, 2, 3 };
        var sig = key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Assert.False(UpdateFeed.Verify(data, sig, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
    }
}
