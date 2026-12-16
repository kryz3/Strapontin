using System.Net;
using System.Net.Http;
using System.Text;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Miroirs inventés : mort (DNS), vieux (404), cf (Cloudflare), ok (résultats), rien (aucun résultat pour la recherche),
/// change (page sans le tableau attendu), api (JSON, POST).
sealed class MirrorsHandler : HttpMessageHandler
{
    public readonly List<(HttpMethod Method, Uri Url, string? Body)> Requests = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!;
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        lock (Requests) Requests.Add((request.Method, url, body));
        if (url.Host == "mort.test") throw new HttpRequestException(HttpRequestError.NameResolutionError, "Name or service not known");
        var code = HttpStatusCode.OK;
        string page;
        switch (url.Host)
        {
            case "vieux.test": code = HttpStatusCode.NotFound; page = "<html><title>404 Not Found</title></html>"; break;
            case "cf.test": code = HttpStatusCode.Forbidden; page = "<html><head><title>Just a moment...</title></head><body>cf-chl-x</body></html>"; break;
            case "rien.test":
                page = url.AbsolutePath.StartsWith("/recherche/") ? "<html><body><p>Aucun résultat</p></body></html>" : SiteIndexerTests.Results; break;
            case "change.test": page = "<html><body><div class=\"nouveau-design\">Film</div></body></html>"; break;
            case "api.test":
                page = url.AbsolutePath == "/api/search"
                    ? """{"torrents":[{"title":"Dune.Part.Two.2024.1080p","hash":"0123456789abcdef0123456789abcdef01234567"}]}"""
                    : """{"torrents":[{"title":"Autre","hash":"1123456789abcdef0123456789abcdef01234567"}]}""";
                break;
            default: page = SiteIndexerTests.Results; break;
        }
        return new HttpResponseMessage(code) { Content = new StringContent(page, Encoding.UTF8, "text/html"), RequestMessage = request };
    }
}

/// Sources « site » : adresses de repli, messages d'erreur clairs, Cloudflare, recherche par POST, page qui ne
/// correspond plus à la définition. Sites inventés (hôtes .test), aucun vrai site. Mêmes cas que sur Mac.
public class SiteSourcesTests
{
    readonly MirrorsHandler mirrors = new();

    static string Yaml(string[] links, string? method = null, bool json = false)
    {
        var l = string.Join("\n", links.Select(x => "  - " + x));
        var m = method == null ? "" : $"\n      method: \"{method}\"";
        if (json)
            return $$$"""
            id: api-exemple
            name: API exemple
            links:
            {{{l}}}
            search:
              paths:
                - path: "{{ if .Keywords }}api/search{{ else }}api/latest{{ end }}"{{{m}}}
                  response:
                    type: json
              inputs:
                query: "{{ .Keywords }}"
              rows:
                selector: torrents
              fields:
                title:
                  selector: title
                infohash:
                  selector: hash
                details:
                  text: /
            """;
        // le fichier source peut être en fins de ligne Windows (\r\n) : on les ramène à \n avant de remplacer
        return SiteIndexerTests.Yaml.Replace("\r\n", "\n").Replace("links:\n  - https://site.test/", "links:\n" + l);
    }

    SiteIndexer Indexer(string[] links, string address = "", string? method = null, bool json = false) =>
        new(new SiteDefinition(Yaml(links, method, json)), address, handler: mirrors);

    [Fact]
    public async Task FallsBackToTheOtherAddressesOfTheDefinition()
    {
        var s = Indexer(["https://mort.test/", "https://ok.test/"]);
        Assert.Equal(3, (await s.Search("dune")).Count);
        Assert.Equal("ok.test", s.ActiveAddress);
        // l'adresse qui marche est essayée en premier ensuite
        mirrors.Requests.Clear();
        await s.Search("dune");
        Assert.Equal("ok.test", mirrors.Requests[0].Url.Host);
    }

    [Fact]
    public async Task ForcedAddressThatFailsIsNamedWithTheOtherAddresses()
    {
        var s = Indexer(["https://cf.test/", "https://mort.test/"], address: "vieux.test");
        var e = await Assert.ThrowsAsync<SiteIndexerException>(() => s.Search("dune"));
        Assert.Contains("L'adresse mise dans les réglages (vieux.test)", e.Message);
        Assert.Contains("404 (page introuvable)", e.Message);
        Assert.Contains("cf.test (Cloudflare)", e.Message);
        Assert.Contains("mort.test (nom de domaine introuvable", e.Message);
        Assert.False(e.IsPermanent);
    }

    [Fact]
    public async Task ForcedAddressAloneSaysToClearIt()
    {
        // même adresse que la définition : pas « forcée »
        var e = await Assert.ThrowsAsync<SiteIndexerException>(() => Indexer(["https://vieux.test/"], address: "vieux.test").Search("x"));
        Assert.Equal(SiteIndexerException.Reason.Http, e.Why);
        Assert.Equal("vieux.test répond 404 (page introuvable).", e.Message);
        var forced = await Assert.ThrowsAsync<SiteIndexerException>(() => Indexer([], address: "vieux.test").Search("x"));
        Assert.Contains("vide le champ « Adresse du site »", forced.Message);
    }

