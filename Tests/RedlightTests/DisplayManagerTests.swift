import Testing
import Foundation
import CoreGraphics
import Observation
import RedlightPortable
@testable import Redlight

/// Set from an observation `onChange`, which must be `@Sendable`.
final class ObservationFlag: @unchecked Sendable {
    var fired = false
}

final class MockGammaController: GammaControlling {
    var applyCalls: [(displayID: CGDirectDisplayID, intensity: Float, whitepoint: Float, invert: Bool)] = []
    var restoreCalls: [CGDirectDisplayID] = []
    var restoreAllCount = 0
    var displayChangeCount = 0

    func applyFilter(to displayID: CGDirectDisplayID, intensity: Float, whitepoint: Float, invert: Bool) {
        applyCalls.append((displayID, intensity, whitepoint, invert))
    }

    /// Every call with its saturation, so routing tests can see the grayscale pass.
    var saturationCalls: [(displayID: CGDirectDisplayID, saturation: Float, captureProtected: Bool)] = []

    func applyFilter(
        to displayID: CGDirectDisplayID, intensity: Float, whitepoint: Float,
        invert: Bool, saturation: Float
    ) {
        applyFilter(
            to: displayID, intensity: intensity, whitepoint: whitepoint,
            invert: invert, saturation: saturation, captureProtected: false)
    }

    func applyFilter(
        to displayID: CGDirectDisplayID, intensity: Float, whitepoint: Float,
        invert: Bool, saturation: Float, captureProtected: Bool
    ) {
        saturationCalls.append((displayID, saturation, captureProtected))
        applyFilter(to: displayID, intensity: intensity, whitepoint: whitepoint, invert: invert)
    }

    func restore(_ displayID: CGDirectDisplayID) {
        restoreCalls.append(displayID)
    }

    func restoreAll() {
        restoreAllCount += 1
    }

    func displaysDidChange() {
        displayChangeCount += 1
    }
}

final class FakeLocationProvider: LocationProviding {
    /// The automatic coordinate; assigning `coordinate` sets it, and a manual one wins.
    var automaticCoordinate: (latitude: Double, longitude: Double)?
    var coordinate: (latitude: Double, longitude: Double)? {
        get { manualCoordinate ?? automaticCoordinate }
        set { automaticCoordinate = newValue }
    }
    private(set) var manualCoordinate: (latitude: Double, longitude: Double)?
    var authorization: LocationAuthorization = .authorized
    var onChange: (() -> Void)?
    var automaticIsApproximate = false
    var isApproximate: Bool {
        get { manualCoordinate == nil && automaticIsApproximate }
        set { automaticIsApproximate = newValue }
    }
    /// Counts every call, manual or not, so tests can prove the owner stopped asking.
    var requestCount = 0
    var cancelCount = 0
    func requestWhenInUse() { requestCount += 1 }
    func cancelRequest() { cancelCount += 1 }
    func setManualCoordinate(_ coordinate: (latitude: Double, longitude: Double)?) {
        manualCoordinate = coordinate
        onChange?()
    }
}

/// Core Location hands back the system's last known fix synchronously from the request.
final class ImmediateFixLocationProvider: LocationProviding {
    var coordinate: (latitude: Double, longitude: Double)?
    var authorization: LocationAuthorization = .authorized
    var onChange: (() -> Void)?
    var isApproximate = false
    var pendingFix: (latitude: Double, longitude: Double)?
    private(set) var manualCoordinate: (latitude: Double, longitude: Double)?
    func requestWhenInUse() {
        guard manualCoordinate == nil, let fix = pendingFix else { return }
        pendingFix = nil
        coordinate = fix
        onChange?()
    }
    func cancelRequest() {}
    func setManualCoordinate(_ coordinate: (latitude: Double, longitude: Double)?) {
        manualCoordinate = coordinate
        onChange?()
    }
}

@MainActor @Suite struct DisplayManagerTests {
    let mock = MockGammaController()
    let fakeLocation = FakeLocationProvider()
    let defaultsRegistry = TestDefaultsRegistry()

    func makeManager(
        displayIDs: [CGDirectDisplayID] = [1],
        defaults: UserDefaults? = nil,
        location: LocationProviding? = nil,
        now: @escaping () -> Date = { Date(timeIntervalSince1970: 0) },
        transitionDuration: TimeInterval = 0,
        displayTransitionDuration: TimeInterval = 0,
        transitionUptime: @escaping () -> TimeInterval = {
            ProcessInfo.processInfo.systemUptime
        }
    ) -> DisplayManager {
        let d = defaults ?? freshDefaults()
        return DisplayManager(
            gamma: mock,
            getDisplayIDs: { displayIDs },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: d,
            location: location ?? fakeLocation,
            now: now,
            adaptiveTransitionDuration: transitionDuration,
            displayTransitionDuration: displayTransitionDuration,
            transitionUptime: transitionUptime
        )
    }

    func freshDefaults() -> UserDefaults {
        defaultsRegistry.makeDefaults()
    }

