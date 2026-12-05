import AppKit
import Sparkle

/// Sparkle auto-updates. The feed (`SUFeedURL`) and EdDSA public key (`SUPublicEDKey`) live
/// in the Info.plist written by `build.sh`; the appcast is attached to each GitHub release.
/// Unbundled runs (`swift run`) have neither key, so the updater stays off there.
///
/// Redlight is an accessory app, so a scheduled check's alert opens behind whatever app is
/// in front. Gentle reminders: Sparkle still shows that alert, and `hasPendingUpdate` lets
/// the popover flag the Updates button until the user looks at it.
@MainActor
@Observable
final class Updater: NSObject, SPUStandardUserDriverDelegate {
    static let shared = Updater()

    private(set) var hasPendingUpdate = false
    private(set) var canCheckForUpdates = false
    /// Sparkle's own setting, kept by Sparkle in the app's defaults: new versions are
    /// downloaded in the background and installed when the app next quits, without asking.
    /// On until the user switches it off: `SUAutomaticallyUpdate` in the Info.plist that
    /// `build.sh` writes is its initial value, which Sparkle ignores where it is not allowed.
    private(set) var updatesAutomatically = false
    /// False where that setting cannot be turned on: automatic checks are off.
    private(set) var canUpdateAutomatically = false
    @ObservationIgnored private var controller: SPUStandardUpdaterController?
    @ObservationIgnored private var availabilityObservation: NSKeyValueObservation?
    @ObservationIgnored private var automaticObservations: [NSKeyValueObservation] = []

    private override init() {
        super.init()
        guard Bundle.main.object(forInfoDictionaryKey: "SUFeedURL") != nil else { return }
        let controller = SPUStandardUpdaterController(
            startingUpdater: true, updaterDelegate: nil, userDriverDelegate: self)
        self.controller = controller
        availabilityObservation = controller.updater.observe(\.canCheckForUpdates, options: [.initial, .new]) {
            [weak self] updater, _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.canCheckForUpdates = updater.canCheckForUpdates
                self.pendingCheck.availabilityChanged()
            }
        }
        automaticObservations = [
            controller.updater.observe(\.automaticallyDownloadsUpdates, options: [.initial, .new]) {
                [weak self] updater, _ in
                MainActor.assumeIsolated { self?.updatesAutomatically = updater.automaticallyDownloadsUpdates }
            },
            controller.updater.observe(\.allowsAutomaticUpdates, options: [.initial, .new]) {
                [weak self] updater, _ in
                MainActor.assumeIsolated { self?.canUpdateAutomatically = updater.allowsAutomaticUpdates }
            },
        ]
    }

    /// Only ever called for the user's own choice: Sparkle remembers it.
    func setUpdatesAutomatically(_ on: Bool) {
        guard let updater = controller?.updater, updater.automaticallyDownloadsUpdates != on else { return }
        updater.automaticallyDownloadsUpdates = on
    }

    var isAvailable: Bool { controller != nil }

    /// A check asked for while Sparkle is busy with one of its own, such as the scheduling
    /// probe it starts just after launch, is made once Sparkle is free instead of dropped.
    @ObservationIgnored private lazy var pendingCheck = PendingUpdateCheck(
        canCheck: { [unowned self] in canCheckForUpdates },
        check: { [unowned self] in
            // Accessory app: bring Sparkle's window to the front instead of behind other apps.
            NSApplication.shared.activate()
            controller?.checkForUpdates(nil)
        })

    func checkForUpdates() {
        guard isAvailable else { return }
        pendingCheck.request()
    }

    // MARK: - SPUStandardUserDriverDelegate

    nonisolated var supportsGentleScheduledUpdateReminders: Bool { true }

    nonisolated func standardUserDriverWillHandleShowingUpdate(
        _ handleShowingUpdate: Bool, forUpdate update: SUAppcastItem, state: SPUUserUpdateState
    ) {
        let scheduled = !state.userInitiated
        MainActor.assumeIsolated { if scheduled { hasPendingUpdate = true } }
    }

    nonisolated func standardUserDriverDidReceiveUserAttention(forUpdate update: SUAppcastItem) {
        MainActor.assumeIsolated { hasPendingUpdate = false }
    }

    nonisolated func standardUserDriverWillFinishUpdateSession() {
        MainActor.assumeIsolated { hasPendingUpdate = false }
    }
}

/// Holds one requested update check until Sparkle can take it. Sparkle ignores a check asked
/// for while a session is under way (`-[SPUUpdater checkForUpdates]` logs and returns), and
/// `canCheckForUpdates` is false for exactly that time, so a check is made now if it can be and
/// otherwise once it goes true. Requests made while one is held are the same request.
@MainActor
final class PendingUpdateCheck {
    private var isPending = false
    private let canCheck: @MainActor () -> Bool
    private let check: @MainActor () -> Void
    private let nextTurn: (@escaping @MainActor @Sendable () -> Void) -> Void

    init(canCheck: @escaping @MainActor () -> Bool,
         check: @escaping @MainActor () -> Void,
         nextTurn: @escaping (@escaping @MainActor @Sendable () -> Void) -> Void = { action in
             DispatchQueue.main.async { action() }
         }) {
        self.canCheck = canCheck
        self.check = check
        self.nextTurn = nextTurn
    }

    var hasPendingCheck: Bool { isPending }

    func request() {
        guard canCheck() else {
            isPending = true
            return
        }
        isPending = false
        check()
    }

    /// Called whenever `canCheckForUpdates` changes. After its launch probe Sparkle raises it a
    /// moment before it marks the session over, and may start a background check in that same
    /// turn, so the held check waits a turn of the main queue and looks again.
    func availabilityChanged() {
        guard isPending, canCheck() else { return }
        nextTurn { [weak self] in
            guard let self, isPending, canCheck() else { return }
            request()
        }
    }
}
