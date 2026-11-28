// swift-tools-version: 6.0
import PackageDescription

// Windows/Scripts/build-automation.ps1 stages the production policy sources here.
// The Mac application uses its own manifest and lockfile.
let package = Package(
    name: "RedlightAutomation",
    products: [.library(name: "RedlightAutomation", type: .dynamic, targets: ["RedlightAutomation"])],
    targets: [
        .target(name: "RedlightAutomation", swiftSettings: [.define("REDLIGHT_AUTOMATION")]),
        .testTarget(name: "RedlightAutomationTests", dependencies: ["RedlightAutomation"]),
    ]
)