    @Test func backstageDisplaysStayHiddenAcrossRefreshes() {
        var names: [CGDirectDisplayID: String] = [
            1: "Monitor", 2: "Backstage (agent display) (1)", 3: "BACKSTAGE (agent display) (2)"
        ]
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { [2, 1, 3] }, getDisplayName: { names[$0]! },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(), location: fakeLocation)
        #expect(manager.displays.map(\.id) == [1])
        names[1] = "Backstage"
        manager.refreshDisplays()
        #expect(manager.displays.isEmpty)
    }

    /// The menu bar icon counts a tint's depth only while a tint is on screen. An inversion
    /// keeps the app active without one.
    @Test func anInversionIsActiveWithoutATintShowing() throws {
        let manager = makeManager()
        manager.applyPreset(4)
        if !manager.displays[0].isEnabled { manager.toggle(1) }
        #expect(manager.isAnyActive && manager.isTintShowing)
        manager.setInverted(true, for: 1)
        try #require(manager.pause())
        #expect(manager.isAnyActive, "the inversion still shows")
        #expect(!manager.isTintShowing, "a paused tint is not on screen")
        manager.resume()
        #expect(manager.isTintShowing)
        manager.toggle(1)
        #expect(manager.isAnyActive && !manager.isTintShowing, "inverted, and switched off")
        manager.setInverted(false, for: 1)
        #expect(!manager.isAnyActive && !manager.isTintShowing)
    }

    @Test func sameIDScreenRefreshInvalidatesBackendCachesWithoutResettingCalibration() {
        let manager = makeManager()
        #expect(mock.displayChangeCount == 0)
        manager.refreshDisplays()
        #expect(mock.displayChangeCount == 1)
        #expect(mock.restoreAllCount == 0)
    }

    @Test func commandElevationUsesManualLocationEvenWhenAdaptiveIsOff() {
        let location = FakeLocationProvider()
        location.coordinate = (latitude: 0, longitude: 0)
        let date = Date(timeIntervalSince1970: 1_748_952_000)
        let manager = makeManager(location: location, now: { date })
        manager.adaptiveEnabled = true
        manager.adaptiveEnabled = false
        manager.setManualLocation((latitude: 0, longitude: 180))
        #expect(!manager.adaptiveEnabled)
        #expect(manager.commandElevation == SolarCalculator.elevation(at: date, latitude: 0, longitude: 180))
    }

    @Test func displayOnlyWakeResetsImmediatelyAndAfterSettlingWithLatestSettings() throws {
        let manager = makeManager()
        manager.intensity = 0.4
        manager.toggle(1)
        mock.restoreAllCount = 0
        manager.handleDisplayWake()
        #expect(mock.restoreAllCount == 1)
        manager.intensity = 0.7
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 2)
        #expect(abs(try #require(mock.applyCalls.last).intensity - 0.7) < 0.0001)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 2)
    }

    @Test func aHiddenVirtualDisplayComingAndGoingLeavesTheRealDisplaysAlone() {
        var ids: [CGDirectDisplayID] = [1]
        let names: [CGDirectDisplayID: String] = [1: "Monitor", 9: "Backstage (agent display)"]
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { ids }, getDisplayName: { names[$0] ?? "" },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(), location: fakeLocation)
        // Added: no recovery, so no ColorSync reset of the monitor.
        ids = [1, 9]
        manager.handleDisplayReconfiguration(.addFlag, display: 9)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 0)
        // Removed, when its name can no longer be read: still recognised by its ID.
        ids = [1]
        manager.handleDisplayReconfiguration(.removeFlag, display: 9)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 0)
        // A real display's mode change still recovers.
        manager.handleDisplayReconfiguration(.setModeFlag, display: 1)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 1)
    }

    @Test func anAgentDisplayIsRecognisedByItsIdentityWhateverItsName() {
        var ids: [CGDirectDisplayID] = [1, 7]
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { ids }, getDisplayName: { "Display \($0)" },
            isAgentDisplay: { $0 == 7 },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(), location: fakeLocation)
        #expect(manager.displays.map(\.id) == [1])
        ids = [1]
        manager.handleDisplayReconfiguration(.removeFlag, display: 7)
        ids = [1, 8]
        manager.handleDisplayReconfiguration(.addFlag, display: 8)
        manager.completeDisplayRecovery()
        // 8 is a real display: it is added, and the recovery runs for it.
        #expect(mock.restoreAllCount == 1)
        #expect(manager.displays.map(\.id) == [1, 8])
    }

    /// A display ID can come back as another display. Once a real display with an agent
    /// display's old ID is listed, its changes recover like any real display's.
    @Test func aRealDisplayThatTakesAnAgentDisplaysOldIDIsNotIgnored() {
        var ids: [CGDirectDisplayID] = [1, 7]
        var agents: Set<CGDirectDisplayID> = [7]
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { ids }, getDisplayName: { "Display \($0)" },
            isAgentDisplay: { agents.contains($0) },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(), location: fakeLocation)
        #expect(manager.displays.map(\.id) == [1])
        ids = [1]
        agents = []
        // Gone, and no longer there to be asked what it was: still the agent's display.
        manager.handleDisplayReconfiguration(.removeFlag, display: 7)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 0)
        // A monitor is plugged in and gets the same ID. The screens change, and it is listed.
        ids = [1, 7]
        manager.refreshDisplays()
        #expect(manager.displays.map(\.id) == [1, 7])
        manager.completeDisplayRecovery()
        // Its later changes recover as any real display's do.
        let resets = mock.restoreAllCount
        manager.handleDisplayReconfiguration(.setModeFlag, display: 7)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == resets + 1)
    }

    /// Changes are handled a turn after they happen. An agent display that is gone by the
    /// time one of its earlier changes is handled cannot be asked what it was, and is still
    /// the agent's display.
    @Test func anAgentDisplaysLateChangeIsIgnoredAfterItHasGone() {
        var ids: [CGDirectDisplayID] = [1, 7]
        var agents: Set<CGDirectDisplayID> = [7]
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { ids }, getDisplayName: { "Display \($0)" },
            isAgentDisplay: { agents.contains($0) },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(), location: fakeLocation)
        ids = [1]
        agents = []
        manager.handleDisplayReconfiguration(.setModeFlag, display: 7)
        manager.handleDisplayReconfiguration(.removeFlag, display: 7)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 0)
    }

    /// The same when the display list is refreshed before any change is reported for the ID.
    @Test func aListedDisplayIsNeverIgnoredForItsIDsPast() {
        var ids: [CGDirectDisplayID] = [1, 7]
        var agents: Set<CGDirectDisplayID> = [7]
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { ids }, getDisplayName: { "Display \($0)" },
            isAgentDisplay: { agents.contains($0) },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(), location: fakeLocation)
        ids = [1]
        agents = []
        manager.refreshDisplays()
        ids = [1, 7]
        manager.refreshDisplays()
        #expect(manager.displays.map(\.id) == [1, 7])
        // The new display's own recovery runs first, so that the next one is the removal's.
        manager.completeDisplayRecovery()
        // Unplugged: a real display's removal recovers the others.
        let resets = mock.restoreAllCount
        ids = [1]
        manager.handleDisplayReconfiguration(.removeFlag, display: 7)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == resets + 1)
    }

    @Test func sameIDHardwareModeChangesCoalesceIntoOneRecovery() {
        let manager = makeManager()
        manager.handleDisplayReconfiguration(.setModeFlag)
        manager.handleDisplayReconfiguration(.enabledFlag)
        #expect(mock.restoreAllCount == 0)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 1)
        #expect(mock.displayChangeCount == 1)
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 1)
    }

    @Test func displayWakeResetsOnceEvenWhenItDiscoversATopologyChange() {
        var ids: [CGDirectDisplayID] = [1]
        let manager = DisplayManager(
            gamma: mock,
            getDisplayIDs: { ids },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: freshDefaults(),
            location: FakeLocationProvider()
        )
        ids = [1, 2]
        manager.handleDisplayWake()
        #expect(mock.restoreAllCount == 1)
        #expect(manager.displays.map(\.id) == [1, 2])

        ids = [2]
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 2)
        #expect(manager.displays.map(\.id) == [2])
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 2)
    }

    @Test func shutdownCancelsPendingDisplayRecovery() {
        let manager = makeManager()
        manager.handleDisplayWake()
        manager.restoreAllDisplays()
        let resets = mock.restoreAllCount
        mock.applyCalls.removeAll()
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == resets)
        #expect(mock.applyCalls.isEmpty)
    }

    @Test func desktopChangesAndBeginConfigurationDoNotScheduleRecovery() {
        let manager = makeManager()
        manager.handleDisplayReconfiguration([.beginConfigurationFlag, .setModeFlag])
        manager.handleDisplayReconfiguration(.movedFlag)
        manager.refreshDisplays()
        manager.completeDisplayRecovery()
        #expect(mock.restoreAllCount == 0)
    }

    @Test func disablingDuringWakeRecoveryDoesNotReenableFilter() {
        let manager = makeManager()
        manager.intensity = 0.4
        manager.toggle(1)
        manager.handleDisplayWake()
        manager.toggle(1)
        mock.applyCalls.removeAll()
        manager.completeDisplayRecovery()
        #expect(mock.applyCalls.isEmpty)
        #expect(!manager.displays[0].isEnabled)
    }

    @Test func neutralEnabledFilterLeavesColorSyncUntouched() {
        let manager = makeManager()
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()
        manager.toggle(1)

        #expect(mock.applyCalls.isEmpty)
        #expect(mock.restoreCalls == [1])
    }

    @Test func nonNeutralEnabledFilterAppliesGamma() {
        let manager = makeManager()
        manager.intensity = 0.7
        mock.applyCalls.removeAll()

        manager.toggle(1)

        #expect(mock.applyCalls.count == 1)
        #expect(mock.applyCalls[0].displayID == 1)
        #expect(mock.applyCalls[0].intensity == Float(0.7))
    }

    @Test func defaultsAreAnUnfilteredDisplay() {
        // "Default" must mean no filter at all — 1.0 intensity is an untouched display
        // (0.0 is pure red), and 1.0 whitepoint is no reduction.
        #expect(DisplayManager.Defaults.intensity == 1.0)
        #expect(DisplayManager.Defaults.whitepoint == 1.0)
        #expect(!makeManager().saturationEnabled)
        // Halfway down the white point's scale: 50 % as the slider and the CLI show it.
        #expect(DisplayManager.Defaults.whitepointMin == 0.625)
        #expect(WhitepointScale.percent(DisplayManager.Defaults.whitepointMin) == 50)
        #expect(DisplayManager.Defaults.adaptiveFadeDuration == 2.0)
        #expect(DisplayManager.Defaults.displayFadeDuration == 0.7)
    }

    @Test func resetRestoresUnfilteredDefaults() {
        let manager = makeManager()
        manager.intensity = 0.2
        manager.whitepoint = 0.4
        manager.adaptiveMin = 0.3
        manager.adaptiveMax = 0.8
        manager.adaptiveWpMin = 0.5
        manager.adaptiveWpMax = 0.9

        manager.resetIntensity()
        manager.resetWhitepoint()

        #expect(manager.intensity == 1.0)
        #expect(manager.whitepoint == 1.0)
        #expect(manager.intensityBand == 0.0...1.0)
        #expect(manager.whitepointBand == DisplayManager.Defaults.whitepointMin...1.0)
        #expect(manager.intensityIsDefault)
        #expect(manager.whitepointIsDefault)
    }

    @Test func toggleOffSingleDisplayRestoresThatDisplay() {
        let manager = makeManager()
        manager.toggle(1) // on
        mock.restoreCalls.removeAll()

        manager.toggle(1) // off

        #expect(mock.restoreCalls == [1])
    }

    @Test func toggleOffLeavesOtherDisplaysUntouched() {
        let manager = makeManager(displayIDs: [1, 2])
        manager.toggle(1)
        manager.toggle(2)
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()

        manager.toggle(1) // off — restore only display 1

        #expect(mock.restoreCalls == [1])
        #expect(manager.displays.first { $0.id == 2 }?.isEnabled == true)
    }

    @Test func displayToggleFadesInAndOutOverSevenTenths() throws {
        var uptime: TimeInterval = 10
        let manager = makeManager(
            displayTransitionDuration: DisplayManager.Defaults.displayFadeDuration,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()

        manager.toggle(1)
        #expect(manager.displays[0].isEnabled)
        #expect(manager.isAnyActive)
        #expect(mock.applyCalls.isEmpty)  // amount 0 starts from the untouched display

        uptime += 0.35
        manager.tickDisplayTransitions()
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 + WhitepointScale.output(percent: 33)) / 2) < 0.0001)

        uptime += 0.36
        manager.tickDisplayTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 33)) < 0.0001)

        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()
        manager.toggle(1)
        call = try #require(mock.applyCalls.last)
        #expect(!manager.displays[0].isEnabled)   // checkbox endpoint persists immediately
        #expect(manager.isAnyActive)              // tray remains active until fade-out ends
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(mock.restoreCalls.isEmpty)

        uptime += 0.35
        manager.tickDisplayTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 + WhitepointScale.output(percent: 33)) / 2) < 0.0001)

        uptime += 0.36
        manager.tickDisplayTransitions()
        #expect(mock.restoreCalls == [1])
        #expect(!manager.isAnyActive)
    }

    @Test func enabledDisplayFadesInOnStartupWithoutChangingPersistence() throws {
        let defaults = freshDefaults()
        defaults.set(0.4, forKey: "redlight.intensity")
        defaults.set(0.5, forKey: "redlight.whitepoint")
        defaults.set(true, forKey: "redlight.display.1.enabled")
        var uptime: TimeInterval = 15

        let manager = makeManager(
            defaults: defaults,
            displayTransitionDuration: 0.7,
            transitionUptime: { uptime })

        #expect(manager.displays[0].isEnabled)
        #expect(defaults.bool(forKey: "redlight.display.1.enabled"))
        #expect(mock.applyCalls.isEmpty)
        #expect(mock.restoreCalls.last == 1)     // first launch frame is calibrated/neutral

        mock.restoreCalls.removeAll()
        uptime += 0.35
        manager.tickTransitions()
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 + WhitepointScale.output(percent: 33)) / 2) < 0.0001)

        uptime += 0.35
        manager.tickTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 33)) < 0.0001)
        #expect(defaults.bool(forKey: "redlight.display.1.enabled"))
    }

    @Test func adaptiveStartupFadeUsesCurrentSolarTargetWithoutFullFlash() throws {
        let defaults = freshDefaults()
        defaults.set(true, forKey: "redlight.adaptiveEnabled")
        defaults.set(true, forKey: "redlight.display.1.enabled")
        defaults.set(1.0, forKey: "redlight.intensity")  // deliberately stale daytime value
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        var uptime: TimeInterval = 16

        let manager = makeManager(
            defaults: defaults,
            location: location,
            now: { midnight },
            displayTransitionDuration: 0.7,
            transitionUptime: { uptime })

        #expect(manager.intensity < 0.5)          // logical target is already current solar red
        #expect(mock.applyCalls.isEmpty)          // but the first rendered frame is neutral
        let target = manager.intensity

        uptime += 0.35
        manager.tickTransitions()
        var call = try #require(mock.applyCalls.last)
        #expect(Double(call.intensity) > target && Double(call.intensity) < 1)

        uptime += 0.35
        manager.tickTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - target) < 0.0001)
    }

    @Test func terminationFadesOutAndPreservesEnabledCheckbox() throws {
        let defaults = freshDefaults()
        var uptime: TimeInterval = 17
        let manager = makeManager(
            defaults: defaults,
            displayTransitionDuration: 0.7,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        manager.completeDisplayTransitions()
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()

        var completionCount = 0
        manager.beginTerminationFade { completionCount += 1 }
        #expect(manager.isTerminating)
        #expect(manager.displays[0].isEnabled)
        #expect(defaults.bool(forKey: "redlight.display.1.enabled"))
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)  // no quit-edge jump
        #expect(completionCount == 0)

        uptime += 0.35
        manager.tickTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 + WhitepointScale.output(percent: 33)) / 2) < 0.0001)
        #expect(completionCount == 0)

        uptime += 0.35
        manager.tickTransitions()
        #expect(mock.restoreCalls.last == 1)
        #expect(mock.restoreAllCount == 1)
        #expect(completionCount == 1)
        #expect(defaults.bool(forKey: "redlight.display.1.enabled"))

        manager.tickTransitions()
        #expect(completionCount == 1)
        #expect(mock.restoreAllCount == 1)
    }

    @Test func terminationFreezesCurrentAdaptiveFrameWhileFadingOut() throws {
        var uptime: TimeInterval = 18
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location,
            now: { noon },
            transitionDuration: 2,
            displayTransitionDuration: 0.7,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        manager.completeDisplayTransitions()
        manager.adaptiveEnabled = true

        uptime += 1
        manager.tickTransitions()               // current Adaptive frame = 0.7 / 0.75
        let before = try #require(mock.applyCalls.last)
        #expect(abs(Double(before.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(before.whitepoint) - (1 + WhitepointScale.output(percent: 33)) / 2) < 0.0001)

        manager.beginTerminationFade {}
        let start = try #require(mock.applyCalls.last)
        #expect(abs(start.intensity - before.intensity) < 0.0001)
        #expect(abs(start.whitepoint - before.whitepoint) < 0.0001)

        uptime += 0.35
        manager.tickTransitions()
        let halfway = try #require(mock.applyCalls.last)
        #expect(abs(Double(halfway.intensity) - 0.85) < 0.0001)
        #expect(abs(Double(halfway.whitepoint) - (1 - (1 - WhitepointScale.output(percent: 33)) / 4)) < 0.0001)
    }

    @Test func terminationStartsFromLastRenderedFrameAfterRunLoopDelay() throws {
        var uptime: TimeInterval = 20
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location,
            now: { noon },
            transitionDuration: 2,
            displayTransitionDuration: 0.7,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        manager.adaptiveEnabled = true

        uptime += 0.175
        manager.tickTransitions()
        let lastRendered = try #require(mock.applyCalls.last)

        uptime += 0.35                         // time advances, but no frame gets rendered
        manager.beginTerminationFade {}
        let quitStart = try #require(mock.applyCalls.last)

        #expect(abs(quitStart.intensity - lastRendered.intensity) < 0.0001)
        #expect(abs(quitStart.whitepoint - lastRendered.whitepoint) < 0.0001)
        #expect(quitStart.invert == lastRendered.invert)
    }

    /// Grayscale alone, with colour and white point at 100%, is a filter too: quitting
    /// fades it out with the same amount a tint would use rather than snapping it off.
    @Test func terminationFadesOutAGrayscaleOnlyFilter() throws {
        var uptime: TimeInterval = 17
        let manager = makeManager(displayTransitionDuration: 0.7, transitionUptime: { uptime })
        manager.saturation = 0.2
        manager.saturationEnabled = true
        manager.toggle(1)
        manager.completeDisplayTransitions()
        #expect(abs(Double(try #require(mock.saturationCalls.last).saturation) - 0.2) < 0.0001)

        var completed = false
        manager.beginTerminationFade { completed = true }
        #expect(!completed)
        uptime += 0.35
        manager.tickTransitions()
        #expect(abs(Double(try #require(mock.saturationCalls.last).saturation) - 0.6) < 0.0001)
        #expect(!completed)
        uptime += 0.35
        manager.tickTransitions()
        #expect(completed)
    }

    @Test func terminationPersistsPendingBandMarkerEdit() {
        let defaults = freshDefaults()
        let manager = makeManager(defaults: defaults)
        manager.adaptiveMin = 0.35
        manager.adaptiveMax = 0.8

        manager.beginTerminationFade {}

        #expect(abs(defaults.double(forKey: "redlight.adaptiveMin") - 0.35) < 1e-9)
        #expect(abs(defaults.double(forKey: "redlight.adaptiveMax") - 0.8) < 1e-9)
        let relaunched = makeManager(defaults: defaults)
        #expect(abs(relaunched.adaptiveMin - 0.35) < 1e-9)
        #expect(abs(relaunched.adaptiveMax - 0.8) < 1e-9)
    }

    @Test func disconnectingLastMonitorCompletesTerminationFade() {
        let uptime: TimeInterval = 19
        var ids: [CGDirectDisplayID] = [1, 2]
        let defaults = freshDefaults()
        let manager = DisplayManager(
            gamma: mock,
            getDisplayIDs: { ids },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: defaults,
            location: FakeLocationProvider(),
            displayTransitionDuration: 0.7,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.toggle(2)
        manager.completeDisplayTransitions()

        var completed = false
        manager.beginTerminationFade { completed = true }
        // A newly attached display with saved settings must stay untouched during shutdown.
        defaults.set(true, forKey: "redlight.display.3.inverted")
        ids = [1, 3]
        manager.refreshDisplays()

        #expect(!mock.applyCalls.contains { $0.displayID == 3 })
        #expect(completed)
        #expect(mock.restoreAllCount == 1)
        #expect(defaults.bool(forKey: "redlight.display.2.enabled"))
    }

    @Test func rapidDisplayRetoggleContinuesFromCurrentFadeFrame() throws {
        var uptime: TimeInterval = 20
        let manager = makeManager(
            displayTransitionDuration: 1,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        uptime += 1
        manager.tickDisplayTransitions()  // fully on

        manager.toggle(1)                 // begin fading out
        uptime += 0.5
        manager.tickDisplayTransitions()
        let before = try #require(mock.applyCalls.last)
        #expect(abs(Double(before.intensity) - 0.7) < 0.0001)

        manager.toggle(1)                 // reverse from exactly that rendered amount
        var after = try #require(mock.applyCalls.last)
        #expect(abs(after.intensity - before.intensity) < 0.0001)
        #expect(abs(after.whitepoint - before.whitepoint) < 0.0001)

        uptime += 0.5
        manager.tickDisplayTransitions()
        after = try #require(mock.applyCalls.last)
        #expect(Double(after.intensity) < Double(before.intensity))
        #expect(Double(after.whitepoint) < Double(before.whitepoint))
        manager.completeDisplayTransitions()
        after = try #require(mock.applyCalls.last)
        #expect(abs(Double(after.intensity) - 0.4) < 0.0001)
        #expect(manager.displays[0].isEnabled)
    }

    @Test(arguments: [false, true]) func saturationStartsOffAndRemembersItsLevel(auto: Bool) {
        let defaults = freshDefaults()
        defaults.set(auto, forKey: "redlight.adaptiveEnabled")
        let manager = makeManager(defaults: defaults)
        #expect(!manager.saturationEnabled && manager.saturation == 0)
        manager.intensity = 0.7
        manager.toggle(1)
        manager.saturation = 0.35
        #expect(mock.saturationCalls.last?.saturation == 1)
        manager.saturationEnabled = true
        #expect(mock.saturationCalls.last?.saturation == 0.35)
        manager.saturationEnabled = false
        #expect(mock.saturationCalls.last?.saturation == 1)
        let restored = makeManager(defaults: defaults)
        #expect(!restored.saturationEnabled && restored.saturation == 0.35)
    }

    /// Saturation fades with the same amount as the tint, and a gray but untinted
    /// display still gets a filter rather than a restore.
    @Test func saturationFadesWithTheTintAndKeepsANeutralTintFiltered() throws {
        var uptime: TimeInterval = 20
        let manager = makeManager(
            displayTransitionDuration: 1,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.saturation = 0.2
        manager.saturationEnabled = true
        manager.toggle(1)
        uptime += 0.5
        manager.tickDisplayTransitions()
        let tint = try #require(mock.applyCalls.last)
        let gray = try #require(mock.saturationCalls.last)
        let amount = (1 - Double(tint.intensity)) / 0.6
        #expect(amount > 0 && amount < 1)
        #expect(abs((1 - Double(gray.saturation)) / 0.8 - amount) < 0.0001)
        manager.completeDisplayTransitions()
        #expect(abs(Double(try #require(mock.saturationCalls.last).saturation) - 0.2) < 0.0001)

        manager.intensity = 1
        mock.restoreCalls.removeAll()
        manager.saturation = 0.5
        #expect(mock.restoreCalls.isEmpty)
        #expect(try #require(mock.saturationCalls.last).saturation == 0.5)
        manager.saturation = 1
        #expect(mock.restoreCalls == [1])
    }

    @Test func displayFadeKeepsInvertAndEndsAtPureInvert() throws {
        var uptime: TimeInterval = 30
        let manager = makeManager(
            displayTransitionDuration: 1,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggleInvert(1)
        manager.toggle(1)
        uptime += 1
        manager.tickDisplayTransitions()
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()

        manager.toggle(1)
        uptime += 0.5
        manager.tickDisplayTransitions()
        var call = try #require(mock.applyCalls.last)
        #expect(call.invert)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)

        uptime += 0.5
        manager.tickDisplayTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(call.invert)
        #expect(call.intensity == 1)
        #expect(call.whitepoint == 1)
        #expect(mock.restoreCalls.isEmpty)
    }

    @Test func displayFadeComposesWithAdaptiveFade() throws {
        var uptime: TimeInterval = 40
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location,
            now: { noon },
            transitionDuration: 2,
            displayTransitionDuration: 1,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5

        manager.toggle(1)
        uptime += 0.5
        manager.tickDisplayTransitions()       // monitor amount = 0.5
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 + WhitepointScale.output(percent: 33)) / 2) < 0.0001)

        manager.adaptiveEnabled = true         // equatorial noon target = 1 / 1
        manager.advanceOutputTransition(toProgress: 0.5)
        call = try #require(mock.applyCalls.last)
        // Global output is now 0.7 / 0.75, still mixed through the monitor's 0.5 amount.
        #expect(abs(Double(call.intensity) - 0.85) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 - (1 - WhitepointScale.output(percent: 33)) / 4)) < 0.0001)

        manager.advanceDisplayTransitions(toProgress: 1)
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 + WhitepointScale.output(percent: 33)) / 2) < 0.0001)
        manager.completeOutputTransition()
    }

    @Test func sharedFadeTickIsSingleWriteAndContinuousThroughReversal() throws {
        var uptime: TimeInterval = 50
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location,
            now: { noon },
            transitionDuration: 2,
            displayTransitionDuration: 1,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        manager.adaptiveEnabled = true
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()

        uptime += 0.5
        manager.tickTransitions()
        #expect(mock.applyCalls.count == 1)      // one coherent LUT write, not one per fade
        let before = try #require(mock.applyCalls.last)
        #expect(abs(Double(before.intensity) - 0.746875) < 0.0001)
        #expect(abs(Double(before.whitepoint) - (1 - (1 - WhitepointScale.output(percent: 33)) * 0.84375 * 0.5)) < 0.0001)

        manager.toggle(1)                       // reverse the monitor while Adaptive moves
        let reversed = try #require(mock.applyCalls.last)
        #expect(abs(reversed.intensity - before.intensity) < 0.0001)
        #expect(abs(reversed.whitepoint - before.whitepoint) < 0.0001)

        mock.applyCalls.removeAll()
        uptime += 0.5
        manager.tickTransitions()
        #expect(mock.applyCalls.count == 1)
        let call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.925) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (1 - (1 - WhitepointScale.output(percent: 33)) / 8)) < 0.0001)

        uptime += 0.5
        manager.tickTransitions()               // monitor reaches its unfiltered endpoint
        #expect(mock.restoreCalls.last == 1)
        #expect(!manager.displays[0].isEnabled)

        uptime += 0.5
        manager.tickTransitions()               // Adaptive reaches its own endpoint
        #expect(manager.intensity == 1)
        #expect(manager.whitepoint == 1)
    }

    @Test func restoreAllCancelsInFlightFadesBeforeRestoring() {
        var uptime: TimeInterval = 60
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location,
            now: { noon },
            transitionDuration: 2,
            displayTransitionDuration: 1,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.toggle(1)
        manager.adaptiveEnabled = true

        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()
        manager.restoreAllDisplays()
        #expect(mock.restoreAllCount == 1)

        uptime += 3
        manager.tickTransitions()
        manager.completeDisplayTransitions()
        manager.completeOutputTransition()
        #expect(mock.applyCalls.isEmpty)
        #expect(mock.restoreCalls.isEmpty)
        #expect(mock.restoreAllCount == 1)
    }

    @Test func wakeCatchesUpDelayedDisplayFadeBeforeRendering() throws {
        var uptime: TimeInterval = 70
        let manager = makeManager(
            displayTransitionDuration: 1,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()

        uptime += 2                             // simulate a suspended/delayed run loop
        manager.handleWake()

        let call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 33)) < 0.0001)
        #expect(mock.restoreCalls.isEmpty)
    }

    @Test func intensityChangeUpdatesActiveDisplaysOnly() {
        let manager = makeManager(displayIDs: [1, 2])
        manager.toggle(1) // enable display 1 only
        mock.applyCalls.removeAll()

        manager.intensity = 0.8

        #expect(mock.applyCalls.count == 1)
        #expect(mock.applyCalls[0].displayID == 1)
        #expect(mock.applyCalls[0].intensity == Float(0.8))
    }

    @Test func isAnyActiveReflectsToggleState() {
        let manager = makeManager(displayIDs: [1, 2])

        #expect(manager.isAnyActive == false)
        manager.toggle(1)
        #expect(manager.isAnyActive == true)
        manager.toggle(1)
        #expect(manager.isAnyActive == false)
    }

    @Test func persistenceRoundTripsIntensity() {
        let d = freshDefaults()
        let manager1 = makeManager(defaults: d)
        manager1.intensity = 0.7

        let manager2 = DisplayManager(
            gamma: mock,
            getDisplayIDs: { [1] },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: d,
            location: FakeLocationProvider()
        )

        #expect(manager2.intensity == 0.7)
    }

    @Test func persistenceRoundTripsDisplayState() {
        let d = freshDefaults()
        let manager1 = makeManager(displayIDs: [1], defaults: d)
        manager1.toggle(1)

        // Second instance picks up persisted state via refreshDisplays() in init
        let manager2 = DisplayManager(
            gamma: mock,
            getDisplayIDs: { [1] },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: d,
            location: FakeLocationProvider()
        )

        #expect(manager2.displays[0].isEnabled == true)
    }

    @Test func displayStateFollowsStableDisplayKeyWhenNumericIDChanges() {
        let d = freshDefaults()
        let first = DisplayManager(
            gamma: mock,
            getDisplayIDs: { [1] },
            getDisplayName: { _ in "Display" },
            getDisplayPersistenceKey: { _ in "physical-display-a" },
            defaults: d,
            location: FakeLocationProvider()
        )
        first.toggle(1)

        let second = DisplayManager(
            gamma: mock,
            getDisplayIDs: { [99] },
            getDisplayName: { _ in "Display" },
            getDisplayPersistenceKey: { _ in "physical-display-a" },
            defaults: d,
            location: FakeLocationProvider()
        )

        #expect(second.displays[0].isEnabled)
    }

    @Test func sameNumericIDWithNewUUIDLoadsTheReplacementMonitorsSettings() {
        var key = "original"
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { [7] }, getDisplayName: { _ in "Monitor" },
            getDisplayPersistenceKey: { _ in key }, defaults: freshDefaults(),
            location: FakeLocationProvider())
        manager.setEnabled(true, for: 7)
        manager.setInverted(true, for: 7)
        key = "replacement"
        manager.refreshDisplays()
        #expect(manager.displays[0].persistenceKey == "replacement")
        #expect(!manager.displays[0].isEnabled)
        #expect(!manager.displays[0].isInverted)
        #expect(!manager.commandIsFading)
        key = "original"
        manager.refreshDisplays()
        #expect(manager.displays[0].isEnabled)
        #expect(manager.displays[0].isInverted)
    }

    @Test func legacyNumericDisplayKeyMigratesToStableKey() {
        let d = freshDefaults()
        d.set(true, forKey: "redlight.display.7.enabled")

        let manager = DisplayManager(
            gamma: mock,
            getDisplayIDs: { [7] },
            getDisplayName: { _ in "Display" },
            getDisplayPersistenceKey: { _ in "physical-display-b" },
            defaults: d,
            location: FakeLocationProvider()
        )

        #expect(manager.displays[0].isEnabled)
        #expect(d.bool(forKey: "redlight.display.physical-display-b.enabled"))

        let replacement = DisplayManager(
            gamma: mock,
            getDisplayIDs: { [7] },
            getDisplayName: { _ in "Replacement" },
            getDisplayPersistenceKey: { _ in "replacement-uuid" },
            defaults: d,
            location: FakeLocationProvider()
        )
        #expect(!replacement.displays[0].isEnabled)
    }

    @Test func enablingAdaptiveAppliesCurveValueAndRequestsLocation() {
        let loc = FakeLocationProvider()
        loc.coordinate = (0, 0)
        // 2025-03-20 12:00 UTC, equator → daytime → Day preset (intensity 1.0).
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.toggle(1)            // enable red filter on display 1
        mock.applyCalls.removeAll()

        manager.adaptiveEnabled = true

        #expect(loc.requestCount == 1)
        #expect(manager.intensity == 1.0)          // curve drove it to Day
        #expect(mock.applyCalls.isEmpty)           // neutral Day restores ColorSync
        #expect(mock.restoreCalls.last == 1)
    }

    @Test func enablingAdaptiveFortyFiveMinutesBeforeSunsetAppliesCurrentTransition() throws {
        // Nashville in midsummer: the sun is +8.3° and reaches the horizon in about 45m.
        let date = ISO8601DateFormatter().date(from: "2025-07-14T00:15:30Z")!
        let latitude = 36.1627, longitude = -86.7816
        let loc = FakeLocationProvider()
        loc.coordinate = (latitude, longitude)
        let cycle = SunCycle(now: date, latitude: latitude, longitude: longitude)
        let event = try #require(cycle.nextEvent)
        #expect(event.elevation == SolarCurve.warmElevation)
        #expect(event.seconds > 0 && event.seconds < 45 * 60)

        let manager = makeManager(location: loc, now: { date })
        manager.toggle(1)
        mock.applyCalls.removeAll()

        manager.adaptiveEnabled = true

        #expect(loc.requestCount == 1)
        #expect(manager.intensity < manager.intensityBand.upperBound)
        #expect(manager.intensity > manager.intensityBand.lowerBound)
        #expect(manager.whitepoint < manager.whitepointBand.upperBound)
        #expect(manager.whitepoint > manager.whitepointBand.lowerBound)
        #expect(mock.applyCalls.last?.intensity == Float(manager.intensity))
        #expect(mock.applyCalls.last?.whitepoint == Float(manager.whitepoint))
        #expect(manager.adaptiveStatusText.hasPrefix("Following the sun · "))
        #expect(manager.adaptiveStatusText.contains("+8."))
        #expect(!manager.adaptiveStatusText.contains("twilight"))
    }

    @Test func manualSliderSetsBaselineKeepsAdaptive() {
        let loc = FakeLocationProvider()
        loc.coordinate = (0, 0)
        // 2025-03-20 12:00 UTC, equator → daytime → curve intensity 1.0.
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true
        #expect(manager.intensity == 1.0)

        manager.intensity = 0.8    // user nudges down → offset −0.2

        #expect(manager.adaptiveEnabled == true)         // stays adaptive
        manager.applyAdaptive()                          // re-run same instant
        #expect(abs(manager.intensity - 0.8) < 1e-9)     // nudge preserved
    }

    @Test func whitepointSliderSetsBaselineKeepsAdaptive() {
        let loc = FakeLocationProvider()
        loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true

        manager.whitepoint = 0.7   // offset −0.3, inside the default limits

        #expect(manager.adaptiveEnabled == true)
        manager.applyAdaptive()
        #expect(abs(manager.whitepoint - 0.7) < 1e-9)
    }

    @Test func adaptiveOffHoldsLiveAdjustedValues() {
        let loc = FakeLocationProvider()
        loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true
        manager.intensity = 0.8    // offset −0.2

        manager.adaptiveEnabled = false
        #expect(abs(manager.intensity - 0.8) < 1e-9)
        manager.adaptiveEnabled = true   // same valid target + offset remains unchanged

        #expect(abs(manager.intensity - 0.8) < 1e-9)
    }

    @Test func adaptiveRoundTripHoldsLivePairLimitsAndOffsets() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.intensity = 0.65
        manager.whitepoint = 0.70
        manager.adaptiveMin = 0.2
        manager.adaptiveMax = 0.8
        manager.adaptiveWpMin = 0.5
        manager.adaptiveWpMax = 0.9

        manager.adaptiveEnabled = true
        #expect(abs(manager.intensity - 0.8) < 1e-9)
        #expect(abs(manager.whitepoint - 0.9) < 1e-9)
        manager.intensity = 0.7                 // retain −0.1 Adaptive nudges
        manager.whitepoint = 0.8

        manager.adaptiveEnabled = false
        #expect(abs(manager.intensity - 0.7) < 1e-9)
        #expect(abs(manager.whitepoint - WhitepointScale.output(percent: 73)) < 1e-9)
        #expect(manager.intensityBand == 0.2...0.8)
        #expect(manager.whitepointBand == 0.5...0.9)

        manager.adaptiveEnabled = true
        #expect(abs(manager.intensity - 0.7) < 1e-9)
        #expect(abs(manager.whitepoint - WhitepointScale.output(percent: 73)) < 1e-9)
        #expect(manager.intensityBand == 0.2...0.8)
        #expect(manager.whitepointBand == 0.5...0.9)
    }

    @Test func equalLimitsPinAChannelWhileTheOtherAdapts() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true
        manager.intensity = 0.7                 // a nudge, then pin over it
        let nudge = manager.adaptiveIntensityAdjustment
        #expect(nudge < 0)
        manager.adaptiveWpMin = 1.0
        #expect(manager.isWhitepointPinned)
        manager.adaptiveMax = 0.6
        manager.adaptiveMin = 0.6
        #expect(manager.isIntensityPinned)
        manager.flushBandRefresh()
        #expect(abs(manager.intensity - 0.6) < 1e-9)
        #expect(manager.whitepoint == 1.0)

        // Merely touching the limits together keeps the nudge.
        manager.adaptiveMin = 0.2
        manager.flushBandRefresh()
        #expect(manager.adaptiveIntensityAdjustment == nudge)
        manager.adaptiveMin = 0.6

        // Moving a pinned value moves the pin, to either end of the range.
        manager.intensity = 0.0
        #expect(manager.intensityBand == 0.0...0.0)
        #expect(manager.intensity == 0.0)
        manager.whitepoint = 0.25
        #expect(manager.whitepointBand == 0.25...0.25)
        #expect(manager.adaptiveIntensityAdjustment == 0)

        // Moving the pin replaced the nudge, so pulling the limits apart resumes the curve.
        manager.adaptiveMax = 1.0
        manager.flushBandRefresh()
        #expect(!manager.isIntensityPinned)
        #expect(manager.adaptiveIntensityAdjustment == 0)
        #expect(abs(manager.intensity - 1.0) < 1e-9)  // noon is the top of the band
    }

    @Test func pinOnlyMovesWithTheValueWhileAdaptiveIsOn() {
        let manager = makeManager()
        manager.adaptiveMin = 0.5
        manager.adaptiveMax = 0.5
        manager.intensity = 0.8
        #expect(manager.intensityBand == 0.5...0.5)
        #expect(manager.intensity == 0.8)
    }

    @Test func adaptiveEnableFadesAndDisableHoldsExactCurrentFrame() throws {
        let defaults = freshDefaults()
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        var uptime: TimeInterval = 10
        let manager = makeManager(
            defaults: defaults,
            location: loc,
            now: { noon },
            transitionDuration: DisplayManager.Defaults.adaptiveFadeDuration,
            transitionUptime: { uptime })
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.adaptiveMax = 0.8
        manager.adaptiveWpMax = 0.9
        manager.toggle(1)
        mock.applyCalls.removeAll()

        manager.adaptiveEnabled = true
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 33)) < 0.0001)
        #expect(abs(manager.intensity - 0.8) < 1e-9)  // model target is immediate
        #expect(abs(manager.whitepoint - 0.9) < 1e-9)

        uptime += 1
        manager.tickOutputTransition()  // halfway through the production two-second fade
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.6) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (WhitepointScale.output(percent: 33) + 0.9) / 2) < 0.0001)

        let callCountBeforeHold = mock.applyCalls.count
        manager.adaptiveEnabled = false
        #expect(abs(manager.intensity - 0.6) < 1e-9)
        #expect(abs(manager.whitepoint - 0.7) < 1e-9)
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.6) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 0.7) < 0.0001)
        #expect(mock.applyCalls.count == callCountBeforeHold + 1)
        #expect(!defaults.bool(forKey: "redlight.adaptiveEnabled"))
        #expect(defaults.object(forKey: "redlight.colorPercent") as? Int == 60)
        #expect(defaults.object(forKey: "redlight.whitepointPercent") as? Int == 60)

        let heldCallCount = mock.applyCalls.count
        uptime += 1
        manager.tickOutputTransition()
        #expect(mock.applyCalls.count == heldCallCount)  // no movement after Adaptive is off

        manager.adaptiveEnabled = true
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.6) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 0.7) < 0.0001)
        #expect(abs(manager.intensity - 0.8) < 1e-9)
        #expect(abs(manager.whitepoint - 0.9) < 1e-9)

        uptime += 1
        manager.tickOutputTransition()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 0.8) < 0.0001)
        manager.completeOutputTransition()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.8) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 0.9) < 0.0001)
    }

    @Test func rapidAdaptiveRetoggleContinuesFromCurrentFadeFrame() throws {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon }, transitionDuration: 1)
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.adaptiveMax = 0.8
        manager.adaptiveWpMax = 0.9
        manager.toggle(1)

        manager.adaptiveEnabled = true
        manager.advanceOutputTransition(toProgress: 0.5)  // rendered 0.6 / 0.7
        manager.adaptiveEnabled = false
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.6) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 0.7) < 0.0001)

        let heldCallCount = mock.applyCalls.count
        manager.advanceOutputTransition(toProgress: 0.5)
        #expect(mock.applyCalls.count == heldCallCount)
        manager.adaptiveEnabled = true
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.6) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 0.7) < 0.0001)
        manager.advanceOutputTransition(toProgress: 0.5)
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.7) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 0.8) < 0.0001)
        manager.completeOutputTransition()
    }

    @Test func adaptiveOffHoldsAndPersistsLivePairAcrossRelaunch() {
        let defaults = freshDefaults()
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let firstLocation = FakeLocationProvider(); firstLocation.coordinate = (0, 0)
        let first = makeManager(defaults: defaults, location: firstLocation, now: { noon })
        first.intensity = 0.4
        first.whitepoint = 0.5
        first.adaptiveEnabled = true

        let secondLocation = FakeLocationProvider(); secondLocation.coordinate = (0, 0)
        let second = makeManager(defaults: defaults, location: secondLocation, now: { noon })
        #expect(second.adaptiveEnabled)
        second.adaptiveEnabled = false
        #expect(abs(second.intensity - 1.0) < 1e-9)
        #expect(abs(second.whitepoint - 1.0) < 1e-9)

        let third = makeManager(defaults: defaults, location: FakeLocationProvider())
        #expect(!third.adaptiveEnabled)
        #expect(abs(third.intensity - 1.0) < 1e-9)
        #expect(abs(third.whitepoint - 1.0) < 1e-9)
    }

    @Test func missingLocationHoldsManualOutputThenFadesWhenResolved() throws {
        let location = FakeLocationProvider()
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location, now: { noon }, transitionDuration: 1)
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        mock.applyCalls.removeAll()

        manager.adaptiveEnabled = true
        #expect(manager.adaptiveStatusText == "Locating…")
        #expect(mock.applyCalls.isEmpty)  // the already-rendered manual output stays put

        location.coordinate = (0, 0)
        location.onChange?()
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 33)) < 0.0001)

        manager.advanceOutputTransition(toProgress: 0.5)
        call = try #require(mock.applyCalls.last)
        #expect(Double(call.intensity) > 0.4)
        #expect(Double(call.whitepoint) > 0.5)
        manager.completeOutputTransition()
    }

    @Test func adaptiveOffOnWithMissingLocationHoldsUntilValidTarget() throws {
        let location = FakeLocationProvider()
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location, now: { noon }, transitionDuration: 1)
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.toggle(1)
        mock.applyCalls.removeAll()

        manager.adaptiveEnabled = true
        #expect(manager.adaptiveStatusText == "Locating…")
        #expect(abs(manager.intensity - 0.4) < 1e-9)
        #expect(abs(manager.whitepoint - WhitepointScale.output(percent: 33)) < 1e-9)

        manager.adaptiveEnabled = false
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 33)) < 0.0001)
        #expect(abs(manager.intensity - 0.4) < 1e-9)
        #expect(abs(manager.whitepoint - WhitepointScale.output(percent: 33)) < 1e-9)

        manager.adaptiveEnabled = true
        #expect(manager.adaptiveStatusText == "Locating…")
        let heldCallCount = mock.applyCalls.count
        manager.advanceOutputTransition(toProgress: 0.5)
        #expect(mock.applyCalls.count == heldCallCount)

        location.coordinate = (0, 0)
        location.onChange?()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.4) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 33)) < 0.0001)

        manager.advanceOutputTransition(toProgress: 0.5)
        call = try #require(mock.applyCalls.last)
        #expect(Double(call.intensity) > 0.4)
        #expect(Double(call.whitepoint) > 0.5)
    }

    @Test func adaptiveOffHoldsEditedChannelAndRenderedOtherChannel() throws {
        let defaults = freshDefaults()
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            defaults: defaults,
            location: location,
            now: { noon },
            transitionDuration: 1)
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.adaptiveMax = 0.8
        manager.adaptiveWpMax = 0.9
        manager.toggle(1)

        manager.adaptiveEnabled = true
        manager.advanceOutputTransition(toProgress: 0.25)
        manager.intensity = 0.65  // user owns this channel; white point keeps fading
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.65) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (0.4975 + (0.9 - 0.4975) * 0.15625)) < 0.0001)

        manager.adaptiveEnabled = false
        call = try #require(mock.applyCalls.last)
        #expect(abs(manager.intensity - 0.65) < 1e-9)
        #expect(abs(manager.whitepoint - WhitepointScale.output(percent: 41)) < 1e-9)
        #expect(abs(Double(call.intensity) - 0.65) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 41)) < 0.0001)
        #expect(defaults.object(forKey: "redlight.colorPercent") as? Int == 65)
        #expect(defaults.object(forKey: "redlight.whitepointPercent") as? Int == 41)

        let heldCallCount = mock.applyCalls.count
        manager.advanceOutputTransition(toProgress: 1)
        #expect(mock.applyCalls.count == heldCallCount)
    }

    @Test func manualIntensityEditLeavesWhitepointFadeRunning() throws {
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(
            location: location, now: { noon }, transitionDuration: 1)
        manager.intensity = 0.4
        manager.whitepoint = 0.5
        manager.adaptiveMax = 0.8
        manager.toggle(1)
        manager.adaptiveEnabled = true
        manager.advanceOutputTransition(toProgress: 0.25)
        let whitepointBeforeEdit = try #require(mock.applyCalls.last).whitepoint

        manager.intensity = 0.65
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.65) < 0.0001)
        #expect(abs(call.whitepoint - whitepointBeforeEdit) < 0.0001)

        manager.advanceOutputTransition(toProgress: 0.5)
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.65) < 0.0001)
        #expect(call.whitepoint > whitepointBeforeEdit)

        manager.completeOutputTransition()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.65) < 0.0001)
        #expect(abs(Double(call.whitepoint) - 1.0) < 0.0001)
    }

    @Test func adaptiveOffDoesNotRestoreStalePresetIdentity() {
        let location = FakeLocationProvider(); location.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: location, now: { noon })
        manager.applyPreset(2)
        #expect(manager.activePresetIndex == 2)

        manager.adaptiveEnabled = true
        #expect(manager.activePresetIndex == nil)
        manager.adaptiveEnabled = false
        #expect(manager.activePresetIndex == nil)
    }

    @Test func adaptiveBaselinePersists() {
        let d = freshDefaults()
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let loc1 = FakeLocationProvider(); loc1.coordinate = (0, 0)
        let m1 = makeManager(defaults: d, location: loc1, now: { noon })
        m1.adaptiveEnabled = true
        m1.intensity = 0.8         // offset −0.2 persisted

        let loc2 = FakeLocationProvider(); loc2.coordinate = (0, 0)
        let m2 = makeManager(defaults: d, location: loc2, now: { noon })
        #expect(abs(m2.intensity - 0.8) < 1e-9)   // restored + applied at launch
    }

    @Test func adaptiveRemapsIntoBandAtDay() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveMin = 0.2
        manager.adaptiveMax = 0.8
        manager.adaptiveEnabled = true
        // daytime curve intensity 1.0 → banded = 0.2 + 0.6 * 1.0 = 0.8
        #expect(abs(manager.intensity - 0.8) < 1e-9)
    }

    @Test func adaptiveRemapsIntoBandAtNight() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        // Equator equinox solar midnight → sun far below horizon → curve intensity ~0.
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let manager = makeManager(location: loc, now: { midnight })
        manager.adaptiveMin = 0.2
        manager.adaptiveMax = 0.8
        manager.adaptiveEnabled = true
        // banded = 0.2 + 0.6 * ~0 ≈ 0.2 (floor)
        #expect(manager.intensity >= 0.2 - 1e-6)
        #expect(manager.intensity < 0.5)
    }

    @Test func adaptiveRemapsWhitepointIntoBand() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveWpMin = 0.5
        manager.adaptiveWpMax = 0.9
        manager.adaptiveEnabled = true
        // daytime whitepoint fraction 1.0 → banded = wpMax = 0.9
        #expect(abs(manager.whitepoint - 0.9) < 1e-9)
    }

    @Test func persistenceRoundTripsWhitepointBand() {
        let d = freshDefaults()
        let m1 = makeManager(defaults: d)
        m1.adaptiveWpMin = 0.4
        m1.adaptiveWpMax = 0.8
        m1.flushBandRefresh()          // band writes are coalesced; flush persists now
        let m2 = makeManager(defaults: d, location: FakeLocationProvider())
        #expect(abs(m2.adaptiveWpMin - 0.4) < 1e-9)
        #expect(abs(m2.adaptiveWpMax - 0.8) < 1e-9)
    }

    @Test func previewIntensityOverridesThenReverts() {
        let manager = makeManager()           // neutral intensity 1.0
        manager.toggle(1)                     // enable display 1
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()

        manager.previewIntensity(0.1)
        #expect(mock.applyCalls.last?.intensity == Float(0.1))

        manager.endPreview()
        #expect(mock.restoreCalls.last == 1)   // neutral value restores the calibrated table
    }

    @Test func endingNoPreviewDoesNotRewriteGamma() {
        let manager = makeManager()
        manager.intensity = 0.4
        manager.toggle(1)
        mock.applyCalls.removeAll()

        manager.endPreview()                  // popover closed with nothing being previewed
        manager.interruptSliderInteraction()  // a command arrived with no drag in progress
        #expect(mock.applyCalls.isEmpty)

        manager.previewWhitepoint(0.5)
        mock.applyCalls.removeAll()
        manager.endPreview()
        #expect(mock.applyCalls.count == 1)
        #expect(mock.applyCalls.last?.whitepoint == 1)
    }

    @Test func theShownOutputIsAPreviewedLimitAndOtherwiseTheValue() {
        let manager = makeManager()
        manager.intensity = 0.4
        manager.whitepoint = 0.8
        #expect(manager.shownIntensity == 0.4)
        #expect(manager.shownWhitepoint == WhitepointScale.output(percent: 73))

        // A flag's preview reaches whoever paints with the shown output, at once.
        let previewed = ObservationFlag()
        withObservationTracking { _ = manager.shownIntensity } onChange: { previewed.fired = true }
        manager.previewIntensity(0.1)
        #expect(previewed.fired)
        #expect(manager.shownIntensity == 0.1)
        #expect(manager.intensity == 0.4)
        #expect(manager.shownWhitepoint == WhitepointScale.output(percent: 73))
        manager.previewWhitepoint(0.1)
        #expect(manager.shownWhitepoint == 0.25)

        // The same value again tells nobody.
        let repeated = ObservationFlag()
        withObservationTracking {
            _ = manager.shownIntensity
            _ = manager.shownWhitepoint
        } onChange: { repeated.fired = true }
        manager.previewIntensity(0.1)
        manager.previewWhitepoint(0.25)
        #expect(!repeated.fired)

        let ended = ObservationFlag()
        withObservationTracking { _ = manager.shownIntensity } onChange: { ended.fired = true }
        manager.endPreview()
        #expect(ended.fired)
        #expect(manager.shownIntensity == 0.4)
        #expect(manager.shownWhitepoint == WhitepointScale.output(percent: 73))

        // Every command and every popover close ends a preview. With none, nobody is told.
        let idle = ObservationFlag()
        withObservationTracking {
            _ = manager.shownIntensity
            _ = manager.shownWhitepoint
        } onChange: { idle.fired = true }
        manager.endPreview()
        manager.interruptSliderInteraction()
        #expect(!idle.fired)
    }

    @Test func adaptiveTickPushesGammaOncePerDisplay() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let manager = makeManager(location: loc, now: { midnight })
        manager.toggle(1)                 // enable display 1
        manager.adaptiveEnabled = true
        mock.applyCalls.removeAll()

        manager.applyAdaptive()           // one adaptive tick
        // Sets intensity + whitepoint internally, then applies ONCE (not once per setter).
        #expect(mock.applyCalls.count == 1)
    }

    @Test func manualNudgeWithBandPreserved() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveMin = 0.2
        manager.adaptiveMax = 0.8
        manager.adaptiveEnabled = true          // banded day = 0.8
        manager.intensity = 0.6                 // nudge → offset −0.2
        manager.applyAdaptive()
        #expect(abs(manager.intensity - 0.6) < 1e-9)
    }

    @Test func persistenceRoundTripsAdaptiveBand() {
        let d = freshDefaults()
        let m1 = makeManager(defaults: d)
        m1.adaptiveMin = 0.3
        m1.adaptiveMax = 0.7
        m1.flushBandRefresh()          // band writes are coalesced; flush persists now
        let m2 = makeManager(defaults: d, location: FakeLocationProvider())
        #expect(abs(m2.adaptiveMin - 0.3) < 1e-9)
        #expect(abs(m2.adaptiveMax - 0.7) < 1e-9)
    }

    @Test func applyingPresetDisablesAdaptive() {
        let loc = FakeLocationProvider()
        loc.coordinate = (0, 0)
        let manager = makeManager(location: loc)
        manager.adaptiveEnabled = true

        manager.applyPreset(2)

        #expect(manager.adaptiveEnabled == false)
        #expect(manager.activePresetIndex == 2)
    }

    @Test func adaptiveEnabledPersists() {
        let d = freshDefaults()
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let m1 = makeManager(defaults: d, location: loc)
        m1.adaptiveEnabled = true

        let m2 = makeManager(defaults: d, location: FakeLocationProvider())
        #expect(m2.adaptiveEnabled == true)
    }

    @Test func invertOnlyAppliesPureInvertToOffDisplay() {
        let manager = makeManager()           // display 1 red filter OFF
        mock.applyCalls.removeAll()

        manager.toggleInvert(1)

        #expect(mock.applyCalls.count == 1)
        #expect(mock.applyCalls[0].invert == true)
        #expect(mock.applyCalls[0].intensity == Float(1.0))   // no red
        #expect(mock.applyCalls[0].whitepoint == Float(1.0))
    }

    @Test func invertOffRestoresWhenRedAlsoOff() {
        let manager = makeManager()
        manager.toggleInvert(1)  // on
        mock.restoreCalls.removeAll()

        manager.toggleInvert(1)  // off

        #expect(mock.restoreCalls == [1])
    }

    @Test func invertCountsAsActive() {
        let manager = makeManager()
        #expect(manager.isAnyActive == false)
        manager.toggleInvert(1)
        #expect(manager.isAnyActive == true)
    }

    @Test func invertPersists() {
        let d = freshDefaults()
        let m1 = makeManager(defaults: d)
        m1.toggleInvert(1)
        let m2 = makeManager(defaults: d, location: FakeLocationProvider())
        #expect(m2.displays[0].isInverted == true)
    }

    // MARK: - Band hard-limit regressions

    @Test func manualNudgeCannotEscapeBand() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveMin = 0.2
        manager.adaptiveMax = 0.8
        manager.adaptiveEnabled = true          // banded day = 0.8

        manager.intensity = 1.0                 // nudge past the band ceiling

        #expect(abs(manager.intensity - 0.8) < 1e-9)   // hard-clamped immediately
        manager.applyAdaptive()
        #expect(abs(manager.intensity - 0.8) < 1e-9)   // and stays clamped on the next tick
    }

    @Test func whitepointNudgeCannotEscapeBand() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveWpMin = 0.5
        manager.adaptiveWpMax = 0.9
        manager.adaptiveEnabled = true          // banded day wp = 0.9

        manager.whitepoint = 1.0

        #expect(abs(manager.whitepoint - 0.9) < 1e-9)
        manager.applyAdaptive()
        #expect(abs(manager.whitepoint - 0.9) < 1e-9)
    }

    @Test func repeatedClampedNudgesDoNotWindUpOffset() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveMin = 0.2
        manager.adaptiveMax = 0.8
        manager.adaptiveEnabled = true

        for _ in 0..<5 {                         // hammer past the ceiling repeatedly
            manager.intensity = 1.0
            manager.applyAdaptive()
        }
        #expect(abs(manager.intensity - 0.8) < 1e-9)

        manager.intensity = 0.6                  // then a real in-band nudge
        manager.applyAdaptive()
        #expect(abs(manager.intensity - 0.6) < 1e-9)   // no drift accumulated
    }

    /// Learn my adjustments is on until switched off, and a switch-off is kept.
    @Test func learnMyAdjustmentsIsOnUntilSwitchedOff() {
        let defaults = freshDefaults()
        let first = makeManager(defaults: defaults)
        #expect(first.learningEnabled)
        first.setLearning(false)
        #expect(defaults.object(forKey: "redlight.learningEnabled") as? Bool == false)
        #expect(!makeManager(defaults: defaults).learningEnabled)
    }

    @Test func adaptiveEditsWhileLocatingArePreservedWhenCurveResolves() {
        let loc = FakeLocationProvider()         // no coordinate yet → "Locating…"
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let manager = makeManager(location: loc, now: { midnight })
        // Without Learn my adjustments: a nudge is one offset for the whole curve.
        manager.setLearning(false)
        manager.adaptiveEnabled = true
        #expect(manager.adaptiveStatusText == "Locating…")

        manager.intensity = 0.9                  // nudges with NO curve baseline yet
        manager.whitepoint = 0.65

        loc.coordinate = (0, 0)
        manager.applyAdaptive()                  // location arrives
        #expect(abs(manager.intensity - 0.9) < 1e-9)
        #expect(abs(manager.whitepoint - WhitepointScale.output(percent: 53)) < 1e-9)
        #expect(manager.adaptiveStatusText.contains("adjusted"))
    }

    @Test func adaptivePendingEditsRespectBandsBeforeAndAfterLocationResolves() {
        let loc = FakeLocationProvider()
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let manager = makeManager(location: loc, now: { midnight })
        manager.adaptiveEnabled = true
        manager.intensity = 0.9
        manager.whitepoint = 0.9

        manager.adaptiveMax = 0.5
        manager.adaptiveWpMax = 0.6
        manager.flushBandRefresh()
        #expect(abs(manager.intensity - 0.5) < 1e-9)
        #expect(abs(manager.whitepoint - 0.6) < 1e-9)

        loc.coordinate = (0, 0)
        manager.applyAdaptive()
        #expect(abs(manager.intensity - 0.5) < 1e-9)
        #expect(abs(manager.whitepoint - 0.6) < 1e-9)
    }

    // MARK: - Band invariant (lo ≤ hi, in range)

    @Test func modelEnforcesBandOrder() {
        let manager = makeManager()
        manager.adaptiveMin = 0.7
        manager.adaptiveMax = 0.4                // below min → min follows down
        #expect(manager.adaptiveMin <= manager.adaptiveMax)
        #expect(abs(manager.adaptiveMax - 0.4) < 1e-9)

        manager.adaptiveWpMax = 0.5
        manager.adaptiveWpMin = 0.8              // above max → max follows up
        #expect(manager.adaptiveWpMin <= manager.adaptiveWpMax)
        #expect(abs(manager.adaptiveWpMin - 0.8) < 1e-9)
    }

    @Test func modelClampsBandToRange() {
        let manager = makeManager()
        manager.adaptiveMax = 1.5
        #expect(manager.adaptiveMax == 1.0)
        manager.adaptiveMin = -0.5
        #expect(manager.adaptiveMin == 0.0)
        manager.adaptiveWpMin = 0.1
        #expect(manager.adaptiveWpMin == 0.25)
    }

    @Test func persistedInvertedBandIsNormalizedAtLaunch() {
        let d = freshDefaults()
        d.set(0.9, forKey: "redlight.adaptiveMin")   // saved backwards
        d.set(0.2, forKey: "redlight.adaptiveMax")
        let manager = makeManager(defaults: d)
        #expect(manager.adaptiveMin <= manager.adaptiveMax)
        #expect(abs(manager.adaptiveMin - 0.2) < 1e-9)
        #expect(abs(manager.adaptiveMax - 0.9) < 1e-9)
    }

    // MARK: - Band change coalescing

    @Test func bandChangeIsCoalescedUntilFlush() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true           // banded day = 1.0
        #expect(abs(manager.intensity - 1.0) < 1e-9)

        manager.adaptiveMax = 0.6                // mid-drag: deferred, no recompute yet
        #expect(abs(manager.intensity - 1.0) < 1e-9)

        manager.flushBandRefresh()               // drag settles
        #expect(abs(manager.intensity - 0.6) < 1e-9)   // re-clamped into the new band
    }

    @Test func endPreviewFlushesPendingBandChange() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.toggle(1)
        manager.adaptiveEnabled = true

        manager.adaptiveMax = 0.6                // marker drag…
        manager.previewIntensity(0.6)
        manager.endPreview()                     // …released

        #expect(abs(manager.intensity - 0.6) < 1e-9)
        #expect(mock.applyCalls.last?.intensity == Float(0.6))   // filter reverted to applied value
    }

    // MARK: - Adaptive off / presets

    @Test func disablingAdaptivePreservesOffsetsAndHoldsLiveValues() {
        let d = freshDefaults()
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(defaults: d, location: loc, now: { noon })
        manager.intensity = 0.6                 // saved manual target
        manager.adaptiveEnabled = true
        manager.intensity = 0.8                  // offset −0.2, persisted

        manager.adaptiveEnabled = false

        #expect(abs(d.double(forKey: "redlight.adaptiveOffsetIntensity") + 0.2) < 1e-9)
        #expect(manager.adaptiveStatusText.isEmpty)
        #expect(abs(manager.intensity - 0.8) < 1e-9)
        #expect(d.object(forKey: "redlight.colorPercent") as? Int == 80)

        manager.adaptiveEnabled = true
        #expect(abs(manager.intensity - 0.8) < 1e-9)   // same valid target stays continuous
    }

    @Test func saveToPresetWhileAdaptiveKeepsAdaptiveDriving() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true           // day → intensity 1.0

        manager.saveToPreset(4)                  // redefine Late = current (1.0, 1.0)

        #expect(manager.adaptiveEnabled == true)
        #expect(manager.activePresetIndex == nil)          // adaptive isn't a preset
        #expect(manager.presets[4].intensity == 1.0)
        // Day and Late anchors now coincide (flat curve) — the mapping must not
        // blow up or pin to the band max; the raw value clamps into the band.
        manager.applyAdaptive()
        #expect(manager.intensity >= 0.0 && manager.intensity <= 1.0)
    }

    @Test func savingAdjustedAdaptivePresetDoesNotDoubleApplyOffset() throws {
        let base = ISO8601DateFormatter().date(from: "2025-07-14T00:15:30Z")!
        let latitude = 36.1627, longitude = -86.7816
        let cycle = SunCycle(now: base, latitude: latitude, longitude: longitude)
        let sunset = try #require(cycle.nextEvent)
        let date = base.addingTimeInterval(sunset.seconds)
        let loc = FakeLocationProvider(); loc.coordinate = (latitude, longitude)
        let manager = makeManager(location: loc, now: { date })
        manager.adaptiveEnabled = true
        manager.intensity = 0.6
        manager.whitepoint = 0.7

        manager.saveToPreset(2)

        #expect(abs(manager.intensity - 0.6) < 1e-9)
        #expect(abs(manager.whitepoint - 0.7) < 1e-9)
        #expect(abs(manager.presets[2].intensity - 0.6) < 1e-9)
        #expect(abs(manager.presets[2].whitepoint - 0.7) < 1e-9)
    }

    @Test func adjustedAdaptiveSampleMatchesLiveDisplay() {
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true
        manager.intensity = 0.75
        let elevation = SolarCalculator.elevation(at: noon, latitude: 0, longitude: 0)
        let minimum = SolarCalculator.elevationAtSolarMidnight(
            at: noon, latitude: 0, longitude: 0)

        let maximum = SolarCalculator.elevationAtSolarNoon(at: noon, latitude: 0, longitude: 0)

        let sample = manager.adaptiveIntensity(at: elevation, minElevation: minimum, maxElevation: maximum)

        #expect(abs(sample - manager.intensity) < 1e-9)
    }

    @Test func saveToPresetWhenManualMarksPresetActive() {
        let manager = makeManager()
        manager.intensity = 0.42
        manager.saveToPreset(1)
        #expect(manager.presets[1].intensity == 0.42)
        #expect(manager.activePresetIndex == 1)
    }

    // MARK: - Display list robustness

    @Test func duplicateDisplayIDsDoNotTrap() {
        let manager = makeManager(displayIDs: [1, 1, 2])   // used to trap uniqueKeysWithValues
        #expect(manager.displays.map(\.id) == [1, 2])
    }

    @Test func failedDisplayQueryPreservesTopologyUntilAConfirmedDisconnect() {
        var ids: [CGDirectDisplayID]? = [1]
        let manager = DisplayManager(
            gamma: mock, getDisplayIDs: { ids }, getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(),
            location: FakeLocationProvider())
        manager.toggle(1)
        mock.restoreAllCount = 0

        ids = nil
        manager.refreshDisplays()
        manager.handleDisplayWake()
        manager.completeDisplayRecovery()
        #expect(manager.displays.map(\.id) == [1])
        #expect(manager.isOn)
        #expect(mock.restoreAllCount == 0)

        ids = []
        manager.refreshDisplays()
        #expect(manager.displays.isEmpty)
        #expect(mock.restoreAllCount == 1)
    }

    @Test func disconnectingActiveDisplayClearsItsGammaSnapshot() {
        var ids: [CGDirectDisplayID] = [1, 2]
        let manager = DisplayManager(
            gamma: mock,
            getDisplayIDs: { ids },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: freshDefaults(),
            location: FakeLocationProvider()
        )
        manager.intensity = 0.7
        manager.toggle(2)
        mock.restoreCalls.removeAll()
        mock.restoreAllCount = 0

        ids = [1]
        manager.refreshDisplays()

        #expect(mock.restoreAllCount == 1)
        #expect(manager.displays.map(\.id) == [1])
    }

    @Test func reconnectedMonitorRecapturesColorSyncBeforeReapplyingFilter() {
        // Power-cycling a third-party panel removes and re-adds its display. The GPU LUT and
        // ColorSync profile are reset on reconnect, so any earlier snapshot is stale: writing
        // it back on disable leaves a residual red cast. ColorSync-restore + recapture, then
        // re-apply, matches what Quit does.
        var ids: [CGDirectDisplayID] = [1, 2]
        let manager = DisplayManager(
            gamma: mock,
            getDisplayIDs: { ids },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: freshDefaults(),
            location: FakeLocationProvider()
        )
        manager.intensity = 0.4
        manager.toggle(2)
        manager.completeDisplayTransitions()
        ids = [1]
        manager.refreshDisplays()
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()
        mock.restoreAllCount = 0

        ids = [1, 2]
        manager.refreshDisplays()

        #expect(mock.restoreAllCount == 1)
        #expect(mock.applyCalls.contains { call in
            call.displayID == 2 && abs(call.intensity - 0.4) < 0.0001
        })
    }

    @Test func screenParameterChangeWithSameDisplaysDoesNotResetColorSync() {
        // Dock show/hide, resolution changes and window minimize all post the screen-
        // parameters notification without touching the display set. Resetting ColorSync and
        // re-applying there is a visible flicker.
        let manager = makeManager()
        manager.intensity = 0.4
        manager.toggle(1)
        manager.completeDisplayTransitions()
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()
        mock.restoreAllCount = 0

        manager.refreshDisplays()

        #expect(mock.restoreAllCount == 0)
        #expect(mock.restoreCalls.isEmpty)
    }

    @Test func adaptiveStartupAppliesCurrentCurveWithoutPersistedValueFlash() {
        let d = freshDefaults()
        d.set(true, forKey: "redlight.display.1.enabled")
        d.set(true, forKey: "redlight.adaptiveEnabled")
        d.set(1.0, forKey: "redlight.intensity")
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)

        _ = makeManager(defaults: d, location: loc, now: { midnight })

        #expect(mock.applyCalls.count == 1)
        #expect(mock.applyCalls[0].intensity < 0.5)
    }

    @Test func launchWithAnImmediateNewFixDoesNotFadeInFromTheStalePersistedValue() {
        let defaults = freshDefaults()
        defaults.set(true, forKey: "redlight.adaptiveEnabled")
        defaults.set(0.0, forKey: "redlight.intensity")      // last saved at night
        defaults.set(0.3, forKey: "redlight.whitepoint")
        defaults.set(true, forKey: "redlight.display.1.enabled")
        let loc = ImmediateFixLocationProvider()
        loc.coordinate = (0, 0)
        loc.pendingFix = (0, 10)                              // the Mac moved since last launch
        let noon = ISO8601DateFormatter().date(from: "2025-03-21T12:00:00Z")!
        let manager = makeManager(
            defaults: defaults, location: loc, now: { noon },
            transitionDuration: 2, displayTransitionDuration: 0.7)

        // Midday is Day at both coordinates: the launch fade-in must show no red at all.
        #expect(manager.intensity == 1)
        manager.advanceDisplayTransitions(toProgress: 0.5)
        manager.completeDisplayTransitions()
        #expect(mock.applyCalls.isEmpty)
        #expect(!manager.commandIsFading)
    }

    @Test func adaptiveRetriesApproximateLocationUntilAPreciseFixArrives() {
        var date = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let loc = FakeLocationProvider()
        loc.coordinate = (41.8, -87.6)
        loc.isApproximate = true
        let manager = makeManager(location: loc, now: { date })
        manager.adaptiveEnabled = true
        #expect(loc.requestCount == 1)

        date.addTimeInterval(3_599)
        manager.applyAdaptive()
        #expect(loc.requestCount == 1)

        date.addTimeInterval(2)
        manager.applyAdaptive()
        #expect(loc.requestCount == 2)
    }

    @Test func approximateFixStillPublishesCoordinateForTheSunArc() {
        let loc = FakeLocationProvider()
        loc.coordinate = (41.8, -87.6)
        loc.isApproximate = true
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true

        #expect(manager.coordinate != nil)
        #expect(manager.adaptiveStatusText.contains("time zone"))
        #expect(!manager.adaptiveStatusText.contains("Locating"))
    }

    @Test func adaptiveRetriesMissingLocationWithoutContinuousPolling() {
        var date = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let loc = FakeLocationProvider()
        let manager = makeManager(location: loc, now: { date })
        manager.adaptiveEnabled = true
        #expect(loc.requestCount == 1)

        date.addTimeInterval(3_599)
        manager.applyAdaptive()
        #expect(loc.requestCount == 1)

        date.addTimeInterval(2)
        manager.applyAdaptive()
        #expect(loc.requestCount == 2)
    }

    @Test func deniedLocationStillFollowsTheSunFromTheTimeZoneFallback() {
        // A user who declines the permission prompt should not lose Adaptive entirely;
        // the time-zone city is good enough for the solar curve.
        let loc = FakeLocationProvider()
        loc.authorization = .denied
        loc.coordinate = (41.8, -87.6)
        loc.isApproximate = true
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T18:00:00Z")!
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true

        #expect(manager.coordinate != nil)
        #expect(manager.adaptiveStatusText.hasPrefix("Following the sun"))
        #expect(manager.adaptiveStatusText.contains("time zone"))
        #expect(loc.requestCount == 0)   // nothing to ask for once denied
    }

    @Test func deniedLocationWithNoCoordinateAsksForPermission() {
        let loc = FakeLocationProvider()
        loc.authorization = .denied
        let manager = makeManager(location: loc)
        manager.adaptiveEnabled = true

        #expect(manager.coordinate == nil)
        #expect(manager.adaptiveStatusText == "Location needed")
    }

    @Test func turningAdaptiveOffCancelsAnyPendingLocationRequest() {
        let loc = FakeLocationProvider()
        let manager = makeManager(location: loc)
        manager.adaptiveEnabled = true
        #expect(loc.requestCount == 1)

        manager.adaptiveEnabled = false

        #expect(loc.cancelCount == 1)
    }

    @Test func betterLocationFixFadesToTheNewTargetInsteadOfStepping() throws {
        // Time-zone city → precise fix (or a move while asleep) can shift the solar target
        // by several degrees. That must be a 2 s fade, not a jump.
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)   // sun overhead → Day
        let manager = makeManager(location: loc, now: { noon }, transitionDuration: 1)
        manager.toggle(1)
        manager.adaptiveMax = 0.8                                     // Day → 0.8, so it's a real write
        manager.adaptiveEnabled = true
        manager.completeOutputTransition()
        let dayIntensity = try #require(mock.applyCalls.last).intensity
        #expect(abs(dayIntensity - 0.8) < 0.0001)
        mock.applyCalls.removeAll()

        loc.coordinate = (0, 180)                                     // solar midnight
        loc.onChange?()

        let first = try #require(mock.applyCalls.last)
        #expect(abs(first.intensity - dayIntensity) < 0.0001)        // fade starts where we were
        manager.completeOutputTransition()
        let settled = try #require(mock.applyCalls.last)
        #expect(settled.intensity < dayIntensity - 0.3)               // and lands on Night
    }

    @Test func corruptPersistedValuesAreClampedOnLoad() {
        let d = freshDefaults()
        d.set(5.0, forKey: "redlight.intensity")
        d.set(-3.0, forKey: "redlight.whitepoint")
        let manager = makeManager(defaults: d)
        #expect(manager.intensity == 1.0)
        #expect(manager.whitepoint == 0.25)
    }

    @Test func nonFinitePersistedBandEndpointsUseTheirOwnDefaults() {
        let d = freshDefaults()
        d.set(Double.nan, forKey: "redlight.adaptiveMax")
        d.set(Double.infinity, forKey: "redlight.adaptiveWpMin")
        let manager = makeManager(defaults: d)
        #expect(manager.intensityBand == 0...1)
        #expect(manager.whitepointBand == DisplayManager.Defaults.whitepointMin...1)
    }

    @Test func activePresetOnLoadRequiresAValidIndexAndMatchingSettings() {
        let defaults = freshDefaults()
        defaults.set(1.0, forKey: "redlight.intensity")
        defaults.set(1.0, forKey: "redlight.whitepoint")
        defaults.set("bad", forKey: "redlight.activePresetIndex")
        #expect(makeManager(defaults: defaults).activePresetIndex == nil)
        defaults.set(4, forKey: "redlight.activePresetIndex")
        #expect(makeManager(defaults: defaults).activePresetIndex == nil)
        defaults.set(0, forKey: "redlight.activePresetIndex")
        #expect(makeManager(defaults: defaults).activePresetIndex == 0)
    }

    @Test func corruptPresetsAndOffsetsAreSanitizedOnLoad() throws {
        let d = freshDefaults()
        var presets = Preset.defaults
        presets[2].intensity = 3.0
        presets[3].whitepoint = 0.0
        d.set(try JSONEncoder().encode(presets), forKey: "redlight.presets")
        d.set(Double.nan, forKey: "redlight.adaptiveOffsetIntensity")
        d.set(9.0, forKey: "redlight.adaptiveOffsetWhitepoint")
        d.set(Double.infinity, forKey: "redlight.pendingAdaptiveIntensity")
        d.set(-2.0, forKey: "redlight.pendingAdaptiveWhitepoint")
        let manager = makeManager(defaults: d)

        #expect(manager.presets[2].intensity == 1.0)
        #expect(manager.presets[3].whitepoint == 0.25)
        #expect(manager.adaptiveIntensityAdjustment == 0)
        manager.applyPreset(2)
        #expect(manager.intensity == 1.0)
        #expect(mock.applyCalls.allSatisfy { $0.intensity <= 1 && $0.whitepoint >= 0.25 })
    }

    /// Presets as a version that still called the last one "Deep Red" saved them.
    private func presetsSavedBeforeTheRename() -> [Preset] {
        var presets = Preset.defaults
        presets[4].name = "Deep Red"
        return presets
    }

    private func savedPresets(_ defaults: UserDefaults) throws -> [Preset] {
        try JSONDecoder().decode([Preset].self, from: #require(defaults.data(forKey: "redlight.presets")))
    }

    @Test func savedDeepRedPresetIsRenamedToLateAndPersisted() throws {
        #expect(Preset.defaults.map(\.name) == ["Day", "Warm", "Sunset", "Night", "Late"])
        let d = freshDefaults()
        d.set(try JSONEncoder().encode(presetsSavedBeforeTheRename()), forKey: "redlight.presets")

        let manager = makeManager(defaults: d)
        #expect(manager.presets == Preset.defaults)
        // Saved at load, before anything else changes a setting.
        #expect(try savedPresets(d) == Preset.defaults)
        #expect(makeManager(defaults: d).presets == Preset.defaults)
    }

    @Test func migratingTheDeepRedNameKeepsTheSavedValues() throws {
        let d = freshDefaults()
        var saved = presetsSavedBeforeTheRename()
        saved[1] = Preset(name: "Warm", intensity: 0.62, whitepoint: 0.8)
        saved[4].intensity = 0.1
        saved[4].whitepoint = 0.4
        d.set(try JSONEncoder().encode(saved), forKey: "redlight.presets")
        d.set(0.1, forKey: "redlight.intensity")
        d.set(0.4, forKey: "redlight.whitepoint")
        d.set(4, forKey: "redlight.activePresetIndex")

        var expected = saved
        expected[4].name = "Late"
        let manager = makeManager(defaults: d)
        #expect(manager.presets == expected)
        #expect(manager.presets[4] == Preset(name: "Late", intensity: 0.1, whitepoint: 0.4))
        #expect(manager.activePresetIndex == 4)
        #expect(try savedPresets(d) == expected)
    }

    @Test func otherSavedPresetNamesAreLeftAlone() throws {
        #expect(makeManager().presets.last?.name == "Late")
        // Only the exact old default name in the last slot is migrated.
        for name in ["Late", "deep red", "Deep Red ", "Deeper Red", "Mine", ""] {
            let d = freshDefaults()
            var saved = Preset.defaults
            saved[0].name = "Deep Red"
            saved[4] = Preset(name: name, intensity: 0.1, whitepoint: 0.4)
            let data = try JSONEncoder().encode(saved)
            d.set(data, forKey: "redlight.presets")

            #expect(makeManager(defaults: d).presets == saved)
            #expect(d.data(forKey: "redlight.presets") == data)
        }
    }

    @Test func hiddenAdaptiveNudgeKeepsResetEnabledWhileAdaptiveIsOff() {
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeManager(location: loc, now: { midnight })
        manager.adaptiveEnabled = true
        manager.intensity = max(0, manager.intensity - 0.2)
        #expect(manager.adaptiveIntensityAdjustment != 0)

        manager.adaptiveEnabled = false
        manager.intensity = 1.0
        #expect(!manager.intensityIsDefault)

        manager.resetIntensity()
        #expect(manager.intensityIsDefault)
        #expect(manager.adaptiveIntensityAdjustment == 0)
    }

    @Test func toggleReversesFromTheRenderedFrameAfterAStall() {
        var uptime: TimeInterval = 100
        let manager = makeManager(displayTransitionDuration: 1, transitionUptime: { uptime })
        manager.intensity = 0
        manager.toggle(1)                // fade in 0 → 1
        uptime += 0.5
        manager.tickDisplayTransitions() // renders amount 0.5
        uptime += 0.4                    // run loop stalls; no frame at 0.9
        mock.applyCalls.removeAll()

        manager.toggle(1)                // fade out must start from 0.5, not ~0.97
        manager.tickDisplayTransitions()

        let first = try! #require(mock.applyCalls.first)
        #expect(abs(first.intensity - 0.5) < 0.001)
    }

    @Test func solarNoonHasNoStepWhereTheSunStaysLow() {
        // 64°N in December: the sun peaks near +2.6°, below both Day anchors. The curve
        // slides so noon is still Day, and morning and evening agree there.
        let iso = ISO8601DateFormatter()
        var clock = iso.date(from: "2025-12-21T11:40:00Z")!   // ~20 min before solar noon at 0°
        let loc = FakeLocationProvider(); loc.coordinate = (64, 0)
        let manager = makeManager(location: loc, now: { clock })
        manager.toggle(1)
        manager.adaptiveEnabled = true
        var previous = manager.intensity
        var largestStep = 0.0, peak = 0.0
        var sawEvening = false
        while clock < iso.date(from: "2025-12-21T12:20:00Z")! {
            clock.addTimeInterval(5)
            manager.applyAdaptive()
            largestStep = max(largestStep, abs(manager.intensity - previous))
            peak = max(peak, manager.intensity)
            previous = manager.intensity
            if !SolarCalculator.isRising(at: clock, longitude: 0) { sawEvening = true }
        }
        #expect(sawEvening)
        #expect(peak > 0.99)   // Day at the instant of solar noon, between two ticks
        #expect(largestStep < 0.005)
    }

    @Test func wakeRefreshesLocationAndAppliesAdaptiveOnce() {
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeManager(location: loc, now: { midnight })
        manager.toggle(1)
        manager.adaptiveEnabled = true
        mock.applyCalls.removeAll()

        manager.handleWake()

        #expect(loc.requestCount == 2)
        #expect(mock.applyCalls.count == 1)
    }

    /// Asleep in the evening, awake in the morning: nobody has seen the screen since it
    /// slept, so the first frame is the morning's target, not a fade from last night's.
    @Test func wakeAfterTheSunTurnedShowsTheNewTargetWithoutAFade() throws {
        let iso = ISO8601DateFormatter()
        var clock = iso.date(from: "2025-03-20T20:00:00Z")!
        var uptime: TimeInterval = 10
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeManager(
            location: loc, now: { clock }, transitionDuration: 2, transitionUptime: { uptime })
        manager.toggle(1)
        manager.adaptiveEnabled = true
        uptime += 3
        manager.tickTransitions()
        let evening = try #require(mock.applyCalls.last)

        clock = iso.date(from: "2025-03-21T06:30:00Z")!
        mock.applyCalls.removeAll()
        mock.restoreCalls.removeAll()
        manager.handleWake()
        let morning = manager.effectiveTarget
        try #require(abs(morning.intensity - Double(evening.intensity)) > 0.01
                     || abs(morning.whitepoint - Double(evening.whitepoint)) > 0.01)
        #expect(!manager.commandIsFading)
        // A neutral frame is a restore rather than a filter write.
        let frame = mock.applyCalls.last.map { (Double($0.intensity), Double($0.whitepoint)) }
            ?? (mock.restoreCalls.last == 1 ? (1, 1) : (.nan, .nan))
        #expect(abs(frame.0 - morning.intensity) < 0.0001)
        #expect(abs(frame.1 - morning.whitepoint) < 0.0001)
    }

    // MARK: - Preset fade with Adaptive off

    @Test func presetFadesOnTheRenderClockWithAdaptiveOff() throws {
        var uptime: TimeInterval = 50
        let d = freshDefaults()
        let manager = makeManager(defaults: d, transitionDuration: 2, transitionUptime: { uptime })
        manager.toggle(1)
        manager.intensity = 0.9
        manager.whitepoint = 0.9
        mock.applyCalls.removeAll()

        manager.applyPreset(4)   // Late: 0.0 / 0.3

        // Model, persistence and the command target land on the preset at once…
        #expect(manager.intensity == 0.0)
        #expect(manager.whitepoint == Preset.defaults[4].whitepoint)
        #expect(manager.activePresetIndex == 4)
        #expect(d.object(forKey: "redlight.colorPercent") as? Int == 0)
        #expect(d.object(forKey: "redlight.whitepointPercent") as? Int == 7)
        #expect(manager.commandIsFading)
        // …while the display starts from the frame that was showing.
        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.9) < 0.0001)
        #expect(abs(Double(call.whitepoint) - WhitepointScale.output(percent: 87)) < 0.0001)

        // The shared render clock moves it; no Adaptive timer is running.
        uptime += 1; manager.tickTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.45) < 0.0001)
        #expect(abs(Double(call.whitepoint) - (WhitepointScale.output(percent: 87) + Preset.defaults[4].whitepoint) / 2) < 0.0001)
        #expect(manager.commandIsFading)

        uptime += 1.5; manager.tickTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.0) < 0.0001)
        #expect(abs(Double(call.whitepoint) - Preset.defaults[4].whitepoint) < 0.0001)
        #expect(!manager.commandIsFading)
        #expect(!manager.adaptiveEnabled)
    }

    @Test func presetAlreadyOnScreenDoesNotStartAFade() {
        let manager = makeManager(transitionDuration: 2, transitionUptime: { 50 })
        manager.toggle(1)
        manager.intensity = 0.5
        manager.whitepoint = 0.65
        mock.applyCalls.removeAll()
        manager.applyPreset(2)   // Sunset: the same pair
        #expect(!manager.commandIsFading)
        #expect(manager.activePresetIndex == 2)
        #expect(mock.applyCalls.count == 1)
    }

    @Test func sliderMidPresetFadeTakesOverOnlyItsChannel() throws {
        var uptime: TimeInterval = 50
        let manager = makeManager(transitionDuration: 2, transitionUptime: { uptime })
        manager.toggle(1)
        manager.intensity = 0.9
        manager.whitepoint = 0.9
        manager.applyPreset(4)
        uptime += 0.5; manager.tickTransitions()
        let whitepointBeforeEdit = try #require(mock.applyCalls.last).whitepoint

        manager.intensity = 0.65

        var call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.65) < 0.0001)
        #expect(abs(call.whitepoint - whitepointBeforeEdit) < 0.0001)
        #expect(manager.activePresetIndex == nil)
        #expect(manager.commandIsFading)

        uptime += 2; manager.tickTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.65) < 0.0001)
        #expect(abs(Double(call.whitepoint) - Preset.defaults[4].whitepoint) < 0.0001)
        #expect(!manager.commandIsFading)
    }

    @Test func secondPresetMidFadeStartsFromTheShownFrame() throws {
        var uptime: TimeInterval = 50
        let manager = makeManager(transitionDuration: 2, transitionUptime: { uptime })
        manager.toggle(1)
        manager.intensity = 0.9
        manager.whitepoint = 0.9
        manager.applyPreset(4)
        uptime += 1; manager.tickTransitions()
        let shown = try #require(mock.applyCalls.last)

        manager.applyPreset(0)   // Day: 1.0 / 1.0

        var call = try #require(mock.applyCalls.last)
        #expect(abs(call.intensity - shown.intensity) < 0.0001)
        #expect(abs(call.whitepoint - shown.whitepoint) < 0.0001)
        #expect(manager.activePresetIndex == 0)
        #expect(manager.commandIsFading)
        uptime += 1; manager.tickTransitions()
        call = try #require(mock.applyCalls.last)
        #expect(abs(call.intensity - (shown.intensity + 1) / 2) < 0.0001)
        #expect(abs(call.whitepoint - (shown.whitepoint + 1) / 2) < 0.0001)
        uptime += 1; manager.tickTransitions()
        #expect(!manager.commandIsFading)
        #expect(mock.restoreCalls.last == 1)   // neutral Day leaves ColorSync untouched
    }

    @Test func presetWhilePausedIsSavedAndShowsOnResume() throws {
        var uptime: TimeInterval = 50
        let d = freshDefaults()
        let manager = makeManager(defaults: d, transitionDuration: 2, transitionUptime: { uptime })
        manager.toggle(1)
        manager.intensity = 0.9
        manager.whitepoint = 0.9
        #expect(manager.pause())
        mock.applyCalls.removeAll()

        manager.applyPreset(3)   // Night: 0.25 / 0.45

        #expect(manager.intensity == 0.25)
        #expect(d.object(forKey: "redlight.colorPercent") as? Int == 25)
        #expect(manager.activePresetIndex == 3)
        // The output still moves (and reports it), so a resume mid-way shows a real frame.
        #expect(manager.commandIsFading)
        uptime += 1; manager.tickTransitions()
        #expect(mock.applyCalls.isEmpty)   // the paused display stays untinted throughout
        uptime += 2; manager.tickTransitions()
        #expect(!manager.commandIsFading)

        manager.resume()
        let call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.25) < 0.0001)
        #expect(abs(Double(call.whitepoint) - Preset.defaults[3].whitepoint) < 0.0001)
    }

    @Test func presetWithFilterOffIsSavedAndShowsWhenTurnedOn() throws {
        var uptime: TimeInterval = 50
        let manager = makeManager(transitionDuration: 2, transitionUptime: { uptime })
        manager.intensity = 0.9
        mock.applyCalls.removeAll()

        manager.applyPreset(3)
        #expect(manager.commandIsFading)
        uptime += 1; manager.tickTransitions()
        #expect(mock.applyCalls.isEmpty)

        uptime += 2; manager.tickTransitions()
        manager.toggle(1)
        let call = try #require(mock.applyCalls.last)
        #expect(abs(Double(call.intensity) - 0.25) < 0.0001)
        #expect(abs(Double(call.whitepoint) - Preset.defaults[3].whitepoint) < 0.0001)
    }

    // MARK: - Next solar event

    func makeSolarManager(
        location: FakeLocationProvider,
        now: @escaping () -> Date,
        nextSolarEvent: @escaping (Date, Double, Double) -> SunCycle.Event?
    ) -> DisplayManager {
        DisplayManager(
            gamma: mock,
            getDisplayIDs: { [1] },
            getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) },
            defaults: freshDefaults(),
            location: location,
            now: now,
            nextSolarEvent: nextSolarEvent,
            adaptiveTransitionDuration: 0,
            displayTransitionDuration: 0)
    }

    @Test func nextSolarEventDurationsReadInWholeMinutes() {
        func text(_ seconds: TimeInterval) -> String {
            DisplayManager.describeNextSolarEvent("sunset", in: seconds)
        }
        #expect(text(-5) == "Sunset in under a minute")
        #expect(text(0) == "Sunset in under a minute")
        #expect(text(59.9) == "Sunset in under a minute")
        #expect(text(60) == "Sunset in 1 m")
        #expect(text(8 * 60 + 59) == "Sunset in 8 m")
        #expect(text(3599) == "Sunset in 59 m")
        #expect(text(3600) == "Sunset in 1 h")
        #expect(text(3660) == "Sunset in 1 h 1 m")
        #expect(text(72 * 60 + 30) == "Sunset in 1 h 12 m")
        #expect(text(2 * 3600) == "Sunset in 2 h")
        #expect(text(.nan) == "Sunset in under a minute")
        #expect(DisplayManager.describeNextSolarEvent("civil dusk", in: 480) == "Civil dusk in 8 m")
        #expect(DisplayManager.describeNextSolarEvent("first light", in: 600) == "First light in 10 m")
    }

    @Test func nextSolarEventIsScannedOnceAndCountsDownOnTheTick() {
        let sunset = ISO8601DateFormatter().date(from: "2025-03-20T18:00:00Z")!
        var clock = sunset.addingTimeInterval(-3630)
        var scans = 0
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeSolarManager(location: loc, now: { clock }) { date, _, _ in
            scans += 1
            return SunCycle.Event(label: "sunset", seconds: sunset.timeIntervalSince(date), elevation: 0)
        }
        #expect(manager.nextSolarEventText == nil)

        manager.adaptiveEnabled = true
        #expect(scans == 1)
        #expect(manager.nextSolarEventText == "Sunset in 1 h")
        #expect(manager.adaptiveStatusText.hasPrefix("Following the sun · "))
        #expect(!manager.adaptiveStatusText.contains("Sunset"))

        // A 5 s tick inside the same minute neither rescans nor invalidates observers.
        let invalidated = ObservationFlag()
        withObservationTracking { _ = manager.nextSolarEventText } onChange: { invalidated.fired = true }
        clock += 5; manager.applyAdaptive()
        #expect(!invalidated.fired)
        #expect(scans == 1)

        for _ in 0..<7 { clock += 5; manager.applyAdaptive() }   // 3590 s left
        #expect(invalidated.fired)
        #expect(manager.nextSolarEventText == "Sunset in 59 m")
        #expect(scans == 1)
    }

    @Test func aTickWithoutALocationInvalidatesNothingUntilSomethingChanges() {
        let location = FakeLocationProvider()
        location.authorization = .denied
        let manager = makeManager(location: location)
        manager.adaptiveEnabled = true
        #expect(manager.coordinate == nil)
        #expect(manager.adaptiveStatusText == "Location needed")

        // The 5 s tick with nothing new: no observer of the headline's inputs is told.
        let idle = ObservationFlag()
        withObservationTracking {
            _ = manager.adaptiveStatusText
            _ = manager.coordinate
            _ = manager.nextSolarEventText
        } onChange: { idle.fired = true }
        for _ in 0..<3 { manager.applyAdaptive() }
        #expect(!idle.fired)

        // A change is still told: the prompt is answered differently, then a fix arrives.
        let status = ObservationFlag()
        withObservationTracking { _ = manager.adaptiveStatusText } onChange: { status.fired = true }
        location.authorization = .notDetermined
        manager.applyAdaptive()
        #expect(status.fired)
        #expect(manager.adaptiveStatusText == "Locating…")

        let fix = ObservationFlag()
        withObservationTracking { _ = manager.coordinate } onChange: { fix.fired = true }
        location.coordinate = (41.88, -87.63)
        manager.applyAdaptive()
        #expect(fix.fired)
        #expect(manager.coordinate?.latitude == 41.88)

        // And losing it again is told once, not on every tick after.
        let lost = ObservationFlag()
        withObservationTracking { _ = manager.coordinate } onChange: { lost.fired = true }
        location.coordinate = nil
        manager.applyAdaptive()
        #expect(lost.fired)
        #expect(manager.coordinate == nil)
        let after = ObservationFlag()
        withObservationTracking {
            _ = manager.coordinate
            _ = manager.adaptiveStatusText
        } onChange: { after.fired = true }
        manager.applyAdaptive()
        #expect(!after.fired)
    }

    @Test func nextSolarEventRescansOnlyAfterItPassesOrTheCoordinateMoves() {
        let iso = ISO8601DateFormatter()
        let events = [
            (date: iso.date(from: "2025-03-20T18:00:00Z")!, label: "sunset"),
            (date: iso.date(from: "2025-03-20T18:20:00Z")!, label: "civil dusk"),
        ]
        var clock = iso.date(from: "2025-03-20T17:50:00Z")!
        var scans: [(Double, Double)] = []
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeSolarManager(location: loc, now: { clock }) { date, lat, lon in
            scans.append((lat, lon))
            guard let next = events.first(where: { $0.date > date }) else { return nil }
            return SunCycle.Event(label: next.label, seconds: next.date.timeIntervalSince(date), elevation: 0)
        }
        manager.adaptiveEnabled = true
        #expect(manager.nextSolarEventText == "Sunset in 10 m")

        clock = iso.date(from: "2025-03-20T18:00:30Z")!
        manager.applyAdaptive()
        #expect(scans.count == 2)
        #expect(manager.nextSolarEventText == "Civil dusk in 19 m")
        manager.applyAdaptive()
        #expect(scans.count == 2)

        loc.coordinate = (10, 20)
        loc.onChange?()
        #expect(scans.count == 3)
        #expect(scans.last?.0 == 10 && scans.last?.1 == 20)

        // A clock set backwards cannot leave a countdown hours too long.
        clock = iso.date(from: "2025-03-20T17:00:00Z")!
        manager.applyAdaptive()
        #expect(scans.count == 4)
        #expect(manager.nextSolarEventText == "Sunset in 1 h")
    }

    @Test func adjustmentsDuringLocationLossSurviveTheNextFix() {
        let noon = ISO8601DateFormatter().date(from: "2025-03-20T12:00:00Z")!
        let location = FakeLocationProvider()
        location.coordinate = (0, 0)
        let manager = makeManager(location: location, now: { noon })
        manager.adaptiveEnabled = true
        location.coordinate = nil
        location.onChange?()
        manager.intensity = 0.6
        manager.whitepoint = 0.75

        location.coordinate = (0, 180)
        location.onChange?()
        #expect(abs(manager.intensity - 0.6) < 0.000001)
        #expect(abs(manager.whitepoint - WhitepointScale.output(percent: 67)) < 0.000001)
    }

    @Test func nextSolarEventFollowsAdaptiveAndTheCoordinate() {
        let sunset = ISO8601DateFormatter().date(from: "2025-03-20T18:00:00Z")!
        let clock = sunset.addingTimeInterval(-600)
        var scans = 0
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeSolarManager(location: loc, now: { clock }) { date, _, _ in
            scans += 1
            return SunCycle.Event(label: "sunset", seconds: sunset.timeIntervalSince(date), elevation: 0)
        }
        manager.adaptiveEnabled = true
        #expect(manager.nextSolarEventText == "Sunset in 10 m")

        manager.adaptiveEnabled = false
        #expect(manager.nextSolarEventText == nil)
        manager.adaptiveEnabled = true
        #expect(scans == 2)   // turning Adaptive on always recomputes
        #expect(manager.nextSolarEventText == "Sunset in 10 m")

        manager.applyPreset(2)   // bypasses the Adaptive didSet
        #expect(manager.nextSolarEventText == nil)

        loc.coordinate = nil
        manager.adaptiveEnabled = true
        #expect(manager.adaptiveStatusText == "Locating…")
        #expect(manager.nextSolarEventText == nil)
    }

    @Test func noSolarEventAheadIsCachedUntilTheScanHorizon() {
        var clock = ISO8601DateFormatter().date(from: "2025-06-21T12:00:00Z")!
        var scans = 0
        let loc = FakeLocationProvider(); loc.coordinate = (89.9, 0)
        let manager = makeSolarManager(location: loc, now: { clock }) { _, _, _ in
            scans += 1
            return nil
        }
        manager.adaptiveEnabled = true
        #expect(manager.nextSolarEventText == nil)
        for _ in 0..<20 { clock += 5; manager.applyAdaptive() }
        #expect(scans == 1)

        clock += 86_400
        manager.applyAdaptive()
        #expect(scans == 2)
    }

    @Test func nextSolarEventUsesNamedTwilightCrossings() throws {
        // Equator mid-afternoon: the raw next curve anchor is the unnamed +12°. The popover
        // names the next horizon or twilight crossing instead: sunset, a little after 18:00.
        let afternoon = ISO8601DateFormatter().date(from: "2025-03-20T15:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeManager(location: loc, now: { afternoon })
        manager.adaptiveEnabled = true
        let text = try #require(manager.nextSolarEventText)
        #expect(text.hasPrefix("Sunset in 3 h "))
        #expect(!text.lowercased().contains("transition"))

        let polar = FakeLocationProvider(); polar.coordinate = (89.9, 0)
        let polarDay = makeManager(location: polar, now: { afternoon.addingTimeInterval(93 * 86_400) })
        polarDay.adaptiveEnabled = true
        #expect(polarDay.nextSolarEventText == nil)
    }

    // MARK: - Read-only state for the popover

    @Test func locationSourceNamesWhereTheCoordinateComesFromAsTheStatusLineDoes() {
        let noon = ISO8601DateFormatter().date(from: "2025-03-21T12:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true
        #expect(manager.locationSource == .automatic)
        #expect(!manager.adaptiveStatusText.contains("time zone"))

        // Never had a fix: the time-zone city, whatever the permission says.
        loc.automaticIsApproximate = true
        loc.onChange?()
        #expect(manager.locationSource == .timeZone)
        #expect(manager.adaptiveStatusText.hasSuffix(" · time zone"))
        loc.authorization = .denied
        loc.onChange?()
        #expect(manager.locationSource == .timeZone)
        #expect(manager.adaptiveStatusText.hasSuffix(" · time zone"))

        // Permission withdrawn after a fix.
        loc.automaticIsApproximate = false
        loc.onChange?()
        #expect(manager.locationSource == .lastKnown)
        #expect(manager.adaptiveStatusText.hasSuffix(" · last known"))

        // The user's coordinate wins over both.
        manager.setManualLocation((41.88, -87.63))
        #expect(manager.locationSource == .manual)
        #expect(manager.adaptiveStatusText.hasSuffix(" · manual"))
        manager.setManualLocation(nil)
        #expect(manager.locationSource == .lastKnown)

        // Nothing to follow at all is still the automatic setting, not a stale fix.
        loc.coordinate = nil
        loc.onChange?()
        #expect(manager.locationSource == .automatic)
        #expect(manager.adaptiveStatusText == "Location needed")
    }

    @Test func locationSourceChangesReachAnObserver() {
        let noon = ISO8601DateFormatter().date(from: "2025-03-21T12:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeManager(location: loc, now: { noon })
        manager.adaptiveEnabled = true

        final class Flag: @unchecked Sendable { var changed = false }
        let fix = Flag()
        withObservationTracking { _ = manager.locationSource } onChange: { fix.changed = true }
        loc.automaticIsApproximate = true
        loc.onChange?()
        #expect(fix.changed)

        let manual = Flag()
        withObservationTracking { _ = manager.locationSource } onChange: { manual.changed = true }
        manager.setManualLocation((41.88, -87.63))
        #expect(manual.changed)
    }

    @Test func currentCoordinateIsTheProvidersEvenWhileAdaptiveIsOff() {
        let loc = FakeLocationProvider()
        let manager = makeManager(location: loc)
        #expect(manager.currentCoordinate == nil)

        // `coordinate` is only resolved by Adaptive; the provider already has a fix.
        loc.coordinate = (41.88, -87.63)
        #expect(manager.coordinate == nil)
        #expect(manager.currentCoordinate?.latitude == 41.88)
        #expect(manager.currentCoordinate?.longitude == -87.63)

        // It does not go stale when the fix moves after Adaptive stopped.
        manager.adaptiveEnabled = true
        manager.adaptiveEnabled = false
        loc.coordinate = (51.5, -0.13)
        #expect(manager.coordinate?.latitude == 41.88)
        #expect(manager.currentCoordinate?.latitude == 51.5)

        manager.setManualLocation((35.68, 139.69))
        #expect(manager.currentCoordinate?.latitude == 35.68)
    }

    /// Greenwich on the March equinox: solar noon is about 12:07 UTC and solar midnight
    /// about 00:07 UTC.
    private func bedtimeManager(now: @escaping () -> Date, location: FakeLocationProvider? = nil) -> DisplayManager {
        var utc = Calendar(identifier: .gregorian)
        utc.timeZone = TimeZone(identifier: "UTC")!
        let greenwich = FakeLocationProvider()
        greenwich.coordinate = (51.48, 0)
        return DisplayManager(
            gamma: mock, getDisplayIDs: { [1] }, getDisplayName: { "Display \($0)" },
            getDisplayPersistenceKey: { String($0) }, defaults: freshDefaults(),
            location: location ?? greenwich, now: now, calendar: utc,
            adaptiveTransitionDuration: 0, displayTransitionDuration: 0)
    }

    @Test func effectiveBedtimeIsTheBedtimeOnlyWhenTheRampWillUseIt() {
        let formatter = ISO8601DateFormatter()
        let morning = formatter.date(from: "2025-03-21T06:00:00Z")!
        let evening = formatter.date(from: "2025-03-21T20:00:00Z")!
        let late = formatter.date(from: "2025-03-21T23:30:00Z")!
        for now in [morning, evening, late] {
            let manager = bedtimeManager(now: { now })
            #expect(manager.effectiveBedtime == nil)   // none set

            // Used tonight: an evening time, and midnight, which is just before solar midnight.
            for (hour, minute) in [(22, 30), (14, 30), (0, 0)] {
                let bedtime = Bedtime(hour: hour, minute: minute)!
                manager.setBedtime(bedtime)
                #expect(manager.effectiveBedtime == bedtime, "\(bedtime.text) at \(now)")
            }
            // Ignored: after solar midnight, or less than one ramp after solar noon.
            for (hour, minute) in [(3, 0), (0, 30), (12, 30), (13, 30), (9, 0)] {
                let bedtime = Bedtime(hour: hour, minute: minute)!
                manager.setBedtime(bedtime)
                #expect(manager.bedtime == bedtime)
                #expect(manager.effectiveBedtime == nil, "\(bedtime.text) at \(now)")
            }
        }

        // Without a coordinate nothing follows the sun, so no bedtime applies either.
        let nowhere = bedtimeManager(now: { evening }, location: FakeLocationProvider())
        nowhere.setBedtime(Bedtime(hour: 22, minute: 30))
        #expect(nowhere.effectiveBedtime == nil)
    }

    @Test func effectiveBedtimeAgreesWithTheRampForEveryHalfHour() {
        var utc = Calendar(identifier: .gregorian)
        utc.timeZone = TimeZone(identifier: "UTC")!
        let morning = ISO8601DateFormatter().date(from: "2025-03-21T06:00:00Z")!
        let manager = bedtimeManager(now: { morning })
        let solarMidnight = SolarCalculator.nextSolarMidnight(after: morning, longitude: 0)
        for minute in stride(from: 0, to: 1440, by: 30) {
            let bedtime = Bedtime(minuteOfDay: minute)!
            manager.setBedtime(bedtime)
            // The ramp itself, sampled every five minutes up to this evening's solar midnight.
            let ramps = stride(from: 0.0, to: solarMidnight.timeIntervalSince(morning), by: 300).contains {
                BedtimeRamp.weights(at: morning.addingTimeInterval($0), bedtime: bedtime,
                                    solarMidnight: solarMidnight, calendar: utc).progress > 0
            }
            #expect((manager.effectiveBedtime != nil) == ramps, "\(bedtime.text)")
        }
    }

    @Test func autoSettingsDefaultsCoverOnlyTheLimitsAndTheNudge() {
        let midnight = ISO8601DateFormatter().date(from: "2025-03-21T00:00:00Z")!
        let loc = FakeLocationProvider(); loc.coordinate = (0, 0)
        let manager = makeManager(location: loc, now: { midnight })
        #expect(manager.intensityAutoSettingsAreDefault)
        #expect(manager.whitepointAutoSettingsAreDefault)

        // A preset moves the values, not the Auto limits or the nudge.
        manager.applyPreset(3)
        #expect(!manager.intensityIsDefault && !manager.whitepointIsDefault)
        #expect(manager.intensityAutoSettingsAreDefault)
        #expect(manager.whitepointAutoSettingsAreDefault)

        // A nudge made under Auto stays behind a preset chosen in Manual.
        manager.adaptiveEnabled = true
        manager.intensity = min(1, manager.intensity + 0.2)
        #expect(manager.adaptiveIntensityAdjustment != 0)
        manager.adaptiveEnabled = false
        manager.applyPreset(3)
        #expect(manager.activePresetIndex == 3)
        #expect(!manager.intensityAutoSettingsAreDefault)
        #expect(manager.whitepointAutoSettingsAreDefault)
        manager.resetIntensity()
        #expect(manager.intensityAutoSettingsAreDefault)

        // So do limits, per channel.
        manager.adaptiveWpMin = 0.5
        manager.applyPreset(3)
        #expect(manager.intensityAutoSettingsAreDefault)
        #expect(!manager.whitepointAutoSettingsAreDefault)
        manager.resetWhitepoint()
        #expect(manager.whitepointAutoSettingsAreDefault)
        manager.adaptiveMax = 0.8
        #expect(!manager.intensityAutoSettingsAreDefault)
    }
}
