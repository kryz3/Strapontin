import Foundation

/// Enregistre les données de l'app (bibliothèque, suivis, téléchargements, IPTV) ; si l'écriture échoue
/// (disque plein, droits), on le dit une fois au lieu de perdre les changements en silence.
enum Persist {
    nonisolated(unsafe) private static var lastWarning = Date.distantPast
    private static let lock = NSLock()

    /// Écrit `data` dans `url` (atomique) ; `what` : ce que c'est, pour le message (« ta bibliothèque »).
    @discardableResult
    static func save(_ data: Data, to url: URL, what: String, privateFile: Bool = false) -> Bool {
        do {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: url, options: .atomic)
            if privateFile { try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path) }
            return true
        } catch {
            warn(what: what, error: error)
            return false
        }
    }

    static func warn(what: String, error: Error) {
        lock.lock()
        let recent = -lastWarning.timeIntervalSinceNow < 600
        if !recent { lastWarning = Date() }
        lock.unlock()
        guard !recent else { return }   // un message toutes les 10 minutes au plus
        let ns = error as NSError
        let why: String
        if ns.code == NSFileWriteOutOfSpaceError || (ns.domain == NSPOSIXErrorDomain && ns.code == 28) {
            why = "le disque est plein"
        } else if ns.code == NSFileWriteNoPermissionError || (ns.domain == NSPOSIXErrorDomain && ns.code == 13) {
            why = "pas le droit d'écrire dans ~/Library/Application Support/Strapontin"
        } else {
            why = ns.localizedDescription
        }
        Task { @MainActor in
            LibraryStore.shared.report("Impossible d'enregistrer \(what) : \(why). Tes derniers changements risquent d'être perdus.")
        }
    }
}
