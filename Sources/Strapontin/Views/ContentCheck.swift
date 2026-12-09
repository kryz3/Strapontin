import Foundation
import StrapontinCore

/// Ce qu'il y a vraiment dans un téléchargement (langues du son, sous-titres), lu dans l'en-tête de la vidéo.
/// Le moteur intégré récupère d'abord le début du fichier (téléchargement dans l'ordre) : on sait au bout de quelques
/// Mo, pas à la fin. Puis il repasse en mode normal.
@MainActor
final class ContentCheck: ObservableObject {
    static let shared = ContentCheck()

    /// Par empreinte de torrent.
    @Published private(set) var tracks: [String: MediaTracks] = [:]
    /// En-tête illisible pendant le téléchargement : on réessaie quand le fichier est complet.
    private var laterOnly: Set<String> = []
    /// Illisible même complet (format inconnu) : on n'insiste pas.
    private var unreadable: Set<String> = []
    private var running = false
    private let url: URL

    private init() {
        url = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin/contenus.json")
        if let d = try? Data(contentsOf: url), let t = try? JSONDecoder().decode([String: MediaTracks].self, from: d) { tracks = t }
    }

    /// La langue voulue (son ou sous-titres) : la première des Réglages de lecture.
    static var wantedLanguage: String {
        AppSettings.shared.subLangs.split(separator: ",").first.map { $0.trimmingCharacters(in: .whitespaces) } ?? "fr"
    }

    /// Ni son ni sous-titres complets dans la langue voulue.
    func lacksWantedLanguage(_ hash: String) -> Bool {
        guard let m = tracks[hash.lowercased()] else { return false }
        let h = m.has(Self.wantedLanguage)
        return !h.audio && !h.subtitles
    }

    func update(torrents: [Torrent], client: any TorrentClient) async {
        guard !running else { return }
        running = true
        defer { running = false }
        var changed = false
        let present = Set(torrents.map { $0.hash.lowercased() })
        for t in torrents {
            let h = t.hash.lowercased()
            guard tracks[h] == nil, !unreadable.contains(h) else { continue }
            if t.isDone {
                if let (file, m) = Self.probeFinished(t.contentPath) {
                    tracks[h] = MediaTracks(audio: m.audio, subtitles: m.subtitles, file: file); changed = true
                } else { unreadable.insert(h) }
                continue
            }
            guard !laterOnly.contains(h), let tc = client as? TransmissionClient,
                  let c = try? await tc.content(h), let i = c.firstVideo else { continue }
            // le début d'abord (sauf presque fini : ça ne changerait rien)
            if !c.sequential, c.progress < 0.9 { try? await tc.setSequential(h, true) }
            var outcome: MediaProbe.Outcome = .needMore
            for size: Int64 in [4 << 20, 16 << 20, 48 << 20] where c.hasStart(of: i, bytes: size) {
                guard let data = Self.readStart(c, i, Int(size)) else { break }
                outcome = MediaProbe.read(data)
                if case .needMore = outcome { continue }
                break
            }
            switch outcome {
            case .tracks(let m):
                tracks[h] = MediaTracks(audio: m.audio, subtitles: m.subtitles, file: (c.files[i].name as NSString).lastPathComponent)
                changed = true
                try? await tc.setSequential(h, false)
            case .unsupported:
                laterOnly.insert(h)
                try? await tc.setSequential(h, false)
            case .needMore:
                if c.hasStart(of: i, bytes: 48 << 20) { laterOnly.insert(h); try? await tc.setSequential(h, false) }
            }
        }
        // les torrents retirés n'ont plus besoin de leur fiche
        let kept = tracks.filter { present.contains($0.key) }
        if kept.count != tracks.count { tracks = kept; changed = true }
        laterOnly = laterOnly.filter { h in torrents.contains { $0.hash.lowercased() == h && !$0.isDone } }
        if changed, let d = try? JSONEncoder().encode(tracks) { try? d.write(to: url, options: .atomic) }
    }

    /// Le début du fichier, là où le moteur l'écrit (dossier « En cours », nom en « .part » tant qu'il n'est pas fini).
    private static func readStart(_ c: TorrentContent, _ i: Int, _ size: Int) -> Data? {
        let name = c.files[i].name
        for dir in [TorrentEngine.shared.incompleteDir.path, c.downloadDir] {
            for n in [name + ".part", name] {
                let p = (dir as NSString).appendingPathComponent(n)
                if let h = FileHandle(forReadingAtPath: p) {
                    defer { try? h.close() }
                    if let d = try? h.read(upToCount: size), d.count >= min(size, 1 << 20) { return d }
                }
            }
        }
        return nil
    }

    /// Téléchargement fini : la première vidéo du dossier (ou le fichier lui-même).
    private static func probeFinished(_ path: String) -> (String, MediaTracks)? {
        guard !path.isEmpty else { return nil }
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: path, isDirectory: &isDir) else { return nil }
        var file = path
        if isDir.boolValue {
            let all = (FileManager.default.enumerator(atPath: path)?.allObjects as? [String] ?? []).filter {
                MediaProbe.videoExtensions.contains(($0 as NSString).pathExtension.lowercased()) && !$0.lowercased().contains("sample")
            }
            guard let first = all.min(by: { $0.localizedStandardCompare($1) == .orderedAscending }) else { return nil }
            file = (path as NSString).appendingPathComponent(first)
        }
        guard case .tracks(let m) = MediaProbe.read(fileAt: URL(fileURLWithPath: file)) else { return nil }
        return ((file as NSString).lastPathComponent, m)
    }
}
