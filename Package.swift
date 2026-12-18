// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "Strapontin",
    platforms: [.macOS(.v14)],
    dependencies: [
        // mises à jour intégrées : appcast publié avec chaque release, archives signées EdDSA
        .package(url: "https://github.com/sparkle-project/Sparkle", exact: "2.9.6"),
        // sources « site » : définitions YAML au format Cardigann (Prowlarr / Jackett), pages lues par sélecteurs CSS
        .package(url: "https://github.com/jpsim/Yams", from: "5.1.0"),
        .package(url: "https://github.com/scinfu/SwiftSoup", from: "2.7.0"),
    ],
    targets: [
        // libmpv installé par Homebrew (brew install mpv)
        .systemLibrary(name: "Cmpv", path: "Sources/Cmpv", pkgConfig: "mpv", providers: [.brew(["mpv"])]),
        .target(name: "StrapontinCore", dependencies: ["Yams", "SwiftSoup"], path: "Sources/StrapontinCore"),
        // bibliothèques ffmpeg (déjà embarquées avec libmpv) : recoupage en MPEG-TS pour le cast vers une télé
        .systemLibrary(name: "Cavformat", path: "Sources/Cavformat", pkgConfig: "libavformat", providers: [.brew(["ffmpeg"])]),
        .target(name: "CRemux", dependencies: ["Cavformat"], path: "Sources/CRemux",
                linkerSettings: [.linkedLibrary("avformat"), .linkedLibrary("avcodec"), .linkedLibrary("swresample"), .linkedLibrary("swscale"), .linkedLibrary("avutil")]),
        .target(name: "StrapontinMedia", dependencies: ["CRemux", "StrapontinCore"], path: "Sources/StrapontinMedia"),
        .executableTarget(
            name: "Strapontin",
            dependencies: ["Cmpv", "StrapontinCore", "StrapontinMedia", .product(name: "Sparkle", package: "Sparkle")],
            path: "Sources/Strapontin",
            linkerSettings: [.linkedFramework("OpenGL"), .linkedFramework("QuartzCore"), .linkedFramework("AppKit"), .linkedFramework("MediaPlayer")]
        ),
        .testTarget(name: "StrapontinCoreTests", dependencies: ["StrapontinCore"], path: "Tests/StrapontinCoreTests"),
        .testTarget(name: "StrapontinMediaTests", dependencies: ["StrapontinMedia"], path: "Tests/StrapontinMediaTests"),
    ]
)
