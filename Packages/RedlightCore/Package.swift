// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "RedlightCore",
    products: [.library(name: "RedlightPortable", targets: ["RedlightPortable"])],
    targets: [
        .target(name: "RedlightPortable"),
        .testTarget(name: "RedlightPortableTests", dependencies: ["RedlightPortable"]),
    ]
)
