// swift-tools-version: 6.2
// RemoteApps: zjednodušený předpis bez doplňků pro sestavení a bez závislostí pro jiné platformy.
import PackageDescription

let package = Package(
    name: "SwiftTerm",
    platforms: [.iOS(.v26), .macOS(.v26)],
    products: [.library(name: "SwiftTerm", targets: ["SwiftTerm"])],
    targets: [
        .target(
            name: "SwiftTerm", path: "Sources/SwiftTerm", exclude: ["Mac/README.md", "Apple/Metal/Shaders.metal"],
            // Zpracování výstupu po znacích je bez optimalizace znatelně pomalé i při ladění.
            swiftSettings: [.unsafeFlags(["-O"])]
        ),
    ],
    swiftLanguageModes: [.v6]
)
