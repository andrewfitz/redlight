import AppKit
import Testing
@testable import Redlight

/// Where the popover hangs from. On macOS 27 the status item's own window can sit away from
/// the icon the menu bar draws, and the popover followed that window across the screen.
@MainActor
struct StatusItemAnchorTests {
    /// A 1920 × 1080 display whose 24-point menu bar is at the top, and a second one beside it.
    let main = (frame: CGRect(x: 0, y: 0, width: 1920, height: 1080),
                visible: CGRect(x: 0, y: 0, width: 1920, height: 1056))
    let side = (frame: CGRect(x: 1920, y: 0, width: 1280, height: 800),
                visible: CGRect(x: 1920, y: 0, width: 1280, height: 776))
    var screens: [(frame: CGRect, visible: CGRect)] { [main, side] }
    let icon = CGRect(x: 1600, y: 1056, width: 30, height: 24)

    @Test func aButtonWhereItsIconIsIsTheAnchor() {
        let rect = StatusItemController.anchorRect(button: icon, click: CGPoint(x: 1612, y: 1068),
                                                   screens: screens, thickness: 24)
        #expect(rect == icon)
    }

    @Test func aButtonWindowAwayFromItsIconGivesWayToTheClick() {
        // The status item's window parked in the middle of the screen, as macOS 27 can leave it.
        let parked = CGRect(x: 1601, y: 437, width: 30, height: 24)
        let rect = StatusItemController.anchorRect(button: parked, click: CGPoint(x: 1490, y: 1070),
                                                   screens: screens, thickness: 24)
        #expect(rect == CGRect(x: 1475, y: 1056, width: 30, height: 24))
    }

    @Test func aButtonOnAnotherMenuBarGivesWayToTheClick() {
        // The window moved to the other display's menu bar, but the icon clicked is here.
        let elsewhere = CGRect(x: 3000, y: 776, width: 30, height: 24)
        let rect = StatusItemController.anchorRect(button: elsewhere, click: CGPoint(x: 1612, y: 1068),
                                                   screens: screens, thickness: 24)
        #expect(rect == CGRect(x: 1597, y: 1056, width: 30, height: 24))
    }

    @Test func theSlotStaysOnTheMenuBarItWasClickedIn() {
        let rect = StatusItemController.anchorRect(button: nil, click: CGPoint(x: 3195, y: 790),
                                                   screens: screens, thickness: 24)
        #expect(rect == CGRect(x: 3176, y: 776, width: 24, height: 24))
    }

    @Test func aHiddenMenuBarUsesTheBarsHeight() {
        // With the menu bar set to hide, the visible frame reaches the top of the screen.
        let hidden = (frame: main.frame, visible: main.frame)
        let rect = StatusItemController.anchorRect(button: nil, click: CGPoint(x: 900, y: 1075),
                                                   screens: [hidden], thickness: 24)
        #expect(rect == CGRect(x: 888, y: 1056, width: 24, height: 24))
    }

    @Test func withoutAClickTheButtonIsAllThereIs() {
        #expect(StatusItemController.anchorRect(button: icon, click: nil, screens: screens, thickness: 24) == icon)
        // A click outside every menu bar is not on the icon.
        #expect(StatusItemController.anchorRect(button: icon, click: CGPoint(x: 500, y: 500),
                                                screens: screens, thickness: 24) == icon)
        #expect(StatusItemController.anchorRect(button: nil, click: nil, screens: screens, thickness: 24) == nil)
    }

    @Test func theAnchorWindowTakesNoClicksOrFocus() {
        let window = PopoverAnchorWindow(rect: icon)
        defer { window.close() }
        #expect(window.ignoresMouseEvents)
        #expect(!window.canBecomeKey && !window.canBecomeMain)
        #expect(window.frame == icon)
        #expect(window.collectionBehavior.contains(.canJoinAllSpaces))
        #expect(window.collectionBehavior.contains(.fullScreenAuxiliary))
    }
}
