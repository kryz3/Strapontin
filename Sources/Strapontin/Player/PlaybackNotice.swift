import SwiftUI

/// Ce qui se passe avant que la fenêtre du lecteur existe (elle n'apparaît qu'avec la première image) : « Connexion à
/// TF1… », puis l'échec et son pourquoi, affichés dans la fenêtre de la bibliothèque, là où on a cliqué.
/// 24/12 : serveur IPTV muet → « ne répond pas » était écrit dans la fenêtre du lecteur, jamais montrée.
@MainActor
final class PlaybackNotice: ObservableObject {
    static let shared = PlaybackNotice()
    struct Notice: Equatable {
        var title: String
        var detail: String?
        var failed: Bool
        var canRetry: Bool
        var canZap: Bool
    }
    @Published private(set) var notice: Notice?
    private var onRetry: (() -> Void)?
    private var onCancel: (() -> Void)?
    private var onZap: (() -> Void)?

    func connecting(_ name: String, cancel: @escaping () -> Void) {
        notice = Notice(title: "Ouverture de « \(name) »…", detail: nil, failed: false, canRetry: false, canZap: false)
        onCancel = cancel; onRetry = nil; onZap = nil
    }

    func failed(_ title: String, _ detail: String?, retry: (() -> Void)?, zap: (() -> Void)? = nil, cancel: @escaping () -> Void) {
        let n = Notice(title: title, detail: detail, failed: true, canRetry: retry != nil, canZap: zap != nil)
        if notice != n { notice = n }
        onRetry = retry; onZap = zap; onCancel = cancel
    }

    func clear() {
        if notice != nil { notice = nil }
        onRetry = nil; onCancel = nil; onZap = nil
    }

    func retry() { let r = onRetry; notice = nil; r?() }
    func zap() { let z = onZap; notice = nil; z?() }
    func cancel() { let c = onCancel; clear(); c?() }
}

struct PlaybackNoticeBanner: View {
    @ObservedObject private var n = PlaybackNotice.shared
    var body: some View {
        if let x = n.notice {
            HStack(alignment: .center, spacing: 14) {
                if x.failed {
                    Image(systemName: "antenna.radiowaves.left.and.right.slash").font(.system(size: 22)).foregroundStyle(.orange)
                } else {
                    ProgressView().controlSize(.small)
                }
                VStack(alignment: .leading, spacing: 3) {
                    Text(x.title).font(.system(size: 14, weight: .semibold))
                    if let d = x.detail { Text(d).font(.system(size: 12)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true) }
                }
                Spacer(minLength: 8)
                if x.canRetry { Button("Réessayer") { n.retry() }.buttonStyle(.borderedProminent) }
                if x.canZap { Button("Chaîne suivante") { n.zap() } }
                Button(x.failed ? "Fermer" : "Annuler") { n.cancel() }
            }
            .padding(.horizontal, 18).padding(.vertical, 12)
            .frame(maxWidth: 640)
            .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 14))
            .shadow(radius: 12)
            .padding(.top, 70)
            .transition(.move(edge: .top).combined(with: .opacity))
        }
    }
}
