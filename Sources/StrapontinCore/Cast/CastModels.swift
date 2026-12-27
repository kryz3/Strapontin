import Foundation

// MARK: - Cible

/// Un appareil vers lequel on peut envoyer une vidéo (télé DLNA, Samsung…). Les découvreurs les trouvent ; le registre
/// les fusionne (une même télé vue en DLNA et par l'API Samsung est une seule cible, aux capacités réunies).
public struct CastDevice: Identifiable, Hashable, Codable, Sendable {
    /// Identifiant stable (l'UDN UPnP « uuid:… », sinon l'adresse MAC ou IP).
    public var id: String
    public var name: String
    public var manufacturer: String?
    public var model: String?
    /// Adresse IP de l'appareil sur le réseau local.
    public var host: String
    /// Moyens de le piloter, avec ce qu'il faut pour chacun.
    public var dlna: DLNAEndpoints?
    public var samsung: SamsungEndpoint?
    /// Adresse MAC (allumage à distance), si on la connaît.
    public var mac: String?
    public var capabilities: CastCapabilities
    /// Vue seulement en veille (annonce AirPlay) : à allumer avant d'y envoyer une vidéo.
    public var standby: Bool = false

    public init(id: String, name: String, manufacturer: String? = nil, model: String? = nil, host: String,
                dlna: DLNAEndpoints? = nil, samsung: SamsungEndpoint? = nil, mac: String? = nil,
                capabilities: CastCapabilities = .init()) {
        self.id = id; self.name = name; self.manufacturer = manufacturer; self.model = model; self.host = host
        self.dlna = dlna; self.samsung = samsung; self.mac = mac; self.capabilities = capabilities
    }

    public var isSamsung: Bool { (manufacturer ?? "").lowercased().contains("samsung") || samsung != nil }

    /// Réunit deux vues du même appareil (DLNA + API Samsung).
    public func merged(with o: CastDevice) -> CastDevice {
        var d = self
        d.dlna = dlna ?? o.dlna
        d.samsung = samsung ?? o.samsung
        d.mac = mac ?? o.mac
        d.model = model ?? o.model
        d.manufacturer = manufacturer ?? o.manufacturer
        d.capabilities = capabilities.union(o.capabilities)
        // réveillée dès qu'une des deux vues répond (DLNA) ; le nom choisi par l'utilisateur (AirPlay) est le plus parlant
        d.standby = (dlna ?? o.dlna) == nil && standby && o.standby
        if dlna == nil, o.dlna != nil, !name.isEmpty { d.id = o.id }
        return d
    }
}

/// Adresses UPnP d'un lecteur DLNA (lues dans sa description).
public struct DLNAEndpoints: Hashable, Codable, Sendable {
    public var description: URL
    public var avTransport: URL
    public var renderingControl: URL?
    public var connectionManager: URL?
    public var avTransportEvents: URL?
    public init(description: URL, avTransport: URL, renderingControl: URL? = nil, connectionManager: URL? = nil,
                avTransportEvents: URL? = nil) {
        self.description = description; self.avTransport = avTransport; self.renderingControl = renderingControl
        self.connectionManager = connectionManager; self.avTransportEvents = avTransportEvents
    }
}

/// API télécommande des téléviseurs Samsung (2016+) : WebSocket, port 8002 (chiffré, jeton) ou 8001.
public struct SamsungEndpoint: Hashable, Codable, Sendable {
    public var port: Int
    public init(port: Int = 8002) { self.port = port }
}

/// Ce que la cible sait faire, déclaré par elle (GetProtocolInfo) ou par son profil connu (Samsung…).
public struct CastCapabilities: Hashable, Codable, Sendable {
    /// Conteneurs, codecs vidéo et son acceptés (noms ffmpeg : « matroska », « h264 », « ac3 »…). Vide = inconnu.
    public var containers: Set<String> = []
    public var videoCodecs: Set<String> = []
    public var audioCodecs: Set<String> = []
    /// Types MIME annoncés par la télé (GetProtocolInfo).
    public var mimeTypes: Set<String> = []
    /// Le type MIME à employer par conteneur, quand le profil l'impose (« matroska » → « video/x-matroska »).
    public var mimeByContainer: [String: String] = [:]
    public var acceptsHLS = false
    public var canSeek = true
    public var canPause = true
    public var hasVolume = false
    /// Sous-titres externes : aucun, ou la façon Samsung (CaptionInfo.sec + sec:CaptionInfoEx).
    public var subtitles: SubtitleSupport = .none
    /// Touches de la vraie télécommande (API Samsung), allumage à distance.
    public var remoteKeys = false
    public var wake = false

