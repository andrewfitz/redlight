import Foundation
import Testing
@testable import Redlight

@Suite struct WindowsRampFixtureTests {
    private static let sampleCount = 256

    private struct Ramp {
        let name: String
        var intensity: Float = 1
        var whitepoint: Float = 1
        var invert = false
        var extreme = false

        var file: String { "\(name).ramp" }

        func words() -> [[UInt16]] {
            let size = WindowsRampFixtureTests.sampleCount
            if extreme {
                // Full-scale step to probe driver rejection at a discontinuity.
                let channel = (0..<size).map { $0 < size / 2 ? UInt16.zero : UInt16.max }
                return [channel, channel, channel]
            }
            let table = GammaTableComposer.compose(
                original: nil, tableSize: size, intensity: intensity, whitepoint: whitepoint, invert: invert)
            return [table.r, table.g, table.b].map { channel in
                channel.map { sample in
                    UInt16((Double(min(1, max(0, sample))) * Double(UInt16.max)).rounded())
                }
            }
        }
    }

    private struct Patch: Encodable {
        let name: String
        let inputRGB8: [Int]
    }

    private struct PatchTarget: Encodable {
        let name: String
        let outputRGB16: [UInt16]
    }

    private struct RampMetadata: Encodable {
        let name: String
        let file: String
        let source: String
        let intensity: Double?
        let whitepoint: Double?
        let invert: Bool
        let patchTargets: [PatchTarget]
    }

    private struct Manifest: Encodable {
        let schemaVersion = 1
        let samplesPerChannel = WindowsRampFixtureTests.sampleCount
        let channels = ["red", "green", "blue"]
        let byteOrder = "little-endian"
        let bytesPerSample = 2
        let calibration = "identity"
        let patches: [Patch]
        let ramps: [RampMetadata]
    }

    private static func ramps() throws -> [Ramp] {
        let presets = Preset.defaults.map { preset in
            Ramp(name: preset.name.lowercased(), intensity: Float(preset.intensity),
                 whitepoint: Float(preset.whitepoint))
        }
        let late = try #require(presets.first { $0.name == "late" })
        return [Ramp(name: "identity")] + presets + [
            Ramp(name: "pure-red", intensity: 0),
            Ramp(name: "minimum-white-point", whitepoint: Float(WhitepointScale.output.lowerBound)),
            Ramp(name: "invert", invert: true),
            Ramp(name: "invert-late", intensity: late.intensity, whitepoint: late.whitepoint, invert: true),
            Ramp(name: "extreme", extreme: true),
        ]
    }

    private static let patches = [
        Patch(name: "black", inputRGB8: [0, 0, 0]),
        Patch(name: "gray-8", inputRGB8: [8, 8, 8]),
        Patch(name: "gray-16", inputRGB8: [16, 16, 16]),
        Patch(name: "gray-32", inputRGB8: [32, 32, 32]),
        Patch(name: "gray-64", inputRGB8: [64, 64, 64]),
        Patch(name: "gray-128", inputRGB8: [128, 128, 128]),
        Patch(name: "gray-192", inputRGB8: [192, 192, 192]),
        Patch(name: "white", inputRGB8: [255, 255, 255]),
        Patch(name: "red", inputRGB8: [255, 0, 0]),
        Patch(name: "green", inputRGB8: [0, 255, 0]),
        Patch(name: "blue", inputRGB8: [0, 0, 255]),
        Patch(name: "gray-4", inputRGB8: [4, 4, 4]),
    ]

    private static func encode(_ words: [[UInt16]]) -> Data {
        var bytes = Data(capacity: sampleCount * 3 * MemoryLayout<UInt16>.size)
        for channel in words {
            for word in channel {
                bytes.append(UInt8(truncatingIfNeeded: word))
                bytes.append(UInt8(word >> 8))
            }
        }
        return bytes
    }

    private static func fixtures() throws -> [String: Data] {
        var files: [String: Data] = [:]
        let metadata = try ramps().map { ramp in
            let words = ramp.words()
            files[ramp.file] = encode(words)
            return RampMetadata(
                name: ramp.name, file: ramp.file,
                source: ramp.extreme ? "synthetic step" : "GammaTableComposer",
                intensity: ramp.extreme ? nil : Double(ramp.intensity),
                whitepoint: ramp.extreme ? nil : Double(ramp.whitepoint),
                invert: ramp.invert,
                patchTargets: patches.map { patch in
                    PatchTarget(name: patch.name,
                                outputRGB16: zip(words, patch.inputRGB8).map { $0.0[$0.1] })
                })
        }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        var manifest = try encoder.encode(Manifest(patches: patches, ramps: metadata))
        manifest.append(0x0A)
        files["manifest.json"] = manifest
        return files
    }

    @Test func exportsStageZeroARamps() throws {
        let files = try Self.fixtures()
        #expect(try Self.fixtures() == files)
        #expect(files.filter { $0.key.hasSuffix(".ramp") }.count == Preset.defaults.count + 6)
        for (name, bytes) in files where name.hasSuffix(".ramp") {
            #expect(bytes.count == 1536)
        }

        let identity = try #require(files["identity.ramp"])
        #expect(identity == files["day.ramp"])
        #expect(Array(identity[256..<260]) == [128, 128, 129, 129])
        let inverse = try #require(files["invert.ramp"])
        #expect(Array(inverse.prefix(6)) == [255, 255, 254, 254, 253, 253])
        #expect(Array(inverse.suffix(2)) == [0, 0])

        let ramps = try Self.ramps()
        let late = try #require(ramps.first { $0.name == "late" }).words()
        let minimum = try #require(ramps.first { $0.name == "minimum-white-point" }).words()
        let invertLate = try #require(ramps.first { $0.name == "invert-late" }).words()
        let pureRed = try #require(files["pure-red.ramp"])
        #expect(pureRed.prefix(512) == identity.prefix(512))
        #expect(pureRed.suffix(1024).allSatisfy { $0 == 0 })
        #expect(late[0].last == 19_824)
        #expect(late[1...].joined().allSatisfy { $0 == 0 })
        #expect(minimum.map { $0.last } == [16_384, 16_384, 16_384])
        #expect(invertLate[0].first == late[0].last)
        #expect(invertLate[0].last == 0)
        let extreme = try #require(files["extreme.ramp"])
        #expect(Array(extreme[254..<258]) == [0, 0, 255, 255])

        guard let outputPath = ProcessInfo.processInfo.environment["REDLIGHT_WINDOWS_RAMP_FIXTURES"],
              !outputPath.isEmpty else { return }
        let output = URL(fileURLWithPath: outputPath, isDirectory: true)
        try FileManager.default.createDirectory(at: output, withIntermediateDirectories: true)
        for (name, bytes) in files {
            try bytes.write(to: output.appendingPathComponent(name), options: .atomic)
        }
    }
}
