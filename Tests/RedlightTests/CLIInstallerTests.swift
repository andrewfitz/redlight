import Foundation
import Testing
@testable import Redlight

@Suite @MainActor struct CLIInstallerTests {
    private let executable = "/Applications/Redlight.app/Contents/MacOS/Redlight"
    private let home = "/Users/test"

    private let defaultsRegistry = TestDefaultsRegistry()

    private func preferences() -> UserDefaults {
        defaultsRegistry.makeDefaults(prefix: "CLIInstallerTests")
    }

    @Test func acceptsOnlyInstalledAppLocations() {
        let accepted = [
            executable,
            "/Applications/Utilities/Redlight.app/Contents/MacOS/Redlight",
            "/Users/test/Applications/Redlight.app/Contents/MacOS/Redlight",
            "/Users/test/Applications/A 'quoted' folder/Redlight.app/Contents/MacOS/Redlight",
        ]
        let rejected = [
            "/Volumes/Redlight/Redlight.app/Contents/MacOS/Redlight",
            "/Users/test/Downloads/Redlight.app/Contents/MacOS/Redlight",
            "/private/var/folders/a/AppTranslocation/uuid/d/Redlight.app/Contents/MacOS/Redlight",
            "/Applications/AppTranslocation/Redlight.app/Contents/MacOS/Redlight",
            "/ApplicationsFake/Redlight.app/Contents/MacOS/Redlight",
            "/Applications/Other.app/Contents/MacOS/Redlight",
            "/Applications/Redlight.app/Contents/MacOS/redlight",
            "/Applications/../Volumes/Redlight/Redlight.app/Contents/MacOS/Redlight",
            "/Users/test/.Trash/Redlight.app/Contents/MacOS/Redlight",
            "/Users/test/Code/redlight/.build/debug/Redlight",
        ]
        for path in accepted { #expect(CLIInstaller.isSafeLocation(path, homeDirectory: home)) }
        for path in rejected { #expect(!CLIInstaller.isSafeLocation(path, homeDirectory: home)) }
    }

    @Test func refusesApplicationsLinkWhoseRealTargetIsOnMountedVolume() async {
        let fileSystem = FakeCLIInstallerFileSystem()
        fileSystem.resolvedPath = "/Volumes/Redlight/Redlight.app/Contents/MacOS/Redlight"
        fileSystem.writable = ["/opt/homebrew/bin"]
        var prompts = 0
        let installer = CLIInstaller(executablePath: executable, homeDirectory: home,
                                     fileSystem: fileSystem, defaults: preferences()) { _ in
            prompts += 1
            return .success
        }
        #expect(installer.installSilentlyIfPossible() == .ineligibleLocation)
        #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == .ineligibleLocation)
        #expect(fileSystem.installs.isEmpty)
        #expect(prompts == 0)
    }

    @Test func nilAndUnbundledExecutablesNeverInstallOrPrompt() async {
        for path in [nil, "/tmp/test/RedlightTests.xctest/Contents/MacOS/RedlightTests"] as [String?] {
            let fileSystem = FakeCLIInstallerFileSystem()
            fileSystem.writable = ["/opt/homebrew/bin", "/usr/local/bin"]
            let installer = CLIInstaller(executablePath: path, fileSystem: fileSystem,
                                         defaults: preferences()) { _ in
                Issue.record("An ineligible test executable must never prompt")
                return .success
            }
            #expect(installer.installSilentlyIfPossible() == .ineligibleLocation)
            #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == .ineligibleLocation)
            #expect(fileSystem.installs.isEmpty)
        }
    }

    @Test func choosesFirstWritableDirectoryAndReadsBackCreatedLink() async {
        for directories in [["/opt/homebrew/bin", "/usr/local/bin"], ["/usr/local/bin"]] {
            let fileSystem = FakeCLIInstallerFileSystem()
            fileSystem.writable = Set(directories)
            let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                         defaults: preferences())
            let path = directories[0] + "/redlight"
            #expect(installer.installSilentlyIfPossible() == .installed(path))
            #expect(fileSystem.entries[path] == .symlink(executable))
            #expect(fileSystem.reads.filter { $0 == path }.count == 2)
            #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == .installed(path))
            #expect(fileSystem.installs.count == 1)
        }
    }

    @Test func repointsAllowedStaleAndDanglingLinks() {
        let oldTargets = [
            "/Users/test/Applications/Redlight.app/Contents/MacOS/Redlight",
            "/Deleted/Redlight.app/Contents/MacOS/Redlight",
            "../../../Applications/Old/Redlight.app/Contents/MacOS/Redlight",
        ]
        for old in oldTargets {
            let fileSystem = FakeCLIInstallerFileSystem()
            fileSystem.writable = ["/usr/local/bin"]
            fileSystem.entries["/usr/local/bin/redlight"] = .symlink(old)
            let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                         defaults: preferences())
            #expect(installer.installSilentlyIfPossible() == .installed("/usr/local/bin/redlight"))
            #expect(fileSystem.installs.first?.replacing == old)
            #expect(fileSystem.entries["/usr/local/bin/redlight"] == .symlink(executable))
        }
    }

