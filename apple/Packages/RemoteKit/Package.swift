// swift-tools-version: 6.2
import PackageDescription

let vendor = "../../../vendor/marionette/Packages"

let package = Package(
    name: "RemoteKit",
    defaultLocalization: "cs",
    platforms: [.iOS(.v26), .macOS(.v26)],
    products: [
        .library(name: "RemoteKit", targets: ["RemoteKit"]),
        .library(name: "RemoteSurface", targets: ["RemoteSurface"]),
        .library(name: "Updates", targets: ["Updates"]),
    ],
    dependencies: [
        .package(path: "\(vendor)/RemoteDesktopCore"),
        .package(path: "\(vendor)/RemoteDesktopInteraction"),
        .package(path: "\(vendor)/RemoteDesktopMedia"),
        .package(path: "\(vendor)/RemoteDesktopTransport"),
        .package(path: "\(vendor)/AppleScreenSharing"),
        .package(path: "../RdpBackend"),
        .package(path: "\(vendor)/SwiftSSH2"),
        .package(path: "\(vendor)/COpenSSL"),
        .package(path: "../../../vendor/swiftterm"),
    ],
    targets: [
        // Ověří, že soukromá část SSH klíče patří k veřejné.
        .target(
            name: "KeyPairCheck",
            dependencies: [
                .product(name: "SwiftSSH2", package: "SwiftSSH2"),
                .product(name: "COpenSSL", package: "COpenSSL"),
            ]
        ),
        .target(
            name: "RemoteKit",
            dependencies: [
                "KeyPairCheck",
                .product(name: "RemoteDesktopCore", package: "RemoteDesktopCore"),
                .product(name: "RemoteDesktopInteraction", package: "RemoteDesktopInteraction"),
                .product(name: "RemoteDesktopRender", package: "RemoteDesktopMedia"),
                .product(name: "RemoteDesktopTransport", package: "RemoteDesktopTransport"),
                .product(name: "AppleScreenSharing", package: "AppleScreenSharing"),
                .product(name: "RdpBackend", package: "RdpBackend"),
                .product(name: "SwiftSSH2", package: "SwiftSSH2"),
            ]
        ),
        // Plocha s obrazem a vstupem: AppKit na Macu, UIKit na iPhonu a iPadu.
        .target(
            name: "RemoteSurface",
            dependencies: [
                "RemoteKit",
                .product(name: "RemoteDesktopCore", package: "RemoteDesktopCore"),
                .product(name: "RemoteDesktopInteraction", package: "RemoteDesktopInteraction"),
                .product(name: "RemoteDesktopRender", package: "RemoteDesktopMedia"),
                .product(name: "SwiftTerm", package: "swiftterm"),
            ],
            swiftSettings: [.defaultIsolation(MainActor.self)]
        ),
        // Aktualizace aplikace pro Mac z GitHubu.
        .target(name: "Updates"),
        .testTarget(name: "UpdatesTests", dependencies: ["Updates"]),
        .testTarget(
            name: "RemoteSurfaceTests",
            dependencies: [
                "RemoteKit", "RemoteSurface",
                .product(name: "SwiftTerm", package: "swiftterm"),
                .product(name: "RemoteDesktopSimulated", package: "RemoteDesktopCore"),
                .product(name: "RemoteDesktopTransport", package: "RemoteDesktopTransport"),
            ]
        ),
        .testTarget(
            name: "RemoteKitTests",
            dependencies: [
                "RemoteKit",
                .product(name: "RemoteDesktopSimulated", package: "RemoteDesktopCore"),
                .product(name: "ARDProtocol", package: "AppleScreenSharing"),
            ]
        ),
    ]
)
