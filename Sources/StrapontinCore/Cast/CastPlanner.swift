import Foundation

/// Comment la vidéo va arriver à la télé.
public struct CastPlan: Equatable, Sendable {
    public enum Route: Equatable, Sendable {
        /// Le fichier, servi tel quel par le Mac (plages d'octets : la télé avance où elle veut).
        case serveFile
        /// Le flux IPTV recopié par le Mac (la télé ne voit jamais l'adresse ni les identifiants).
        case relay
        /// Recoupé en MPEG-TS par le Mac : vidéo recopiée telle quelle, son converti si besoin.
        case convert(audio: AudioAction, video: VideoAction)
    }
    public enum AudioAction: Equatable, Sendable { case copy, toAC3, toAAC, none }
    /// Image recopiée telle quelle, ou réencodée en H.264 (puce vidéo du Mac) pour une télé qui ne lit pas le codec.
    public enum VideoAction: Equatable, Sendable { case copy, toH264 }

    public var route: Route
    /// Type MIME annoncé à la télé.
    public var mime: String
    /// Avance par plages d'octets (fichier servi) ; sinon l'app relance la conversion à la nouvelle position.
    public var byteSeek: Bool
    /// L'app sait avancer (fichier ou conversion d'un fichier) ; pas en direct.
    public var seekable: Bool
    /// Pourquoi ce choix, dit en clair (« son DTS converti en AC3 »).
    public var reason: String
    public var isConverted: Bool { if case .convert = route { return true } else { return false } }
}

/// Choisit la route selon ce que la télé accepte et ce qu'est la vidéo. Fonction pure : testée sans télé.
public enum CastPlanner {
    public enum Failure: Error, Equatable { case video(String) }

    public static func plan(_ media: CastMedia, for caps: CastCapabilities) -> Result<CastPlan, Failure> {
        let f = media.format
        let container = f.map { MediaFormat.normalize(container: $0.container) }
        let video = f?.videoCodec
        let audio = f?.audioCodec

        // la vidéo elle-même : recopiée si la télé la lit, sinon réencodée en H.264 par la puce vidéo du Mac
        let videoAction: CastPlan.VideoAction = (video.map { !caps.videoCodecs.isEmpty && !caps.videoCodecs.contains($0) } ?? false) ? .toH264 : .copy
        let videoWhy = videoAction == .toH264 ? "image \(codecName(video ?? "")) réencodée en H.264" : nil
        let audioOK = audio.map { caps.audioCodecs.isEmpty || caps.audioCodecs.contains($0) } ?? true
        let audioAction: CastPlan.AudioAction = audio == nil ? .none
            : audioOK ? .copy : (caps.audioCodecs.contains("ac3") || caps.audioCodecs.isEmpty ? .toAC3 : .toAAC)
        let audioWhy = [videoWhy, audioOK ? nil : "son \(codecName(audio ?? "")) converti en \(audioAction == .toAAC ? "AAC" : "AC3")"]
            .compactMap { $0 }.joined(separator: ", ").nilIfEmpty
        let tsMime = caps.mimeByContainer["mpegts"] ?? "video/mpeg"

        switch media.source {
        case .file:
            let containerOK = container.map { caps.containers.isEmpty || caps.containers.contains($0) } ?? false
            if containerOK, audioOK, videoAction == .copy, let container {
                return .success(CastPlan(route: .serveFile, mime: caps.mimeByContainer[container] ?? mime(for: container),
                                         byteSeek: true, seekable: true, reason: "fichier envoyé tel quel"))
            }
            let why = audioWhy ?? "conteneur \(container ?? "inconnu") recoupé en MPEG-TS"
            return .success(CastPlan(route: .convert(audio: audioAction, video: videoAction), mime: tsMime,
                                     byteSeek: false, seekable: true, reason: why))
        case .vod, .live:
            let live = media.isLive
            // un flux HLS (liste .m3u8) : la télé ne le lit pas toujours ; un flux TS déjà lisible est recopié
            let isTS = container == "mpegts" || (f == nil && !(f?.isHLS ?? false))
            if isTS, audioOK, videoAction == .copy, !(f?.isHLS ?? false) {
                return .success(CastPlan(route: .relay, mime: tsMime, byteSeek: false, seekable: false,
                                         reason: live ? "chaîne relayée par le Mac" : "film relayé par le Mac"))
            }
            let why = audioWhy ?? ((f?.isHLS ?? false) ? "flux HLS recoupé en MPEG-TS" : "flux recoupé en MPEG-TS")
            return .success(CastPlan(route: .convert(audio: audioAction, video: videoAction), mime: tsMime,
                                     byteSeek: false, seekable: !live, reason: why))
        }
    }

    static func mime(for container: String) -> String {
        switch container {
        case "matroska": return "video/x-matroska"
        case "mp4", "mov": return "video/mp4"
        case "avi": return "video/avi"
        case "webm": return "video/webm"
        default: return "video/mpeg"
        }
    }

    /// Nom lisible d'un codec.
    public static func codecName(_ c: String) -> String {
        [
            "dts": "DTS", "truehd": "Dolby TrueHD", "ac3": "AC3", "eac3": "E-AC3", "aac": "AAC", "mp3": "MP3", "flac": "FLAC",
            "opus": "Opus", "h264": "H.264", "hevc": "H.265 (HEVC)", "av1": "AV1", "vp9": "VP9", "mpeg2video": "MPEG-2",
            "vc1": "VC-1", "mpeg4": "MPEG-4",
        ][c] ?? c.uppercased()
    }
}

extension String {
    var nilIfEmpty: String? { isEmpty ? nil : self }
}
