import Network
import XCTest
@testable import StrapontinCore

/// Télécommande Samsung contre un faux serveur WebSocket local (le protocole de samsungtvws) — pas une vraie télé.
final class SamsungRemoteTests: XCTestCase {
    final class FakeWS: @unchecked Sendable {
        let listener: NWListener
        var received: [String] = []
        var path: String?
        let lock = NSLock()
        init(reply: String) throws {
            let ws = NWProtocolWebSocket.Options()
            ws.autoReplyPing = true
            let p = NWParameters.tcp
            p.defaultProtocolStack.applicationProtocols.insert(ws, at: 0)
            listener = try NWListener(using: p, on: .any)
            listener.newConnectionHandler = { [weak self] c in
                c.start(queue: .global())
                let meta = NWProtocolWebSocket.Metadata(opcode: .text)
                let ctx = NWConnection.ContentContext(identifier: "r", metadata: [meta])
                c.send(content: Data(reply.utf8), contentContext: ctx, completion: .contentProcessed { _ in })
                self?.read(c)
            }
            let ready = DispatchSemaphore(value: 0)
            listener.stateUpdateHandler = { if case .ready = $0 { ready.signal() } }
            listener.start(queue: .global())
            _ = ready.wait(timeout: .now() + 3)
        }
        func read(_ c: NWConnection) {
            c.receiveMessage { [weak self] d, _, _, e in
                guard let self, e == nil else { return }
                if let d { self.lock.lock(); self.received.append(String(decoding: d, as: UTF8.self)); self.lock.unlock() }
                self.read(c)
            }
        }
        var port: Int { Int(listener.port!.rawValue) }
        var messages: [String] { lock.lock(); defer { lock.unlock() }; return received }
    }

    func testFirstConnectionKeepsTheTokenAndSendsKeys() async throws {
        let ws = try FakeWS(reply: #"{"event":"ms.channel.connect","data":{"id":"x","token":"12345678"}}"#)
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("samsung-\(UUID().uuidString)-token")
        let r = SamsungRemote(host: "127.0.0.1", port: ws.port, tokenFile: file)
        XCTAssertTrue(r.url.absoluteString.hasPrefix("ws://127.0.0.1:\(ws.port)/api/v2/channels/samsung.remote.control?name=U3RyYXBvbnRpbg"))
        r.connect()
        for _ in 0..<50 where r.state != .connected { try await Task.sleep(nanoseconds: 50_000_000) }
        XCTAssertEqual(r.state, .connected)
        XCTAssertEqual(r.token, "12345678")
        let perms = try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber
        XCTAssertEqual(perms?.intValue, 0o600)
        try await r.press(.volumeUp)
        for _ in 0..<50 where ws.messages.isEmpty { try await Task.sleep(nanoseconds: 50_000_000) }
        let msg = try XCTUnwrap(ws.messages.first)
        let j = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(msg.utf8)) as? [String: Any])
        XCTAssertEqual(j["method"] as? String, "ms.remote.control")
        XCTAssertEqual((j["params"] as? [String: Any])?["DataOfCmd"] as? String, "KEY_VOLUP")
        r.disconnect()
    }

    func testRefusalIsSaid() async throws {
        let ws = try FakeWS(reply: #"{"event":"ms.channel.unauthorized"}"#)
        let r = SamsungRemote(host: "127.0.0.1", port: ws.port, tokenFile: nil)
        r.connect()
        for _ in 0..<50 where r.state != .denied { try await Task.sleep(nanoseconds: 50_000_000) }
        XCTAssertEqual(r.state, .denied)
        XCTAssertTrue(CastError.authorizationDenied("[TV] Salon").localizedDescription.contains("Gestionnaire d'appareils externes"))
    }

    func testWakeOnLANPacket() {
        let p = WakeOnLAN.packet(mac: "AA:BB:CC:DD:EE:FF")
        XCTAssertEqual(p?.count, 102)
        XCTAssertEqual(p?.prefix(6), Data(repeating: 0xFF, count: 6))
        XCTAssertEqual(p?[6...11].map { $0 }, [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF])
        XCTAssertNil(WakeOnLAN.packet(mac: "pas une adresse"))
    }
}
