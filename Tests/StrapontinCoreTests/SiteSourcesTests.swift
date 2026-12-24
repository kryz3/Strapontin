import XCTest
@testable import StrapontinCore

/// Sources « site » : adresses de repli, messages d'erreur clairs, Cloudflare, recherche par POST, page qui ne
/// correspond plus à la définition. Sites inventés (hôtes .test), aucun vrai site.
final class SiteSourcesTests: XCTestCase {
    static func yaml(links: [String], method: String? = nil, json: Bool = false) -> String {
        let l = links.map { "  - \($0)" }.joined(separator: "\n")
        let m = method.map { "\n      method: \"\($0)\"" } ?? ""
        if json {
            return """
            id: api-exemple
            name: API exemple
            links:
            \(l)
            search:
              paths:
                - path: "{{ if .Keywords }}api/search{{ else }}api/latest{{ end }}"\(m)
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
            """
        }
        return SiteIndexerTests.yaml.replacingOccurrences(of: "links:\n  - https://site.test/", with: "links:\n" + l)
    }

    func indexer(_ links: [String], address: String = "", method: String? = nil, json: Bool = false) throws -> SiteIndexer {
        SiteIndexer(definition: try SiteDefinition(yaml: Self.yaml(links: links, method: method, json: json)), address: address,
                    protocolClasses: [StubMirrors.self])
    }

    override func setUp() { StubMirrors.requests = [] }