    public enum SubtitleSupport: String, Codable, Sendable { case none, samsungCaptionInfo }

    public init() {}

    public func union(_ o: CastCapabilities) -> CastCapabilities {
        var c = self
        c.containers.formUnion(o.containers); c.videoCodecs.formUnion(o.videoCodecs); c.audioCodecs.formUnion(o.audioCodecs)
        c.mimeTypes.formUnion(o.mimeTypes)
        c.mimeByContainer.merge(o.mimeByContainer) { a, _ in a }
        c.acceptsHLS = acceptsHLS || o.acceptsHLS
        c.hasVolume = hasVolume || o.hasVolume
        c.subtitles = subtitles == .none ? o.subtitles : subtitles
        c.remoteKeys = remoteKeys || o.remoteKeys
        c.wake = wake || o.wake
        return c
    }

    /// Ce qu'acceptent les téléviseurs Samsung récents en DLNA (profils Universal Media Server « Samsung TV 2019+ » et
    /// « 2021+ », Jellyfin « Samsung Smart TV ») : pas de DTS ni de TrueHD ; HLS seulement à partir de 2021.
    public static func samsung(year: Int?) -> CastCapabilities {
        var c = CastCapabilities()
        c.containers = ["matroska", "mp4", "mov", "mpegts", "avi", "mpeg", "webm"]
        c.videoCodecs = ["h264", "hevc", "mpeg2video", "mpeg4", "vc1", "vp9", "vp8", "mjpeg"]
        if (year ?? 0) >= 2021 { c.videoCodecs.insert("av1") }
        c.audioCodecs = ["ac3", "eac3", "aac", "mp3", "mp2", "pcm_s16le", "pcm_s24le", "opus", "vorbis", "wmav2"]
        c.mimeByContainer = ["matroska": "video/x-matroska", "mp4": "video/mp4", "mov": "video/mp4",
                             "mpegts": "video/mpeg", "avi": "video/avi", "webm": "video/webm", "mpeg": "video/mpeg"]
        c.acceptsHLS = (year ?? 0) >= 2021
        c.subtitles = .samsungCaptionInfo
        c.hasVolume = true
        return c
    }

    /// Lecteur DLNA quelconque : ce qu'il annonce (types MIME), sinon le plus sûr (MPEG-TS, H.264, AAC/AC3).
    public static func generic(mimeTypes: Set<String>) -> CastCapabilities {
        var c = CastCapabilities()
        c.mimeTypes = mimeTypes
        let m = mimeTypes.map { $0.lowercased() }
        func has(_ s: String) -> Bool { m.contains { $0.contains(s) } }
        if has("matroska") || has("mkv") { c.containers.insert("matroska") }
        if has("mp4") { c.containers.formUnion(["mp4", "mov"]) }
        if has("mpeg") || has("mp2t") || has("mpeg-tts") || mimeTypes.isEmpty { c.containers.insert("mpegts") }
        if has("avi") { c.containers.insert("avi") }
        if has("mpegurl") { c.acceptsHLS = true }
        c.videoCodecs = ["h264", "mpeg2video"]
        if has("hevc") || has("h265") || c.containers.contains("matroska") { c.videoCodecs.insert("hevc") }
        c.audioCodecs = ["aac", "ac3", "mp3", "mp2"]
        if has("eac3") || has("ec-3") { c.audioCodecs.insert("eac3") }
        c.mimeByContainer = ["matroska": "video/x-matroska", "mp4": "video/mp4", "mpegts": "video/mpeg", "avi": "video/avi"]
        return c
    }
}

// MARK: - Média

/// Ce qu'on envoie : un fichier téléchargé, un film / épisode IPTV, ou une chaîne en direct.
public struct CastMedia: Sendable, Equatable {
    public enum Source: Sendable, Equatable {
        case file(URL)
        /// Flux IPTV : l'adresse et les en-têtes à envoyer (User-Agent, Referer). Jamais transmis tels quels à la télé.
        case vod(URL, headers: [String: String])
        case live(URL, headers: [String: String])
    }
    public var source: Source
    public var title: String
    /// « S01E04 », nom de la chaîne…
    public var subtitle: String?
    /// Ce qu'on sait du contenu (lu dans le fichier / le flux), nil si pas encore lu.
    public var format: MediaFormat?
    /// Sous-titres externes (.srt) à proposer à la télé.
    public var subtitleFile: URL?
    /// Reprendre à cette position (secondes).
    public var startAt: Double
    public var artwork: URL?

