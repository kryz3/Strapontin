import CRemux
import Foundation
import StrapontinCore

/// Lecture et recoupage par les bibliothèques ffmpeg (déjà dans l'app avec libmpv) : la vidéo est recopiée telle
/// quelle, le son converti si la télé ne le lit pas. Chaque conversion tourne sur son propre fil, au rythme de la télé.
public struct FFmpegPipeline: MediaPipeline {
    public init() {}

    public struct Failure: LocalizedError {
        public let message: String
        public var errorDescription: String? { message }
    }

    static func parts(_ s: CastMedia.Source) -> (url: String, headers: String?, ua: String?, live: Bool) {
        switch s {
        case .file(let u): return (u.path, nil, nil, false)
        case .vod(let u, let h), .live(let u, let h):
            var other = h
            let ua = other.removeValue(forKey: "User-Agent")
            let lines = other.sorted { $0.key < $1.key }.map { "\($0.key): \($0.value)\r\n" }.joined()
            if case .live = s { return (u.absoluteString, lines.isEmpty ? nil : lines, ua, true) }
            return (u.absoluteString, lines.isEmpty ? nil : lines, ua, false)
        }
    }

    public func probe(_ source: CastMedia.Source, audioIndex: Int?) async throws -> MediaFormat {
        let p = Self.parts(source)
        let cancel = UnsafeMutablePointer<Int32>.allocate(capacity: 1)
        cancel.pointee = 0
        defer { cancel.deallocate() }
        return try await withTaskCancellationHandler {
            try await Self.onThread {
                var info = cr_info()
                var err = [CChar](repeating: 0, count: 256)
                let r = cr_probe(p.url, p.headers, p.ua, Int32(audioIndex ?? -1), &info, cancel, &err, Int32(err.count))
                guard r == 0 else { throw Failure(message: String(cString: err)) }
                func s<T>(_ t: T) -> String { withUnsafeBytes(of: t) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) } }
                let container = s(info.container)
                return MediaFormat(container: MediaFormat.normalize(container: container),
                                   videoCodec: s(info.video).isEmpty ? nil : s(info.video),
                                   audioCodec: s(info.audio).isEmpty ? nil : s(info.audio),
                                   audioIndex: info.audio_index >= 0 ? Int(info.audio_index) : nil,
                                   duration: info.duration > 0 ? info.duration : nil,
                                   width: info.width > 0 ? Int(info.width) : nil, height: info.height > 0 ? Int(info.height) : nil,
                                   isHLS: container.contains("hls"))
            }
        } onCancel: { cancel.pointee = 1 }
    }

    public func convert(_ source: CastMedia.Source, start: Double, audio: CastPlan.AudioAction, video: CastPlan.VideoAction,
                        audioIndex: Int?, into sink: StreamSink) async throws {
        let p = Self.parts(source)
        let cancel = UnsafeMutablePointer<Int32>.allocate(capacity: 1)
        cancel.pointee = 0
        defer { cancel.deallocate() }
        let mode: Int32 = switch audio { case .copy: 0; case .toAC3: 1; case .toAAC: 2; case .none: 3 }
        let bridge = SinkBridge(sink)
        try await withTaskCancellationHandler {
            try await Self.onThread {
                var err = [CChar](repeating: 0, count: 256)
                let r: Int32 = p.url.withCString { url in
                    withOptionalCString(p.headers) { hdr in
                        withOptionalCString(p.ua) { ua in
                            var o = cr_options(url: url, headers: hdr, user_agent: ua, start: start,
                                               audio_index: Int32(audioIndex ?? -1), audio_mode: mode, live: p.live ? 1 : 0,
                                               video_mode: video == .toH264 ? 1 : 0)
                            let opaque = Unmanaged.passUnretained(bridge).toOpaque()
                            return cr_remux(&o, { opaque, buf, len in
                                guard let opaque, let buf else { return -1 }
                                let b = Unmanaged<SinkBridge>.fromOpaque(opaque).takeUnretainedValue()
                                return b.write(Data(bytes: buf, count: Int(len))) ? 0 : -1
                            }, opaque, cancel, &err, Int32(err.count))
                        }
                    }
                }
                if r != 0, !bridge.hungUp { throw Failure(message: String(cString: err)) }
            }
        } onCancel: { cancel.pointee = 1 }
    }

    public func tracks(_ source: CastMedia.Source) async throws -> [MediaTrack] {
        let p = Self.parts(source)
        return try await Self.onThread {
            var buf = [cr_track](repeating: cr_track(), count: 64)
            var err = [CChar](repeating: 0, count: 256)
            let n = cr_tracks(p.url, p.headers, p.ua, &buf, Int32(buf.count), nil, &err, Int32(err.count))
            guard n >= 0 else { throw Failure(message: String(cString: err)) }
            func s<T>(_ t: T) -> String { withUnsafeBytes(of: t) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) } }
            return buf.prefix(Int(n)).map { t in
                MediaTrack(index: Int(t.index), kind: t.kind == 1 ? .audio : .subtitle, codec: s(t.codec),
                           language: s(t.language).isEmpty ? nil : s(t.language), title: s(t.title).isEmpty ? nil : s(t.title),
                           isDefault: t.is_default != 0, channels: Int(t.channels))
            }
        }
    }

    /// Sous-titres en image : texte reconnu sur le Mac, gardé en cache (une piste se convertit une seule fois).
    public func imageSubtitleSRT(_ source: CastMedia.Source, index: Int, language: String?,
                                 progress: @escaping @Sendable (Double) -> Void) async throws -> Data {
        guard case .file(let f) = source else { throw CastError.notSupported("lire les sous-titres en image d'un flux") }
        let cache = Self.ocrCache(f, index: index)
        if let d = try? Data(contentsOf: cache), !d.isEmpty { progress(1); return d }
        let d = try await ImageSubtitleOCR.srt(file: f, index: index, language: language, progress: progress)
        try? FileManager.default.createDirectory(at: cache.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? d.write(to: cache, options: .atomic)
        return d
    }

    /// ~/Library/Caches/Strapontin/sous-titres-texte/<nom>-<taille>-<piste>.srt
    static func ocrCache(_ f: URL, index: Int) -> URL {
        let size = (try? FileManager.default.attributesOfItem(atPath: f.path)[.size] as? Int64) ?? 0
        let base = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin/sous-titres-texte", isDirectory: true)
        return base.appendingPathComponent("\(f.deletingPathExtension().lastPathComponent)-\(size)-\(index).srt")
    }

    public func subtitleSRT(_ source: CastMedia.Source, index: Int) async throws -> Data {
        let p = Self.parts(source)
        final class Buf: @unchecked Sendable { var d = Data() }
        let b = Buf()
        try await Self.onThread {
            var err = [CChar](repeating: 0, count: 256)
            let opaque = Unmanaged.passUnretained(b).toOpaque()
            let r = cr_extract_srt(p.url, Int32(index), { o, buf, len in
                guard let o, let buf else { return -1 }
                Unmanaged<Buf>.fromOpaque(o).takeUnretainedValue().d.append(buf, count: Int(len))
                return 0
            }, opaque, nil, &err, Int32(err.count))
            if r != 0 { throw Failure(message: String(cString: err)) }
        }
        return b.d
    }

    /// Le travail bloquant (ffmpeg) sur un fil à lui, pas sur ceux de Swift Concurrency.
    static func onThread<T: Sendable>(_ work: @escaping @Sendable () throws -> T) async throws -> T {
        try await withCheckedThrowingContinuation { k in
            let t = Thread { k.resume(with: Result { try work() }) }
            t.qualityOfService = .userInitiated
            t.start()
        }
    }
}

private func withOptionalCString<R>(_ s: String?, _ body: (UnsafePointer<CChar>?) -> R) -> R {
    guard let s else { return body(nil) }
    return s.withCString { body($0) }
}

/// Passe chaque bloc de ffmpeg (fil bloquant) au récepteur asynchrone, en attendant qu'il soit parti : la conversion
/// avance au rythme de la télé.
final class SinkBridge: @unchecked Sendable {
    let sink: StreamSink
    private(set) var hungUp = false
    init(_ s: StreamSink) { sink = s }
    func write(_ d: Data) -> Bool {
        let sem = DispatchSemaphore(value: 0)
        var ok = true
        Task { [sink] in
            do { try await sink.write(d) } catch { ok = false }
            sem.signal()
        }
        sem.wait()
        if !ok { hungUp = true }
        return ok
    }
}
