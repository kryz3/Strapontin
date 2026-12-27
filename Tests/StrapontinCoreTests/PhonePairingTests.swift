import XCTest
@testable import StrapontinCore

final class PhonePairingTests: XCTestCase {
    private func tempStore() -> URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("iphones-\(UUID().uuidString).json")
    }

    func testCodeServesOnceThenTokenIsRecognized() throws {
        let p = PhonePairing(storeURL: nil)
        let c = p.currentCode()
        guard case .success(let token) = p.redeem(c.value, name: "iPhone") else { return XCTFail("le code devait marcher") }
        XCTAssertEqual(p.redeem(c.value, name: "iPhone"), .failure(.alreadyUsed))
        XCTAssertEqual(p.phone(forToken: token)?.name, "iPhone")
        XCTAssertNil(p.phone(forToken: "faux"))
        XCTAssertNotEqual(p.currentCode().value, c.value, "un nouveau code après usage")
    }

    func testExpiredAndUnknownCodes() {
        let p = PhonePairing(storeURL: nil)
        let now = Date()
        let c = p.currentCode(now: now)
        XCTAssertEqual(p.redeem("autre", name: "x", now: now), .failure(.unknown))
        XCTAssertEqual(p.redeem(c.value, name: "x", now: now.addingTimeInterval(PhonePairing.codeLifetime + 1)), .failure(.expired))
    }

    func testPhonesSurviveRestartAndRemoval() throws {
        let url = tempStore()
        defer { try? FileManager.default.removeItem(at: url) }
        let p = PhonePairing(storeURL: url)
        guard case .success(let token) = p.redeem(p.currentCode().value, name: "iPhone") else { return XCTFail() }
        let again = PhonePairing(storeURL: url)
        let phone = try XCTUnwrap(again.phone(forToken: token))
        XCTAssertFalse(try String(contentsOf: url).contains(token), "le jeton lui-même n'est jamais écrit")
        again.remove(id: phone.id)
        XCTAssertNil(PhonePairing(storeURL: url).phone(forToken: token))
    }

    func testCookieHeaders() {
        let set = PhonePairing.setCookieHeader(token: "abc")
        XCTAssertTrue(set.hasPrefix("\(PhonePairing.cookieName)=abc;"))
        XCTAssertFalse(set.contains("Secure"), "en http local, un cookie Secure ne reviendrait jamais")
        XCTAssertEqual(PhonePairing.token(fromCookieHeader: "a=1; \(PhonePairing.cookieName)=xyz; b=2"), "xyz")
        XCTAssertNil(PhonePairing.token(fromCookieHeader: "a=1"))
    }

    func testRequestParsing() throws {
        let r = try XCTUnwrap(PhoneServer.parse(head: "GET /pair?c=ab_c-1 HTTP/1.1\r\nHost: mac.local:47600\r\nCookie: x=1", remoteHost: "192.168.0.20"))
        XCTAssertEqual(r.path, "/pair")
        XCTAssertEqual(r.query["c"], "ab_c-1")
        XCTAssertEqual(r.header("Host"), "mac.local:47600")
    }

    func testSiteRefusesUnpairedAndServesPaired() throws {
        let pairing = PhonePairing(storeURL: nil)
        let site = PhoneSite(pairing: pairing, essaiMedia: nil, icon: nil, macName: "Mac")
        func get(_ path: String, cookie: String? = nil) -> PhoneServer.Response {
            var head = "GET \(path) HTTP/1.1\r\nUser-Agent: Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)"
            if let cookie { head += "\r\nCookie: \(cookie)" }
            return site.handle(PhoneServer.parse(head: head, remoteHost: "192.168.0.20")!)
        }
        guard case .data(_, _, let body, _) = get("/app") else { return XCTFail() }
        XCTAssertTrue(String(decoding: body, as: UTF8.self).contains("pas relié"))
        guard case .redirect(let loc, let headers) = get("/pair?c=\(pairing.currentCode().value)") else { return XCTFail("appairage") }
        XCTAssertEqual(loc, "/bienvenue")
        let cookie = try XCTUnwrap(headers["Set-Cookie"]?.split(separator: ";").first.map(String.init))
        guard case .data(_, _, let body2, _) = get("/app", cookie: cookie) else { return XCTFail() }
        XCTAssertTrue(String(decoding: body2, as: UTF8.self).contains("essai"))
        guard case .data(let status, _, _, _) = get("/pair?c=deja") else { return XCTFail() }
        XCTAssertEqual(status, 403)
    }
}

final class PhonePairingAttemptsTests: XCTestCase {
    func testSixDigitCodeTypedWithSpace() {
        let p = PhonePairing(storeURL: nil)
        let c = p.currentCode().value
        XCTAssertEqual(c.count, 6)
        XCTAssertTrue(c.allSatisfy(\.isNumber))
        if case .failure(let f) = p.redeem(String(c.prefix(3)) + " " + String(c.dropFirst(3)), name: "x") {
            XCTFail("code tapé avec une espace refusé : \(f)")
        }
    }

    func testWrongAttemptsThrowTheCodeAway() {
        let p = PhonePairing(storeURL: nil)
        let c = p.currentCode().value
        let wrong = c == "000000" ? "111111" : "000000"
        for _ in 0..<PhonePairing.maxWrongAttempts { _ = p.redeem(wrong, name: "x") }
        XCTAssertEqual(p.redeem(c, name: "x"), .failure(.unknown), "après 5 codes faux, l'ancien code ne vaut plus rien")
    }
}

final class WebAppSiteTests: XCTestCase {
    func testWebVTTFromCues() {
        let vtt = WebVTT.write([SubtitleCue(start: 1, end: 3723.5, text: "Bonjour\n\nà toi --> là")])
        XCTAssertEqual(vtt, "WEBVTT\n\n00:00:01.000 --> 01:02:03.500\nBonjour\nà toi -> là\n\n")
    }

    func testAPIOnlyForPairedDevicesAndCommandsNeedHeader() throws {
        let pairing = PhonePairing(storeURL: nil)
        let site = PhoneSite(pairing: pairing, essaiMedia: nil, icon: nil, macName: "Mac")
        site.api = { _ in .json("{\"ok\":true}") }
        func get(_ path: String, _ extra: String = "") -> PhoneServer.Response {
            site.handle(PhoneServer.parse(head: "GET \(path) HTTP/1.1\r\nUser-Agent: x" + extra, remoteHost: "192.168.0.20")!)
        }
        guard case .data(let s1, _, _, _) = get("/api/home") else { return XCTFail() }
        XCTAssertEqual(s1, 401)
        guard case .success(let token) = pairing.redeem(pairing.currentCode().value, name: "x") else { return XCTFail() }
        let cookie = "\r\nCookie: \(PhonePairing.cookieName)=\(token)"
        guard case .data(let s2, _, _, _) = get("/api/home", cookie) else { return XCTFail() }
        XCTAssertEqual(s2, 200)
        guard case .data(let s3, _, _, _) = get("/api/mac?do=pause", cookie) else { return XCTFail() }
        XCTAssertEqual(s3, 403, "une commande sans l'en-tête de l'app est refusée")
        guard case .data(let s4, _, _, _) = get("/api/mac?do=pause", cookie + "\r\nX-Strapontin: 1") else { return XCTFail() }
        XCTAssertEqual(s4, 200)
    }
}
