import SwiftUI
import ServiceManagement
import CoreGraphics

/// A small crash/sudden-termination guard around gamma-table ownership. A process that did
/// not mark its previous session clean may have left Redlight's LUT installed; restore
/// ColorSync before `DisplayManager` gets a chance to snapshot that stale LUT as "original."
enum DisplaySessionRecovery {
    static let cleanExitKey = "redlight.previousSessionExitedCleanly"

    static func begin(
        defaults: UserDefaults = .standard,
        restore: () -> Void = { CGDisplayRestoreColorSyncSettings() }
    ) {
        if defaults.object(forKey: cleanExitKey) != nil,
           !defaults.bool(forKey: cleanExitKey) {
            restore()
        }
        defaults.set(false, forKey: cleanExitKey)
        defaults.synchronize()
    }

    static func finish(defaults: UserDefaults = .standard) {
        defaults.set(true, forKey: cleanExitKey)
        defaults.synchronize()
    }
}

/// Launch-at-login state, backed by `SMAppService.mainApp`. On for a new install: the first
/// launch of a copy in Applications, with no Redlight settings saved before, registers it.
/// Otherwise registration only ever follows the user's toggle, so switching it off sticks and
/// an existing install keeps what it has.
@MainActor
@Observable
final class LaunchAtLogin {
    var isEnabled: Bool {
        didSet {
            guard !isSyncing else { return }
            let status = service.status
            guard isEnabled != Self.isRegistered(status) else {
                requiresApproval = status == .requiresApproval
                lastRefresh = ProcessInfo.processInfo.systemUptime
                return
            }
            do {
                if isEnabled { try service.register() }
                else { try service.unregister() }
            } catch {
                // Typical when running unbundled (`swift run`) or from outside /Applications.
                // The toggle snaps back via refresh(); leave a trace of why.
                NSLog("Redlight: login item %@ failed: %@",
                      isEnabled ? "register" : "unregister", String(describing: error))
            }
            refresh()  // reflect the actual system state, including registration failures
        }
    }
    private(set) var requiresApproval: Bool
    @ObservationIgnored private let service: SMAppService
    @ObservationIgnored private var isSyncing = false
    @ObservationIgnored private var lastRefresh: TimeInterval

    init(service: SMAppService = .mainApp) {
        self.service = service
        let status = service.status
        isEnabled = Self.isRegistered(status)
        requiresApproval = status == .requiresApproval
        lastRefresh = ProcessInfo.processInfo.systemUptime
    }

    /// Re-sync with the system (login items can also change in System Settings).
    ///
    /// `SMAppService.status` is a synchronous XPC round trip of about a millisecond.
    /// Every command reply includes it, including each repeat of a held shortcut, so
    /// those callers pass a `maxAge` and reuse a reading that recent.
    func refresh(maxAge: TimeInterval = 0) {
        let now = ProcessInfo.processInfo.systemUptime
        if maxAge > 0, now - lastRefresh < maxAge { return }
        lastRefresh = now
        isSyncing = true
        defer { isSyncing = false }
        let status = service.status
        // @Observable notifies on every write, equal or not; an open popover would
        // otherwise re-render on each command.
        let registered = Self.isRegistered(status)
        if isEnabled != registered { isEnabled = registered }
        let needsApproval = status == .requiresApproval
        if requiresApproval != needsApproval { requiresApproval = needsApproval }
    }

    func openSystemSettings() {
        SMAppService.openSystemSettingsLoginItems()
    }

    /// Switches it on for a new install, once. See the type's note.
    func turnOnForNewInstall(isFreshInstall: Bool, bundleURL: URL = Bundle.main.bundleURL) {
        guard isFreshInstall, Self.isInApplications(bundleURL), !isEnabled else { return }
        isEnabled = true
    }

    /// Nothing of Redlight's saved yet. Asked before anything at launch writes a setting.
    static func isFreshInstall(_ defaults: UserDefaults) -> Bool {
        !defaults.dictionaryRepresentation().keys.contains { $0.hasPrefix("redlight.") }
    }

    /// A copy in /Applications or ~/Applications. A build run from anywhere else, or the disk
    /// image, is not made a login item: it would be that copy that opens at login.
    static func isInApplications(_ bundleURL: URL) -> Bool {
        let path = bundleURL.standardizedFileURL.path
        let home = FileManager.default.homeDirectoryForCurrentUser.standardizedFileURL.path
        return ["/Applications/", home + "/Applications/"].contains { path.hasPrefix($0) }
    }

    static func isRegistered(_ status: SMAppService.Status) -> Bool {
        switch status {
        case .enabled, .requiresApproval: true
        case .notRegistered, .notFound: false
        @unknown default: false
        }
    }
}

@MainActor
final class TerminationCoordinator {
    typealias Prepare = (@escaping () -> Void) -> Void

    private var isWaiting = false
    private var isApproved = false

    func request(
        prepare: Prepare,
        reply: @escaping () -> Void
    ) -> NSApplication.TerminateReply {
        if isApproved { return .terminateNow }
        if isWaiting { return .terminateLater }

        isWaiting = true
        var isPreparing = true
        var completedSynchronously = false
        prepare { [weak self] in
            guard let self, !self.isApproved else { return }
            if isPreparing {
                completedSynchronously = true
            } else {
                self.isApproved = true
                reply()
            }
        }
        isPreparing = false
        if completedSynchronously {
            isApproved = true
            return .terminateNow
        }
        return .terminateLater
    }
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    /// Reserved by the entry point before recovery or SwiftUI initialization.
    static var commandServer: CommandServer?
    static var prepareForTermination: TerminationCoordinator.Prepare?
    static var finishDisplaySession: (() -> Void)?
    /// Set during startup; the status item can only be created once AppKit is up.
    static var makeStatusItem: (() -> StatusItemController)?
    /// Retained for the app's lifetime; it owns the registered global hotkeys.
    static var shortcuts: ShortcutController?