    func testFallsBackToTheOtherAddressesOfTheDefinition() async throws {
        let s = try indexer(["https://mort.test/", "https://ok.test/"])
        let items = try await s.search("dune", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(items.count, 3)
        let active = await s.activeAddress
        XCTAssertEqual(active, "ok.test")
        // l'adresse qui marche est essayée en premier ensuite
        StubMirrors.requests = []
        _ = try await s.search("dune", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(StubMirrors.requests.first?.url?.host, "ok.test")
    }

    func testForcedAddressThatFailsIsNamedWithTheOtherAddresses() async throws {
        let s = try indexer(["https://cf.test/", "https://mort.test/"], address: "vieux.test")
        do {
            _ = try await s.search("dune", categories: [], limit: 100, offset: 0)
            XCTFail("aurait dû échouer")
        } catch let e as SiteIndexerError {
            let m = e.localizedDescription
            XCTAssertTrue(m.contains("L'adresse mise dans les réglages (vieux.test)"), m)
            XCTAssertTrue(m.contains("404 (page introuvable)"), m)
            XCTAssertTrue(m.contains("cf.test (Cloudflare)"), m)
            XCTAssertTrue(m.contains("mort.test (nom de domaine introuvable"), m)
            XCTAssertFalse(e.isPermanent)
        }
    }

    func testForcedAddressAloneSaysToClearIt() async throws {
        let s = try indexer(["https://vieux.test/"], address: "vieux.test")
        // même adresse que la définition : pas « forcée »
        do { _ = try await s.search("x", categories: [], limit: 1, offset: 0); XCTFail() } catch let e as SiteIndexerError {
            XCTAssertEqual(e, .http(404, host: "vieux.test"))
        }
        let forced = try indexer([], address: "vieux.test")
        do { _ = try await forced.search("x", categories: [], limit: 1, offset: 0); XCTFail() } catch let e as SiteIndexerError {
            XCTAssertTrue(e.localizedDescription.contains("vide le champ « Adresse du site »"), e.localizedDescription)
        }
    }

    func testCloudflareIsPermanentAndSaidPlainly() async throws {
        let s = try indexer(["https://cf.test/"])
        do { _ = try await s.search("x", categories: [], limit: 1, offset: 0); XCTFail() } catch let e as SiteIndexerError {
            XCTAssertEqual(e, .challenge("cf.test"))
            XCTAssertTrue(e.isPermanent)
            XCTAssertTrue(e.localizedDescription.contains("protégé par Cloudflare"))
            XCTAssertFalse(e.localizedDescription.contains("pour l'instant"))
        }
        // tous les miroirs derrière Cloudflare : définitif aussi
        let all = SiteIndexerError.allAddressesFailed(first: .challenge("a.test"), forced: nil, others: ["b.test (Cloudflare)"])
        XCTAssertTrue(all.isPermanent)
    }

    func testRealNetworkCauseIsKept() async throws {
        let s = try indexer(["https://mort.test/"])
        do { _ = try await s.search("x", categories: [], limit: 1, offset: 0); XCTFail() } catch let e as SiteIndexerError {
            guard case .unreachable(let h, let reason) = e else { return XCTFail("\(e)") }
            XCTAssertEqual(h, "mort.test")
            XCTAssertTrue(reason.hasPrefix("nom de domaine introuvable"))
        }
        XCTAssertEqual(NetworkReason.describe(URLError(.timedOut)), "pas de réponse à temps")
        XCTAssertTrue(NetworkReason.describe(URLError(.secureConnectionFailed)).contains("TLS"))
        XCTAssertEqual(NetworkReason.describe(URLError(.cannotConnectToHost)), "connexion refusée par le serveur")
    }

    func testNothingForThisTitleIsNotAnError() async throws {
        // la recherche ne trouve rien, mais la page des derniers ajouts se lit : le site n'a juste rien
        let s = try indexer(["https://rien.test/"])
        let items = try await s.search("introuvable", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(items, [])
    }

    func testPageThatNoLongerMatchesTheDefinitionIsReported() async throws {
        let s = try indexer(["https://change.test/"])
        do { _ = try await s.search("dune", categories: [], limit: 1, offset: 0); XCTFail() } catch let e as SiteIndexerError {
            XCTAssertEqual(e, .layoutChanged("change.test"))
            XCTAssertTrue(e.localizedDescription.contains("ne correspond plus à la définition"))
        }
    }

    func testPostSearchSendsTheFormInTheBody() async throws {
        let s = try indexer(["https://api.test/"], method: "{{ if .Keywords }}post{{ else }}get{{ end }}", json: true)
        let items = try await s.search("Dune Part Two", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(items.map(\.title), ["Dune.Part.Two.2024.1080p"])
        let r = try XCTUnwrap(StubMirrors.requests.first)
        XCTAssertEqual(r.httpMethod, "POST")
        XCTAssertEqual(r.url?.path, "/api/search")
        XCTAssertNil(r.url?.query)
        XCTAssertEqual(StubMirrors.bodies.first, "query=Dune%20Part%20Two")
        // sans mot-clé : GET des derniers ajouts
        StubMirrors.requests = []
        _ = try await s.search("", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(StubMirrors.requests.first?.httpMethod, "GET")
    }

    func testUnsupportedMethodsAreKnownBeforeAdding() throws {
        let post = try SiteDefinition(yaml: Self.yaml(links: ["https://api.test/"], method: "post", json: true))
        XCTAssertNil(post.unsupportedReason)
        let put = try SiteDefinition(yaml: Self.yaml(links: ["https://api.test/"], method: "put", json: true))
        XCTAssertEqual(put.unsupportedReason, "recherche par « PUT », non gérée")
        let login = try SiteDefinition(yaml: SiteIndexerTests.yaml + "\nlogin:\n  path: login\n")
        XCTAssertEqual(login.unsupportedReason, "demande un compte")
    }
}

/// Miroirs inventés : mort (DNS), vieux (404), cf (Cloudflare), ok (résultats), rien (aucun résultat pour la recherche),
/// change (page sans le tableau attendu), api (JSON, POST).
/// Un passe-Cloudflare factice : renvoie la page de résultats, ou demande la case « Je suis humain ».
struct StubSolver: ChallengeSolver {
    var human = false
    func fetch(_ url: URL, form: Data?) async throws -> (data: Data, status: Int) {
        if human { throw NeedsHuman(host: url.host ?? "") }
        return (Data(SiteIndexerTests.results.utf8), 200)
    }
}

final class CloudflarePassTests: XCTestCase {
    override func tearDown() { SiteAccess.solver = nil }

    func indexer(_ link: String) throws -> SiteIndexer {
        SiteIndexer(definition: try SiteDefinition(yaml: SiteSourcesTests.yaml(links: [link])), address: "",
                    protocolClasses: [StubMirrors.self])
    }

    func testAPIThatBlocksAFakeSafariIsReadWithAPlainClient() async throws {
        let items = try await indexer("https://fauxsafari.test/").search("dune", categories: [], limit: 100, offset: 0)
        XCTAssertFalse(items.isEmpty)
        // retenu : la recherche suivante part d'emblée avec l'identité neutre
        StubMirrors.requests = []
        _ = try await indexer("https://fauxsafari.test/").search("dune", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(StubMirrors.requests.first?.value(forHTTPHeaderField: "User-Agent"), SiteAccess.plainAgent)
    }

    func testCloudflareSiteIsReadThroughTheBuiltInBrowser() async throws {
        SiteAccess.solver = StubSolver()
        let items = try await indexer("https://cf.test/").search("dune", categories: [], limit: 100, offset: 0)
        XCTAssertFalse(items.isEmpty)
        XCTAssertTrue(SiteAccess.solved.contains("cf.test"))
    }

    func testCheckboxIsAskedNotHidden() async throws {
        SiteAccess.solver = StubSolver(human: true)
        do {
            _ = try await indexer("https://cfcase.cf.test/").search("dune", categories: [], limit: 100, offset: 0)
            XCTFail("aurait dû demander la case")
        } catch let e as SiteIndexerError {
            XCTAssertEqual(e, .needsHuman("cfcase.cf.test"))
            XCTAssertFalse(e.isPermanent)
            XCTAssertTrue(e.localizedDescription.contains("ouvre la vérification"), e.localizedDescription)
        }
    }
}

final class StubMirrors: URLProtocol {
    nonisolated(unsafe) static var requests: [URLRequest] = []
    nonisolated(unsafe) static var bodies: [String] = []

    override class func canInit(with request: URLRequest) -> Bool { request.url?.host?.hasSuffix(".test") == true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        let url = request.url!
        Self.requests.append(request)
        if let stream = request.httpBodyStream {
            stream.open()
            var data = Data(), buf = [UInt8](repeating: 0, count: 4096)
            while stream.hasBytesAvailable { let n = stream.read(&buf, maxLength: buf.count); if n <= 0 { break }; data.append(buf, count: n) }
            stream.close()
            Self.bodies.append(String(decoding: data, as: UTF8.self))
        } else if let b = request.httpBody {
            Self.bodies.append(String(decoding: b, as: UTF8.self))
        }
        let host = url.host ?? ""
        if host == "mort.test" { client?.urlProtocol(self, didFailWithError: URLError(.cannotFindHost)); return }
        var code = 200
        let body: String
        switch host {
        case "vieux.test": code = 404; body = "<html><title>404 Not Found</title></html>"
        case "cf.test", "cfcase.cf.test": code = 403; body = "<html><head><title>Just a moment...</title></head><body>cf-chl-x</body></html>"
        // bloque un « faux Safari », laisse passer un client déclaré (comme bien des API derrière Cloudflare)
        case "fauxsafari.test":
            if (request.value(forHTTPHeaderField: "User-Agent") ?? "").contains("Safari") {
                code = 403; body = "<html><head><title>Just a moment...</title></head><body>cf-chl-x</body></html>"
            } else { body = SiteIndexerTests.results }
        case "rien.test":
            body = url.path.hasPrefix("/recherche/") ? "<html><body><p>Aucun résultat</p></body></html>" : SiteIndexerTests.results
        case "change.test": body = "<html><body><div class=\"nouveau-design\">Film</div></body></html>"
        case "api.test":
            body = url.path == "/api/search"
                ? #"{"torrents":[{"title":"Dune.Part.Two.2024.1080p","hash":"0123456789abcdef0123456789abcdef01234567"}]}"#
                : #"{"torrents":[{"title":"Autre","hash":"1123456789abcdef0123456789abcdef01234567"}]}"#
        default: body = SiteIndexerTests.results
        }
        let resp = HTTPURLResponse(url: url, statusCode: code, httpVersion: nil, headerFields: ["Content-Type": "text/html"])!
        client?.urlProtocol(self, didReceive: resp, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }
}

final class XtreamStatusTests: XCTestCase {
    func testExpiredAccountIsSaidWithItsDate() throws {
        let json = #"{"user_info":{"auth":1,"status":"Expired","exp_date":"1767268800","active_cons":"0","max_connections":"2"}}"#
        let s = try XCTUnwrap(XtreamAccountStatus.parse(Data(json.utf8)))
        XCTAssertEqual(s.status, "Expired")
        XCTAssertEqual(s.problem(timeZone: TimeZone(identifier: "Europe/Paris")!),
                       "Abonnement IPTV expiré le 01/01/2026 : renouvelle-le chez ton fournisseur.")
    }

    func testOtherStatuses() {
        func st(_ status: String, auth: Bool = true, exp: Date? = nil, a: Int? = 0, m: Int? = 1) -> String? {
            XtreamAccountStatus(authenticated: auth, status: status, expires: exp, activeConnections: a, maxConnections: m).problem()
        }
        XCTAssertNil(st("Active", exp: Date().addingTimeInterval(86400)))
        XCTAssertTrue(st("Banned")!.contains("suspendu"))
        XCTAssertTrue(st("Disabled")!.contains("désactivé"))
        XCTAssertTrue(st("Active", auth: false)!.contains("Identifiants IPTV refusés"))
        XCTAssertTrue(st("Active", a: 1, m: 1)!.contains("connexions atteint (1/1)"))
        // au rechargement de la playlist, ce lecteur peut être la connexion en cours : on n'en parle pas
        XCTAssertNil(XtreamAccountStatus(authenticated: true, status: "Active", expires: nil, activeConnections: 1,
                                         maxConnections: 1).problem(countConnections: false))
        XCTAssertTrue(st("Active", exp: Date().addingTimeInterval(-86400))!.hasPrefix("Abonnement IPTV expiré le"))
    }

    func testAccountFromAStreamAddress() {
        let a = XtreamAccount.from(streamURL: "http://serveur.test:8080/live/identifiant/motdepasse/123.ts")
        XCTAssertEqual(a, XtreamAccount(base: "http://serveur.test:8080", username: "identifiant", password: "motdepasse"))
        XCTAssertEqual(XtreamAccount.from(streamURL: "http://serveur.test/series/u/p/9.mkv")?.username, "u")
        XCTAssertNil(XtreamAccount.from(streamURL: "http://serveur.test/chaine.m3u8"))
        XCTAssertEqual(a?.statusURL?.path, "/player_api.php")
    }
}
