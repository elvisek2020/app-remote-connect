// swift-tools-version: 6.2
import PackageDescription

let vendor = "../../../vendor/marionette/Packages"

let package = Package(
    name: "RdpBackend",
    defaultLocalization: "cs",
    platforms: [.iOS(.v26), .macOS(.v26)],
    products: [.library(name: "RdpBackend", targets: ["RdpBackend"])],
    dependencies: [
        .package(path: "\(vendor)/RemoteDesktopCore"),
        .package(path: "\(vendor)/RemoteDesktopTransport"),
    ],
    targets: [
        // Sestaví ho rdp/build.sh.
        .binaryTarget(name: "RemoteRDP", path: "RemoteRDP.xcframework"),
        .target(
            name: "RdpBackend",
            dependencies: [
                "RemoteRDP",
                .product(name: "RemoteDesktopCore", package: "RemoteDesktopCore"),
                .product(name: "RemoteDesktopTransport", package: "RemoteDesktopTransport"),
            ],
            linkerSettings: [
                .linkedFramework("Security"), .linkedFramework("SystemConfiguration"), .linkedFramework("CoreFoundation"),
                .linkedFramework("AppKit", .when(platforms: [.macOS])), .linkedLibrary("z"),
            ]
        ),
        .testTarget(
            name: "RdpBackendTests",
            dependencies: [
                "RdpBackend",
                .product(name: "RemoteDesktopConformance", package: "RemoteDesktopCore"),
            ]
        ),
    ]
)