    public init(source: Source, title: String, subtitle: String? = nil, format: MediaFormat? = nil,
                subtitleFile: URL? = nil, startAt: Double = 0, artwork: URL? = nil) {
        self.source = source; self.title = title; self.subtitle = subtitle; self.format = format
        self.subtitleFile = subtitleFile; self.startAt = startAt; self.artwork = artwork
    }

    public var isLive: Bool { if case .live = source { return true } else { return false } }
}

/// Conteneur et codecs d'un média, lus dans le fichier ou le flux (noms ffmpeg).
public struct MediaFormat: Sendable, Equatable, Codable {
    public var container: String
    public var videoCodec: String?
    public var audioCodec: String?
    /// Index (dans le fichier) de la piste son choisie.
    public var audioIndex: Int?
    public var duration: Double?
    public var width: Int?
    public var height: Int?
    public var isHLS: Bool
    public init(container: String, videoCodec: String?, audioCodec: String?, audioIndex: Int? = nil,
                duration: Double? = nil, width: Int? = nil, height: Int? = nil, isHLS: Bool = false) {
        self.container = container; self.videoCodec = videoCodec; self.audioCodec = audioCodec; self.audioIndex = audioIndex
        self.duration = duration; self.width = width; self.height = height; self.isHLS = isHLS
    }

    /// ffmpeg nomme le conteneur « matroska,webm », « mov,mp4,m4a,3gp,3g2,mj2 » : on garde le premier mot utile.
    public static func normalize(container raw: String) -> String {
        let parts = raw.lowercased().split(separator: ",").map(String.init)
        if parts.contains("mp4") { return "mp4" }
        if parts.contains("matroska") { return "matroska" }
        if parts.contains("hls") || parts.contains("applehttp") { return "hls" }
        return parts.first ?? raw
    }
}

// MARK: - Erreurs

/// Ce qui peut empêcher le cast, dit pour l'utilisateur, avec ce qu'il peut faire.
public enum CastError: LocalizedError, Equatable, Sendable {
    case noDeviceFound
    case deviceUnreachable(String)
    /// La télé demande « Autoriser » (API Samsung) : c'est sur la télé qu'il faut répondre.
    case authorizationPending(String)
    case authorizationDenied(String)
    /// La télé refuse le contenu (code UPnP 714 « type MIME illégal », 716…).
    case formatRefused(String, detail: String)
    /// La télé n'est jamais venue chercher la vidéo : pare-feu, ou elle n'est pas sur le même réseau.
    case neverFetched(String)
    case localNetworkDenied
    case connectionLost(String)
    /// La télé lit autre chose (sa propre télécommande, une autre app, un autre téléphone).
    case tvSwitched(String)
    /// La lecture s'est arrêtée sur la télé (touche Stop, Retour, mise en veille).
    case stoppedOnTV(String)
    /// La télé a refusé un ordre sans refuser la vidéo (occupée, pas prête…) : dit tel quel.
    case tvBusy(String, detail: String)
    case sourceFailed(String)
    case conversionUnsupported(String)
    case notSupported(String)

    public var errorDescription: String? {
        switch self {
        case .noDeviceFound:
            return "Aucune télé trouvée sur ce réseau. Vérifie qu'elle est allumée et sur le même wifi que le Mac."
        case .deviceUnreachable(let n):
            return "\(n) ne répond plus : elle est peut-être éteinte ou en veille."
        case .authorizationPending(let n):
            return "\(n) demande une autorisation : réponds « Autoriser » sur l'écran de la télé."
        case .authorizationDenied(let n):
            return "\(n) a refusé la connexion. Autorise Strapontin dans les réglages de la télé (Connexions › Gestionnaire d'appareils externes)."
        case .formatRefused(let n, let detail):
            return "\(n) refuse cette vidéo (\(detail))."
        case .neverFetched(let n):
            return "\(n) n'est pas venue chercher la vidéo : le pare-feu du Mac la bloque peut-être, ou la télé n'est pas sur le même réseau."
        case .localNetworkDenied:
            return "macOS bloque l'accès au réseau local : autorise Strapontin dans Réglages Système › Confidentialité et sécurité › Réseau local."
        case .connectionLost(let n):
            return "Connexion perdue avec \(n). Nouvel essai en cours…"
        case .tvSwitched(let n):
            return "\(n) lit autre chose maintenant (sa télécommande, une autre app). « Reprendre » renvoie la vidéo où elle en était."
        case .tvBusy(let n, let detail):
            return "\(n) n'a pas pu suivre l'ordre (\(detail)). « Réessayer » repart d'ici."
        case .stoppedOnTV(let n):
            return "La lecture s'est arrêtée sur \(n) (touche Stop, Retour, ou mise en veille). « Reprendre » repart d'ici."
        case .sourceFailed(let why):
            return "La vidéo ne se lit pas sur le Mac : \(why)."
        case .conversionUnsupported(let what):
            return "La télé ne lit pas \(what), et Strapontin ne sait pas encore le convertir."
        case .notSupported(let what):
            return "Cette télé ne sait pas \(what)."
        }
    }
}

