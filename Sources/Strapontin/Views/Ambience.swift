import SwiftUI

/// Lumière d'ambiance, façon Apple TV : l'image en vedette, très floutée, colore le fond de la page sous le grand
/// visuel, comme la lumière de l'écran dans la salle. Sans visuel (autres pages), le fond Loge habituel.
@MainActor
final class Ambience: ObservableObject {
    static let shared = Ambience()
    @Published var url: URL?
}

struct AmbientBackdrop: View {
    @ObservedObject private var ambience = Ambience.shared

    var body: some View {
        GeometryReader { geo in
            ZStack {
                Theme.backdrop
                if let url = ambience.url {
                    // flouté en petit puis agrandi : même rendu qu'un grand flou, pour bien moins de calcul
                    LocalImage(url: url)
                        .frame(width: max(1, geo.size.width / 4), height: max(1, geo.size.height / 4))
                        .clipped()
                        .blur(radius: 16)
                        .saturation(1.35)
                        .scaleEffect(4.6)
                        .frame(width: geo.size.width, height: geo.size.height)
                        .opacity(0.6)
                        .id(url)
                        .transition(.opacity)
                }
                // la couleur reste forte en haut et s'éteint doucement vers le bas de la page
                LinearGradient(stops: [.init(color: .clear, location: 0),
                                       .init(color: Theme.background.opacity(0.35), location: 0.45),
                                       .init(color: Theme.background.opacity(0.8), location: 1)],
                               startPoint: .top, endPoint: .bottom)
                // vignette : bords plus sombres, comme une salle
                RadialGradient(colors: [.clear, .black.opacity(0.35)], center: .center,
                               startRadius: geo.size.width * 0.3, endRadius: geo.size.width * 0.8)
            }
            .animation(.easeInOut(duration: 1.2), value: ambience.url)
        }
        .ignoresSafeArea()
        .allowsHitTesting(false)
    }
}