    @Test func doesNotRewriteCurrentLinkIncludingRelativeTarget() {
        for target in [executable, "../../../Applications/Redlight.app/Contents/MacOS/Redlight"] {
            let fileSystem = FakeCLIInstallerFileSystem()
            fileSystem.writable = ["/usr/local/bin"]
            fileSystem.entries["/usr/local/bin/redlight"] = .symlink(target)
            let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                         defaults: preferences())
            #expect(installer.installSilentlyIfPossible() == .alreadyInstalled("/usr/local/bin/redlight"))
            #expect(fileSystem.installs.isEmpty)
        }
    }

    @Test func conflictsArePreservedAndNeverPrompted() async {
        for conflict in [CLIPathEntry.other, .symlink("/usr/local/bin/other"),
                         .symlink("/Deleted/Other.app/Contents/MacOS/Redlight")] {
            for writable in [Set(["/usr/local/bin"]), Set<String>()] {
                let fileSystem = FakeCLIInstallerFileSystem()
                fileSystem.writable = writable
                fileSystem.entries["/usr/local/bin/redlight"] = conflict
                let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                             defaults: preferences()) { _ in
                    Issue.record("A conflicting file must never cause a privileged operation")
                    return .success
                }
                if writable.isEmpty {
                    #expect(installer.installSilentlyIfPossible() == .requiresPrivileges)
                } else {
                    #expect(installer.installSilentlyIfPossible() == .conflict("/usr/local/bin/redlight"))
                }
                #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == .conflict("/usr/local/bin/redlight"))
                #expect(fileSystem.entries["/usr/local/bin/redlight"] == conflict)
                #expect(fileSystem.installs.isEmpty)
            }
        }
    }

    @Test func doesNotMaskHomebrewConflictByCreatingSecondLink() {
        let fileSystem = FakeCLIInstallerFileSystem()
        fileSystem.writable = ["/opt/homebrew/bin", "/usr/local/bin"]
        fileSystem.entries["/opt/homebrew/bin/redlight"] = .other
        let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                     defaults: preferences())
        #expect(installer.installSilentlyIfPossible() == .conflict("/opt/homebrew/bin/redlight"))
        #expect(fileSystem.installs.isEmpty)
    }

    @Test func readOnlyHomebrewEntryPreventsCreatingAShadowedCommand() async {
        let path = "/opt/homebrew/bin/redlight"
        for writable in [Set<String>(), ["/usr/local/bin"]] {
            for entry in [CLIPathEntry.other, .symlink(executable)] {
                let fileSystem = FakeCLIInstallerFileSystem()
                fileSystem.writable = writable
                fileSystem.entries[path] = entry
                let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                             defaults: preferences()) { _ in
                    Issue.record("An existing Homebrew entry must avoid prompting")
                    return .cancelled
                }
                let expected: CLIInstallationResult = entry == .other ? .conflict(path) : .alreadyInstalled(path)
                #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == expected)
                #expect(fileSystem.installs.isEmpty)
            }
        }
    }

    @Test func silentFailureAndBadReadbackAreReportedWithoutRetrying() async {
        for failByThrowing in [true, false] {
            let fileSystem = FakeCLIInstallerFileSystem()
            fileSystem.writable = ["/usr/local/bin"]
            fileSystem.failInstall = failByThrowing
            fileSystem.badReadback = !failByThrowing
            let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                         defaults: preferences())
            guard case .failed = installer.installSilentlyIfPossible() else {
                Issue.record("Expected an installation failure")
                return
            }
            _ = installer.installSilentlyIfPossible()
            _ = await installer.offerPrivilegedInstallOnPopoverOpen()
            #expect(fileSystem.installs.count == 1)
        }
    }

    @Test func promptsOnlyOnPopoverAndVerifiesPrivilegedSuccess() async {
        let fileSystem = FakeCLIInstallerFileSystem()
        let defaults = preferences()
        var prompts = 0
        let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                     defaults: defaults) { source in
            prompts += 1
            #expect(source.hasPrefix("do shell script "))
            #expect(source.hasSuffix(" with administrator privileges"))
            #expect(!source.contains("ln -sf"))
            fileSystem.entries["/usr/local/bin/redlight"] = .symlink(executable)
            return .success
        }
        #expect(installer.installSilentlyIfPossible() == .requiresPrivileges)
        #expect(prompts == 0)
        #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == .installed("/usr/local/bin/redlight"))
        #expect(defaults.bool(forKey: CLIInstaller.attemptedKey))
        #expect(!defaults.bool(forKey: CLIInstaller.declinedKey))
        _ = await installer.offerPrivilegedInstallOnPopoverOpen()
        #expect(prompts == 1)
    }

    @Test func thePromptIsAwaitedOffTheMainActorAndASecondOpenWaitsForIt() async throws {
        let fileSystem = FakeCLIInstallerFileSystem()
        let defaults = preferences()
        var prompts = 0
        var answer: CheckedContinuation<CLIPrivilegedResult, Never>?
        let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                     defaults: defaults) { _ in
            prompts += 1
            #expect(defaults.bool(forKey: CLIInstaller.attemptedKey), "the attempt is kept before asking")
            return await withCheckedContinuation { answer = $0 }
        }
        let first = Task { await installer.offerPrivilegedInstallOnPopoverOpen() }
        for _ in 0..<1_000 where answer == nil { await Task.yield() }
        // The password prompt is up, and this test is running on the main actor beside it.
        let prompt = try #require(answer)
        #expect(installer.lastResult == .requiresPrivileges)

        let second = Task { await installer.offerPrivilegedInstallOnPopoverOpen() }
        for _ in 0..<100 { await Task.yield() }
        #expect(prompts == 1)

        fileSystem.entries["/usr/local/bin/redlight"] = .symlink(executable)
        prompt.resume(returning: .success)
        #expect(await first.value == .installed("/usr/local/bin/redlight"))
        #expect(await second.value == .installed("/usr/local/bin/redlight"))
        #expect(installer.lastResult == .installed("/usr/local/bin/redlight"))
        #expect(prompts == 1)
    }

    /// The prompt now runs in osascript, which reports failure on standard error rather
    /// than in an error dictionary. These are its words for each outcome.
    @Test func osascriptOutcomesMapAsTheInProcessScriptsDid() {
        #expect(CLIInstaller.privilegedResult(status: 0, errorOutput: "") == .success)
        #expect(CLIInstaller.privilegedResult(
            status: 1, errorOutput: "0:17: execution error: User canceled. (-128)\n") == .cancelled)
        #expect(CLIInstaller.privilegedResult(
            status: 1, errorOutput: "0:38: execution error: Could not create the redlight link. (1)\n")
            == .failed("Could not create the redlight link."))
        #expect(CLIInstaller.privilegedResult(
            status: 1, errorOutput: "6:12: execution error: The administrator user name or password was incorrect. (-60007)")
            == .failed("The administrator user name or password was incorrect."))
        #expect(CLIInstaller.privilegedResult(status: 1, errorOutput: "") == .failed("CLI installation failed."))
    }

    /// The real osascript, with scripts that ask for nothing and change nothing: the process
    /// is run and read, and its own words for a cancel and an error map as above.
    @Test func theRealOsascriptReportsSuccessCancelAndFailure() async {
        #expect(await CLIInstaller.executePrivileged("return 1") == .success)
        #expect(await CLIInstaller.executePrivileged("error number -128") == .cancelled)
        #expect(await CLIInstaller.executePrivileged("error \"No link.\" number 42") == .failed("No link."))
    }

    @Test func cancellationIsRememberedAcrossNewInstallerInstances() async {
        let fileSystem = FakeCLIInstallerFileSystem()
        let defaults = preferences()
        var prompts = 0
        let first = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                 defaults: defaults) { _ in
            prompts += 1
            return .cancelled
        }
        #expect(await first.offerPrivilegedInstallOnPopoverOpen() == .declined)
        #expect(defaults.bool(forKey: CLIInstaller.declinedKey))
        let second = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                  defaults: defaults) { _ in
            prompts += 1
            return .success
        }
        #expect(await second.offerPrivilegedInstallOnPopoverOpen() == .declined)
        #expect(prompts == 1)
    }

    @Test func failedAdminScriptAndReadbackNeverCauseAnotherPrompt() async {
        for reportsSuccess in [true, false] {
            let fileSystem = FakeCLIInstallerFileSystem()
            let defaults = preferences()
            var prompts = 0
            let first = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                     defaults: defaults) { _ in
                prompts += 1
                return reportsSuccess ? .success : .failed("Script failed")
            }
            guard case .failed = await first.offerPrivilegedInstallOnPopoverOpen() else {
                Issue.record("Expected a privileged installation or readback failure")
                return
            }
            _ = await first.offerPrivilegedInstallOnPopoverOpen()
            let second = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                      defaults: defaults) { _ in
                prompts += 1
                return .success
            }
            #expect(await second.offerPrivilegedInstallOnPopoverOpen() == .promptAlreadyAttempted)
            #expect(prompts == 1)
        }
    }

    @Test func newlyWritableDirectoryAvoidsAnUnnecessaryAdminPrompt() async {
        let fileSystem = FakeCLIInstallerFileSystem()
        let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                     defaults: preferences()) { _ in
            Issue.record("A writable directory must avoid prompting")
            return .success
        }
        #expect(installer.installSilentlyIfPossible() == .requiresPrivileges)
        fileSystem.writable = ["/usr/local/bin"]
        #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == .installed("/usr/local/bin/redlight"))
    }

    @Test func workingLinkInReadOnlyHomebrewDirectoryAvoidsAnAdminPrompt() async {
        let fileSystem = FakeCLIInstallerFileSystem()
        let path = "/opt/homebrew/bin/redlight"
        let defaults = preferences()
        fileSystem.entries[path] = .symlink(executable)
        let installer = CLIInstaller(executablePath: executable, fileSystem: fileSystem,
                                     defaults: defaults) { _ in
            Issue.record("A working link must avoid prompting")
            return .cancelled
        }
        #expect(await installer.offerPrivilegedInstallOnPopoverOpen() == .alreadyInstalled(path))
        #expect(fileSystem.installs.isEmpty)
        #expect(!defaults.bool(forKey: CLIInstaller.attemptedKey))
    }

    @Test func shellAndAppleScriptQuotesPreserveUntrustedPathText() {
        #expect(CLIInstaller.shellQuote("a'b") == "'a'\\''b'")
        #expect(CLIInstaller.appleScriptQuote("a\"b\\c\nd") == "\"a\\\"b\\\\c\\nd\"")
        let path = "/Users/test/Applications/a' $(touch injected); \"quoted\"/Redlight.app/Contents/MacOS/Redlight"
        let source = CLIInstaller.privilegedAppleScript(target: path, replacing: nil)
        #expect(source.contains("/usr/bin/osascript -l JavaScript"))
        #expect(source.contains("$(touch injected)"))
        #expect(!source.contains("ln -sf"))
    }

    @Test func realFileSystemPreservesConflictsAndRepointsOnlyExpectedLinks() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("RedlightInstaller-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let fileSystem = LocalCLIInstallerFileSystem()
        let path = root.appendingPathComponent("redlight").path
        let stale = "/Deleted/Redlight.app/Contents/MacOS/Redlight"
        try fileSystem.installLink(at: path, pointingTo: stale, replacing: nil)
        #expect(try fileSystem.entry(at: path) == .symlink(stale))
        try fileSystem.installLink(at: path, pointingTo: executable, replacing: stale)
        #expect(try fileSystem.entry(at: path) == .symlink(executable))
        #expect(throws: (any Error).self) {
            try fileSystem.installLink(at: path, pointingTo: stale, replacing: nil)
        }
        #expect(try fileSystem.entry(at: path) == .symlink(executable))
        #expect(throws: (any Error).self) {
            try fileSystem.installLink(at: path, pointingTo: stale, replacing: "/unexpected")
        }
        try FileManager.default.removeItem(atPath: path)
        try Data("user data".utf8).write(to: URL(fileURLWithPath: path))
        #expect(throws: (any Error).self) {
            try fileSystem.installLink(at: path, pointingTo: executable, replacing: nil)
        }
        #expect(throws: (any Error).self) {
            try fileSystem.installLink(at: path, pointingTo: executable, replacing: stale)
        }
        #expect(try String(contentsOfFile: path, encoding: .utf8) == "user data")
        #expect(try FileManager.default.contentsOfDirectory(atPath: root.path) == ["redlight"])
    }

    @Test func actualInstallerShellPreservesFilesAndTreatsPathsAsLiteralText() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("RedlightInstallerShell-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let path = root.appendingPathComponent("bin/redlight").path
        let literalTarget = root.appendingPathComponent("a' $(touch injected); \"quoted\" 😀/Redlight.app/Contents/MacOS/Redlight").path
        func run(target: String, replacing: String?) async throws -> Int32 {
            let script = CLIInstaller.installationShellScript(target: target, replacing: replacing, path: path)
            return try await runShell(script, in: root)
        }
        #expect(try await run(target: literalTarget, replacing: nil) == 0)
        #expect(try FileManager.default.destinationOfSymbolicLink(atPath: path) == literalTarget)
        #expect(!FileManager.default.fileExists(atPath: root.appendingPathComponent("injected").path))
        #expect(try await run(target: executable, replacing: literalTarget) == 0)
        #expect(try FileManager.default.destinationOfSymbolicLink(atPath: path) == executable)
        #expect(try await run(target: literalTarget, replacing: "/unexpected") != 0)
        #expect(try await run(target: literalTarget, replacing: nil) != 0)
        try FileManager.default.removeItem(atPath: path)
        try Data("keep this file".utf8).write(to: URL(fileURLWithPath: path))
        #expect(try await run(target: executable, replacing: nil) != 0)
        #expect(try await run(target: executable, replacing: literalTarget) != 0)
        #expect(try String(contentsOfFile: path, encoding: .utf8) == "keep this file")
        try FileManager.default.removeItem(atPath: path)
        try FileManager.default.createDirectory(atPath: path, withIntermediateDirectories: false)
        #expect(try await run(target: executable, replacing: nil) != 0)
        #expect(try FileManager.default.contentsOfDirectory(atPath: path).isEmpty)
        try FileManager.default.removeItem(atPath: path)
        let foreignDirectory = root.appendingPathComponent("foreign-directory")
        try FileManager.default.createDirectory(at: foreignDirectory, withIntermediateDirectories: false)
        try FileManager.default.createSymbolicLink(atPath: path, withDestinationPath: foreignDirectory.path)
        #expect(try await run(target: executable, replacing: nil) != 0)
        #expect(try FileManager.default.destinationOfSymbolicLink(atPath: path) == foreignDirectory.path)
        #expect(try FileManager.default.contentsOfDirectory(atPath: foreignDirectory.path).isEmpty)
        #expect(try FileManager.default.contentsOfDirectory(atPath: root.appendingPathComponent("bin").path) == ["redlight"])
    }

    @Test func privilegedRollbackPrimitiveNeverMovesIntoAForeignDirectory() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("RedlightInstallerRollback-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: root) }
        let source = root.appendingPathComponent("previous").path
        let destination = root.appendingPathComponent("redlight").path
        try FileManager.default.createSymbolicLink(atPath: source, withDestinationPath: executable)
        try FileManager.default.createDirectory(atPath: destination, withIntermediateDirectories: false)
        let script = CLIInstaller.exclusiveRenameShellCommand(from: source, to: destination)
        #expect(try await runShell(script, in: root) != 0)
        #expect(try FileManager.default.destinationOfSymbolicLink(atPath: source) == executable)
        #expect(try FileManager.default.contentsOfDirectory(atPath: destination).isEmpty)
    }

    // Transport tests share the main run loop. Leave it free while the shell runs.
    private func runShell(_ script: String, in directory: URL) async throws -> Int32 {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = ["-c", script]
        process.currentDirectoryURL = directory
        process.standardError = FileHandle.nullDevice
        return try await withCheckedThrowingContinuation { continuation in
            process.terminationHandler = { continuation.resume(returning: $0.terminationStatus) }
            do { try process.run() }
            catch { continuation.resume(throwing: error) }
        }
    }
}

private final class FakeCLIInstallerFileSystem: CLIInstallerFileSystem {
    var resolvedPath: String?
    var writable: Set<String> = []
    var entries: [String: CLIPathEntry] = [:]
    var installs: [(path: String, target: String, replacing: String?)] = []
    var reads: [String] = []
    var failInstall = false
    var badReadback = false

    func realPath(_ path: String) throws -> String { resolvedPath ?? path }
    func isWritableDirectory(_ path: String) -> Bool { writable.contains(path) }
    func entry(at path: String) throws -> CLIPathEntry {
        reads.append(path)
        return entries[path] ?? .missing
    }
    func installLink(at path: String, pointingTo target: String, replacing: String?) throws {
        installs.append((path, target, replacing))
        if failInstall { throw NSError(domain: "test", code: 1) }
        if !badReadback { entries[path] = .symlink(target) }
    }
}