    private let termination = TerminationCoordinator()
    private var statusItem: StatusItemController?

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApplication.shared.setActivationPolicy(.accessory)
        statusItem = Self.makeStatusItem?()
        _ = Updater.shared  // starts Sparkle's scheduled background checks
        NightShiftGuard.shared.connect(SystemNightShift())
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard let prepare = Self.prepareForTermination else { return .terminateNow }
        return termination.request(prepare: prepare) { [weak sender] in
            sender?.reply(toApplicationShouldTerminate: true)
        }
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        for url in urls {
            if !ControlHandoff.shared.handle(url: url) {
                NSLog("Redlight: ignoring an unsupported command URL.")
            }
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        // Restore immediately on a normal termination. If the process is killed too
        // abruptly for this callback, DisplaySessionRecovery repairs it next launch.
        Self.finishSessionIfNeeded()
    }

    static func finishSessionIfNeeded() {
        let finish = finishDisplaySession
        finishDisplaySession = nil
        finish?()
    }
}

/// AppKit owns the accessory app lifecycle as well as its menu bar UI. A placeholder
/// SwiftUI Settings scene would create a settings window when Sparkle activates the app.
@MainActor
enum RedlightApp {
    static func main() {
        let application = NSApplication.shared
        let delegate = AppDelegate()
        application.delegate = delegate
        application.setActivationPolicy(.accessory)
        configureServices()
        withExtendedLifetime(delegate) { application.run() }
        // NSApplication.stop can return from run() without a termination notification.
        AppDelegate.finishSessionIfNeeded()
    }

    private static func configureServices() {
        // Before anything below writes a setting.
        let isFreshInstall = LaunchAtLogin.isFreshInstall(.standard)
        // Must run before DisplayManager enumerates displays and captures gamma tables.
        DisplaySessionRecovery.begin()
        // Decided before the manager exists, so the rule of an app already in front at launch
        // is the first thing shown, instead of fading in after the tint.
        let appRules = AppRulesController()
        let manager = DisplayManager(
            activeApp: appRules.activeApp,
            locationPromptActivation: {},
            controlDefaults: UserDefaults(suiteName: RedlightControlPreferences.domain),
            onMasterStateChange: { _ in reloadRedlightControls() }
        )
        AppDelegate.finishDisplaySession = {
            manager.restoreAllDisplays()
            manager.publishStoppedState()
            DisplaySessionRecovery.finish()
        }
        appRules.onChange = { [weak manager] in manager?.setActiveApp($0) }
        let launchAtLogin = LaunchAtLogin()
        launchAtLogin.turnOnForNewInstall(isFreshInstall: isFreshInstall)
        let handler = CommandHandler(manager: manager, services: CommandServices(
            appearance: { AppearanceController.shared.isDark },
            refreshAppearance: { AppearanceController.shared.refresh() },
            setAppearance: { try AppearanceController.shared.setDark($0) },
            login: {
                launchAtLogin.refresh(maxAge: 1)
                return Status.Login(enabled: launchAtLogin.isEnabled,
                                    requiresApproval: launchAtLogin.requiresApproval)
            },
            setLogin: { launchAtLogin.isEnabled = $0 },
            update: { Updater.shared.checkForUpdates() },
            quit: { NSApplication.shared.terminate(nil) },
            version: { AboutInfo.version() },
            // A busy updater is not an unavailable one: Updater holds the check until it is free.
            canUpdate: { Updater.shared.isAvailable },
            appRules: { appRules.statusRules },
            changeApps: { try appRules.apply($0) }
        ))
        do {
            guard let server = AppDelegate.commandServer else {
                throw CommandError.system("The Redlight command port was not reserved before startup.")
            }
            try server.installHandler { try handler.execute($0) }
        } catch {
            // A failed startup must restore gamma and the recovery marker before exiting.
            AppDelegate.finishSessionIfNeeded()
            NSLog("Redlight: command server startup failed: %@", error.localizedDescription)
            exit(2)
        }
        IntentBridge.install(execute: { try handler.execute($0) }, snapshot: { handler.snapshot() })
        let shortcutStore = ShortcutStore()
        AppDelegate.shortcuts = ShortcutController(
            store: shortcutStore, manager: manager, execute: { try handler.execute($0) })
        let shortcutsWindow = ShortcutsWindowController(store: shortcutStore)
        let installer = CLIInstaller()
        installer.installSilentlyIfPossible()
        AppDelegate.prepareForTermination = { completion in
            manager.beginTerminationFade(completion: completion)
        }
        AppDelegate.makeStatusItem = {
            StatusItemController(iconLevel: {
                // The colour temp the displays are heading for, an app's Hold or Shift included.
                MenuBarIcon.Level(isActive: manager.isAnyActive, showsTint: manager.isTintShowing,
                                  intensity: manager.effectiveTarget.intensity)
            }, isPeeking: { manager.isPeekShowing }) {
                MenuBarView(manager: manager, launchAtLogin: launchAtLogin, handler: handler,
                            openShortcuts: { shortcutsWindow.show() }, apps: appRules)
                    // The password prompt runs out of process; the main thread stays free while
                    // it is up. Not `.task`, which a closing popover would cancel.
                    .onAppear { Task { await installer.offerPrivilegedInstallOnPopoverOpen() } }
            }
        }
    }
}