// MARK: - Télécommande

/// Les touches de la vraie télécommande (API Samsung).
public enum RemoteKey: String, CaseIterable, Sendable {
    case power = "KEY_POWER", home = "KEY_HOME", back = "KEY_RETURN", enter = "KEY_ENTER"
    case up = "KEY_UP", down = "KEY_DOWN", left = "KEY_LEFT", right = "KEY_RIGHT"
    case volumeUp = "KEY_VOLUP", volumeDown = "KEY_VOLDOWN", mute = "KEY_MUTE"
    case source = "KEY_SOURCE", menu = "KEY_MENU", info = "KEY_INFO"
    case channelUp = "KEY_CHUP", channelDown = "KEY_CHDOWN"
}

// MARK: - Lecture et conversion côté Mac

/// Ce que le Mac sait faire d'un média : le lire pour connaître son format, et le recouper en MPEG-TS pour la télé.
/// L'implémentation (ffmpeg) vit à part : le cœur reste testable sans elle.
public protocol MediaPipeline: Sendable {
    func probe(_ source: CastMedia.Source, audioIndex: Int?) async throws -> MediaFormat
    /// Écrit le MPEG-TS dans `sink` jusqu'à la fin, l'annulation, ou le raccrochage de la télé.
    func convert(_ source: CastMedia.Source, start: Double, audio: CastPlan.AudioAction, video: CastPlan.VideoAction,
                 audioIndex: Int?, into sink: StreamSink) async throws
    /// Pistes son et sous-titres du fichier (exigées ici, pas seulement en extension : sinon l'appel passe par la
    /// version vide de l'extension — vu sur la QLED, la télécommande ne voyait aucune piste).
    func tracks(_ source: CastMedia.Source) async throws -> [MediaTrack]
    func subtitleSRT(_ source: CastMedia.Source, index: Int) async throws -> Data
    /// Sous-titres en image (PGS, VobSub) changés en texte sur le Mac ; `progress` de 0 à 1.
    func imageSubtitleSRT(_ source: CastMedia.Source, index: Int, language: String?,
                          progress: @escaping @Sendable (Double) -> Void) async throws -> Data
}

/// Une piste du fichier (son ou sous-titres), à choisir depuis la télécommande.
public struct MediaTrack: Identifiable, Equatable, Sendable {
    public enum Kind: Sendable { case audio, subtitle }
    public var index: Int
    public var kind: Kind
    public var codec: String
    public var language: String?
    public var title: String?
    public var isDefault: Bool
    public var channels: Int
    public var id: Int { index }
    public init(index: Int, kind: Kind, codec: String, language: String?, title: String?, isDefault: Bool, channels: Int = 0) {
        self.index = index; self.kind = kind; self.codec = codec; self.language = language; self.title = title
        self.isDefault = isDefault; self.channels = channels
    }
    /// Sous-titres texte (envoyables à la télé en SRT) ; les sous-titres en image (PGS, VobSub) ne le sont pas.
    public var isText: Bool { ["subrip", "text", "ass", "ssa", "mov_text", "webvtt"].contains(codec) }
    /// « Français (forcés) · E-AC3 5.1 »
    public var label: String {
        var parts: [String] = []
        let lang = MediaTracks.languageName(language, title: title)
        parts.append(lang)
        if let t = title, !t.isEmpty, !lang.lowercased().contains(t.lowercased()) { parts.append(t) }
        if kind == .audio { parts.append(CastPlanner.codecName(codec) + (channels >= 6 ? " 5.1" : channels == 2 ? " stéréo" : "")) }
        return parts.joined(separator: " · ")
    }
}

public extension MediaPipeline {
    func tracks(_ source: CastMedia.Source) async throws -> [MediaTrack] { [] }
    func subtitleSRT(_ source: CastMedia.Source, index: Int) async throws -> Data { throw CastError.notSupported("extraire ces sous-titres") }
    func imageSubtitleSRT(_ source: CastMedia.Source, index: Int, language: String?,
                          progress: @escaping @Sendable (Double) -> Void) async throws -> Data {
        throw CastError.notSupported("lire ces sous-titres en image")
    }
}
