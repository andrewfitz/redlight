import AppKit
import Foundation
import ServiceManagement
import Testing
@testable import Redlight

@Suite struct AppLifecycleTests {
    /// `DisplaySessionRecovery` calls `synchronize()`, which writes a real plist. The
    /// registry keeps it out of ~/Library/Preferences.
    func withFreshDefaults(_ body: (UserDefaults) -> Void) {
        let registry = TestDefaultsRegistry()
        withExtendedLifetime(registry) {
            body(registry.makeDefaults(prefix: "RedlightLifecycleTests"))
        }
    }

    @Test func cleanSessionDoesNotTriggerRecoveryButUncleanSessionDoes() {
        withFreshDefaults { defaults in
            var restoreCount = 0

            DisplaySessionRecovery.begin(defaults: defaults) { restoreCount += 1 }
            #expect(restoreCount == 0)       // first launch has nothing stale to recover
            DisplaySessionRecovery.finish(defaults: defaults)

            DisplaySessionRecovery.begin(defaults: defaults) { restoreCount += 1 }
            #expect(restoreCount == 0)       // previous session exited cleanly

            // Beginning again without `finish` simulates a crash/kill during the prior session.
            DisplaySessionRecovery.begin(defaults: defaults) { restoreCount += 1 }
            #expect(restoreCount == 1)
        }
    }

    @Test @MainActor func pendingLoginItemApprovalStillCountsAsRegistered() {
        #expect(LaunchAtLogin.isRegistered(.enabled))
        #expect(LaunchAtLogin.isRegistered(.requiresApproval))
        #expect(!LaunchAtLogin.isRegistered(.notRegistered))
        #expect(!LaunchAtLogin.isRegistered(.notFound))
    }

    /// Start at login is switched on for a new install in Applications, and for nothing else.
    @Test @MainActor func startAtLoginIsOnlyForANewInstallInApplications() {
        let registry = TestDefaultsRegistry()
        let defaults = registry.makeDefaults()
        #expect(LaunchAtLogin.isFreshInstall(defaults))
        // Another app's or the system's settings do not count; any of Redlight's does.
        defaults.set(true, forKey: "SUEnableAutomaticChecks")
        #expect(LaunchAtLogin.isFreshInstall(defaults))
        defaults.set(true, forKey: "redlight.adaptiveEnabled")
        #expect(!LaunchAtLogin.isFreshInstall(defaults))

        let home = FileManager.default.homeDirectoryForCurrentUser
        #expect(LaunchAtLogin.isInApplications(URL(fileURLWithPath: "/Applications/Redlight.app")))
        #expect(LaunchAtLogin.isInApplications(home.appendingPathComponent("Applications/Redlight.app")))
        #expect(!LaunchAtLogin.isInApplications(home.appendingPathComponent("Projects/redlight/Redlight.app")))
        #expect(!LaunchAtLogin.isInApplications(URL(fileURLWithPath: "/Volumes/Redlight/Redlight.app")))
        #expect(!LaunchAtLogin.isInApplications(URL(fileURLWithPath: "/ApplicationsOld/Redlight.app")))
    }

    @Test @MainActor func terminationNotificationAndRunLoopExitFinishTheSessionOnce() {
        let original = AppDelegate.finishDisplaySession
        defer { AppDelegate.finishDisplaySession = original }
        var finishes = 0
        AppDelegate.finishDisplaySession = { finishes += 1 }
        AppDelegate().applicationWillTerminate(Notification(name: NSApplication.willTerminateNotification))
        AppDelegate.finishSessionIfNeeded()
        #expect(finishes == 1)
    }

    @Test @MainActor func aFreeUpdaterChecksAtOnce() {
        var checks = 0
        let pending = PendingUpdateCheck(canCheck: { true }, check: { checks += 1 },
                                         nextTurn: { _ in Issue.record("A free updater needs no later turn") })
        pending.request()
        #expect(checks == 1 && !pending.hasPendingCheck)
    }

    /// Sparkle ignores a check asked for during one of its own sessions; the request is held
    /// and made once, a turn after Sparkle says it can check, and only if it still can.
    @Test @MainActor func aCheckAskedForWhileTheUpdaterIsBusyIsMadeOnceItIsFree() {
        // A box: the closure that reads it is the main actor's, and so sendable.
        @MainActor final class Sparkle { var canCheck = false }
        let sparkle = Sparkle()
        var checks = 0
        var turns: [@MainActor @Sendable () -> Void] = []
        let pending = PendingUpdateCheck(canCheck: { sparkle.canCheck }, check: { checks += 1 },
                                         nextTurn: { turns.append($0) })
        func runTurns() {
            let due = turns
            turns.removeAll()
            for turn in due { turn() }
        }

        pending.request()
        pending.request()                       // asked twice, still one check
        #expect(checks == 0 && pending.hasPendingCheck)

        // Sparkle says it can check, but before the turn is over it is busy again.
        sparkle.canCheck = true
        pending.availabilityChanged()
        #expect(checks == 0, "never in the same turn Sparkle raises it")
        sparkle.canCheck = false
        pending.availabilityChanged()
        runTurns()
        #expect(checks == 0 && pending.hasPendingCheck)

        sparkle.canCheck = true
        pending.availabilityChanged()
        pending.availabilityChanged()           // a repeated notice is the same chance
        runTurns()
        #expect(checks == 1 && !pending.hasPendingCheck)

        // Nothing held, nothing made the next time it frees up.
        sparkle.canCheck = false
        pending.availabilityChanged()
        sparkle.canCheck = true
        pending.availabilityChanged()
        runTurns()
        #expect(checks == 1)
    }

    @Test @MainActor func terminationCoordinatorDefersOnceAndRepliesOnce() {
        let coordinator = TerminationCoordinator()
        var prepareCount = 0
        var replyCount = 0
        var pendingCompletion: (() -> Void)?
        let prepare: TerminationCoordinator.Prepare = { completion in
            prepareCount += 1
            pendingCompletion = completion
        }

        let first = coordinator.request(prepare: prepare) { replyCount += 1 }
        let repeated = coordinator.request(prepare: prepare) { replyCount += 1 }
        #expect(first == .terminateLater)
        #expect(repeated == .terminateLater)
        #expect(prepareCount == 1)
        #expect(replyCount == 0)

        pendingCompletion?()
        pendingCompletion?()                    // a bad duplicate callback is harmless
        #expect(replyCount == 1)

        let approved = coordinator.request(prepare: prepare) { replyCount += 1 }
        #expect(approved == .terminateNow)
        #expect(prepareCount == 1)
        #expect(replyCount == 1)

        let noOpCoordinator = TerminationCoordinator()
        var noOpReplyCount = 0
        let noOp = noOpCoordinator.request(prepare: { $0() }) {
            noOpReplyCount += 1
        }
        #expect(noOp == .terminateNow)
        #expect(noOpReplyCount == 0)             // no reply is needed before returning now
    }
}
