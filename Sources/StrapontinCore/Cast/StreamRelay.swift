import Foundation

/// Recopie un flux IPTV vers la télé, bloc par bloc : la télé ne voit ni l'adresse ni les identifiants, et une seule
/// connexion est ouverte chez le fournisseur. En direct, une coupure du fournisseur est reprise sans que la télé raccroche.
public enum StreamRelay {
    public struct Failure: LocalizedError {
        public let message: String
        public var errorDescription: String? { message }
    }

    /// Recopie `url` dans `sink` jusqu'à la fin (VOD), l'annulation, ou le raccrochage de la télé.
    public static func run(_ url: URL, headers: [String: String], live: Bool, into sink: StreamSink,
                           session: URLSession = .shared) async throws {
        var retries = 0
        var sent = 0
        while !Task.isCancelled {
            do {
                let n = try await once(url, headers: headers, into: sink)
                sent += n
                if !live { return }
                // le direct s'est arrêté côté fournisseur : on reprend
                retries = n > 0 ? 0 : retries + 1
            } catch is CancellationError {
                return
            } catch let e as SinkGone {
                _ = e
                return   // la télé a raccroché : rien d'autre à faire
            } catch {
                retries += 1
                if !live || retries > 6 {
                    throw Failure(message: (error as? Failure)?.message ?? NetworkReason.describe(error))
                }
            }
            if retries > 6 { throw Failure(message: "le fournisseur ne renvoie plus rien") }
            try await Task.sleep(nanoseconds: UInt64(min(4, 0.5 * Double(retries + 1)) * 1_000_000_000))
        }
    }

    struct SinkGone: Error {}

    /// Une connexion : renvoie le nombre d'octets recopiés.
    static func once(_ url: URL, headers: [String: String], into sink: StreamSink) async throws -> Int {
        var req = URLRequest(url: url, timeoutInterval: 15)
        for (k, v) in headers { req.setValue(v, forHTTPHeaderField: k) }
        let stream = ByteStream(req)
        defer { stream.cancel() }
        var total = 0
        for try await chunk in stream.chunks {
            do { try await sink.write(chunk) } catch { throw SinkGone() }
            stream.consumed()
            total += chunk.count
        }
        if let code = stream.status, code >= 400 {
            throw Failure(message: "le fournisseur répond \(code) (\(NetworkReason.http(code)))")
        }
        return total
    }
}

/// Une requête HTTP lue au fil de l'eau (blocs de taille libre), avec son code de réponse.
final class ByteStream: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    let chunks: AsyncThrowingStream<Data, Error>
    private let continuation: AsyncThrowingStream<Data, Error>.Continuation
    private var session: URLSession!
    private var task: URLSessionDataTask?
    private(set) var status: Int?
    private let lock = NSLock()
    private var pending = 0
    private var paused = false

    func consumed() {
        lock.lock()
        pending -= 1
        let resume = paused && pending < 16
        if resume { paused = false }
        lock.unlock()
        if resume { task?.resume() }
    }

    init(_ req: URLRequest) {
        var k: AsyncThrowingStream<Data, Error>.Continuation!
        // aucun bloc perdu (un flux TS abîmé fige l'image) : le téléchargement est mis en pause quand la télé lit moins
        // vite que le fournisseur n'envoie, et repris quand elle a rattrapé
        chunks = AsyncThrowingStream(bufferingPolicy: .unbounded) { k = $0 }
        continuation = k
        super.init()
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 15
        cfg.timeoutIntervalForResource = 7 * 24 * 3600
        session = URLSession(configuration: cfg, delegate: self, delegateQueue: nil)
        task = session.dataTask(with: req)
        task?.resume()
    }

    func cancel() { task?.cancel(); session.invalidateAndCancel() }

    func urlSession(_ s: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        status = (response as? HTTPURLResponse)?.statusCode
        if let st = status, st >= 400 { completionHandler(.cancel); continuation.finish(); return }
        completionHandler(.allow)
    }

    func urlSession(_ s: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        lock.lock()
        pending += 1
        let pause = !paused && pending > 128
        if pause { paused = true }
        lock.unlock()
        if pause { dataTask.suspend() }
        continuation.yield(data)
    }

    func urlSession(_ s: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        if let error, (error as? URLError)?.code != .cancelled { continuation.finish(throwing: error) } else { continuation.finish() }
    }
}