    [Fact]
    public async Task CloudflareIsPermanentAndSaidPlainly()
    {
        var e = await Assert.ThrowsAsync<SiteIndexerException>(() => Indexer(["https://cf.test/"]).Search("x"));
        Assert.Equal(SiteIndexerException.Reason.Challenge, e.Why);
        Assert.True(e.IsPermanent);
        Assert.Contains("protégé par Cloudflare", e.Message);
        Assert.DoesNotContain("pour l'instant", e.Message);
        // tous les miroirs derrière Cloudflare : définitif aussi
        var all = SiteIndexerException.AllAddressesFailed(SiteIndexerException.Challenge("a.test"), null, ["b.test (Cloudflare)"]);
        Assert.True(all.IsPermanent);
    }

    [Fact]
    public async Task RealNetworkCauseIsKept()
    {
        var e = await Assert.ThrowsAsync<SiteIndexerException>(() => Indexer(["https://mort.test/"]).Search("x"));
        Assert.Equal(SiteIndexerException.Reason.Unreachable, e.Why);
        Assert.StartsWith("mort.test ne répond pas : nom de domaine introuvable", e.Message);
        Assert.Equal("pas de réponse à temps", NetworkReason.Describe(new TaskCanceledException()));
        Assert.Contains("TLS", NetworkReason.Describe(new HttpRequestException(HttpRequestError.SecureConnectionError, "x")));
        Assert.Equal("connexion refusée par le serveur", NetworkReason.Describe(new HttpRequestException(HttpRequestError.ConnectionError, "x")));
    }

    [Fact]
    public async Task NothingForThisTitleIsNotAnError()
    {
        // la recherche ne trouve rien, mais la page des derniers ajouts se lit : le site n'a juste rien
        Assert.Empty(await Indexer(["https://rien.test/"]).Search("introuvable"));
    }

    [Fact]
    public async Task PageThatNoLongerMatchesTheDefinitionIsReported()
    {
        var e = await Assert.ThrowsAsync<SiteIndexerException>(() => Indexer(["https://change.test/"]).Search("dune"));
        Assert.Equal(SiteIndexerException.Reason.LayoutChanged, e.Why);
        Assert.Contains("ne correspond plus à la définition", e.Message);
    }

    [Fact]
    public async Task PostSearchSendsTheFormInTheBody()
    {
        var s = Indexer(["https://api.test/"], method: "{{ if .Keywords }}post{{ else }}get{{ end }}", json: true);
        var items = await s.Search("Dune Part Two");
        Assert.Equal(["Dune.Part.Two.2024.1080p"], items.Select(i => i.Title));
        var r = mirrors.Requests[0];
        Assert.Equal(HttpMethod.Post, r.Method);
        Assert.Equal("/api/search", r.Url.AbsolutePath);
        Assert.Equal("", r.Url.Query);
        Assert.Equal("query=Dune%20Part%20Two", r.Body);
        // sans mot-clé : GET des derniers ajouts
        mirrors.Requests.Clear();
        await s.Search("");
        Assert.Equal(HttpMethod.Get, mirrors.Requests[0].Method);
    }

    [Fact]
    public void UnsupportedMethodsAreKnownBeforeAdding()
    {
        Assert.Null(new SiteDefinition(Yaml(["https://api.test/"], "post", true)).UnsupportedReason);
        Assert.Equal("recherche par « PUT », non gérée", new SiteDefinition(Yaml(["https://api.test/"], "put", true)).UnsupportedReason);
        Assert.Equal("demande un compte", new SiteDefinition(SiteIndexerTests.Yaml + "\nlogin:\n  path: login\n").UnsupportedReason);
    }
}

public class XtreamStatusTests
{
    static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    [Fact]
    public void ExpiredAccountIsSaidWithItsDate()
    {
        var s = XtreamAccountStatus.Parse("""{"user_info":{"auth":1,"status":"Expired","exp_date":"1767268800","active_cons":"0","max_connections":"2"}}""");
        Assert.NotNull(s);
        Assert.Equal("Expired", s!.Status);
        Assert.Equal("Abonnement IPTV expiré le 01/01/2026 : renouvelle-le chez ton fournisseur.", s.Problem(zone: Paris));
    }

    [Fact]
    public void OtherStatuses()
    {
        string? St(string status, bool auth = true, DateTimeOffset? exp = null, int? a = 0, int? m = 1) =>
            new XtreamAccountStatus(auth, status, exp, a, m).Problem();
        Assert.Null(St("Active", exp: DateTimeOffset.Now.AddDays(1)));
        Assert.Contains("suspendu", St("Banned"));
        Assert.Contains("désactivé", St("Disabled"));
        Assert.Contains("Identifiants IPTV refusés", St("Active", auth: false));
        Assert.Contains("connexions atteint (1/1)", St("Active", a: 1, m: 1));
        // au rechargement de la playlist, ce lecteur peut être la connexion en cours : on n'en parle pas
        Assert.Null(new XtreamAccountStatus(true, "Active", null, 1, 1).Problem(countConnections: false));
        Assert.StartsWith("Abonnement IPTV expiré le", St("Active", exp: DateTimeOffset.Now.AddDays(-1)));
    }

    [Fact]
    public void AccountFromAStreamAddress()
    {
        var a = XtreamAccount.FromStreamUrl("http://serveur.test:8080/live/identifiant/motdepasse/123.ts");
        Assert.Equal(new XtreamAccount("http://serveur.test:8080", "identifiant", "motdepasse"), a);
        Assert.Equal("u", XtreamAccount.FromStreamUrl("http://serveur.test/series/u/p/9.mkv")?.Username);
        Assert.Null(XtreamAccount.FromStreamUrl("http://serveur.test/chaine.m3u8"));
        Assert.StartsWith("http://serveur.test:8080/player_api.php?", a!.StatusUrl);
    }
}
