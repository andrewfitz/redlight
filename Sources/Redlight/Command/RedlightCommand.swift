import Foundation

enum CommandSwitch: String, Codable, Sendable, CaseIterable {
    case on, off, toggle

    func resolve(current: Bool) -> Bool {
        switch self {
        case .on: true
        case .off: false
        case .toggle: !current
        }
    }
}

enum CommandPeek: String, Codable, Sendable, CaseIterable {
    case on, off, tap, renew
}

/// "Learn my adjustments": the switch, or forgetting what was learned.
enum CommandLearn: String, Codable, Sendable, CaseIterable {
    /// `reset` keeps a backup of what it forgets; `restore` brings the newest back.
    case on, off, toggle, reset, restore
}

enum CommandChannel: String, Codable, Sendable, CaseIterable {
    case color, whitepoint

    /// User-facing name; the raw value stays the CLI and wire spelling.
    var displayName: String { self == .color ? "Color temp" : "White point" }
}
enum CommandAppearance: String, Codable, Sendable, CaseIterable { case light, dark, toggle }
enum CommandPreset: String, Codable, Sendable, CaseIterable {
    case day, warm, sunset, night
    /// The preset was named "Deep Red". The raw value is the wire and `--json` spelling,
    /// which same-protocol peers and saved scripts already use, so it keeps the old name.
    case late = "deep-red"

    var index: Int { Self.allCases.firstIndex(of: self)! }

    /// The spelling the CLI shows in help and plain-text status.
    var cliName: String { self == .late ? "late" : rawValue }

    /// Accepts the CLI spelling and the wire spelling, so `preset deep-red` keeps working.
    init?(cliName: String) {
        guard let preset = Self.allCases.first(where: { $0.cliName == cliName || $0.rawValue == cliName }) else {
            return nil
        }
        self = preset
    }
}

/// A pause with its own length. The plain `pause(.on)` stays the 30-minute default.
enum CommandPauseLength: Codable, Sendable, Equatable {
    /// Whole minutes, 1 through 1440 (24 hours).
    case minutes(Int)
    /// The next sunrise at the current location, within 25 hours.
    case untilSunrise

    static let minuteRange = 1...1440
}

enum CommandLocation: Codable, Sendable, Equatable {
    /// Core Location, falling back to the time zone's city.
    case automatic
    /// Degrees: latitude −90…90, longitude −180…180.
    case manual(latitude: Double, longitude: Double)
}

/// Adaptive's "deepest by" time, 24-hour local wall clock, or off.
enum CommandBedtime: Codable, Sendable, Equatable {
    case off
    /// Hour 0…23, minute 0…59.
    case at(hour: Int, minute: Int)
}

/// Changes to the per-app rules, by bundle identifier.
enum CommandApps: Codable, Sendable, Equatable {
    /// Gives the app this rule, replacing any it had.
    case set(String, AppRule)
    case remove(String)
    case clear
}

/// Where Adaptive's coordinate comes from: a fix (current or last known), the user, or
/// the time zone's city.
enum CommandLocationSource: String, Codable, Sendable, CaseIterable { case auto, manual, timeZone }

enum CommandDisplaySelector: Codable, Sendable, Equatable {
    case number(Int)
    case name(String)
    case all
    /// Stable persistence key used by an App Entity or a popover display row.
    case key(String)
}

enum RedlightCommand: Codable, Sendable, Equatable {
    case master(CommandSwitch)
    case status
    case color(Double)
    /// Color temp as a colour temperature, in kelvin: the app turns it into its percent on the
    /// first tinted display, from that display's colour profile.
    case colorKelvin(Double)
    case whitepoint(Double)
    /// Global saturation as a percentage from 0 (grayscale) to 100 (full color).
    case saturation(Double)
    /// Relative saturation percentage change from the current target.
    case saturationStep(Double)
    /// Enables, disables, or toggles the saturation pass.
    case saturationEnabled(CommandSwitch)
    /// Relative percentage change from the current target, resolved by the running app.
    case step(CommandChannel, Double)
    case pause(CommandSwitch)
    case peek(CommandPeek)
    /// Starts a pause of this length, replacing any pause already running.
    case pauseFor(CommandPauseLength)
    case reset(CommandChannel)
    case preset(CommandPreset)
    case savePreset(CommandPreset)
    case adaptive(CommandSwitch)
    case limits(CommandChannel, min: Double, max: Double)
    /// Auto's Color temp limits in kelvin, turned into percents as `colorKelvin` is.
    case limitsKelvin(min: Double, max: Double)
    case displayList
    case display(CommandDisplaySelector, CommandSwitch)
    case invert(CommandDisplaySelector, CommandSwitch)
    case appearance(CommandAppearance)
    case login(Bool)
    case location(CommandLocation)
    case bedtime(CommandBedtime)
    /// Adaptive's "clear by" time: the same payload as the bedtime.
    case wake(CommandBedtime)
    /// Auto learning from the user's adjustments, on or off, or reset.
    case learn(CommandLearn)
    case appsList
    case apps(CommandApps)
    case update
    case quit

    var isReadOnly: Bool { self == .status || self == .displayList || self == .appsList }
}

/// All levels are percentages, and targets are endpoints rather than fade frames.
struct Status: Codable, Sendable, Equatable {
    struct Display: Codable, Sendable, Equatable {
        var key: String
        var number: Int
        var name: String
        var enabled: Bool
        var inverted: Bool
    }
    struct Level: Codable, Sendable, Equatable {
        let set: Int
        let target: Int
        var text: String { "\(set)% (target \(target)%)" }

        init(set: Int, target: Int) {
            self.set = set
            self.target = target
        }

        init(from decoder: Decoder) throws {
            let values = try decoder.container(keyedBy: CodingKeys.self)
            set = SliderPercent.whole(try values.decode(Double.self, forKey: .set))
            target = SliderPercent.whole(try values.decode(Double.self, forKey: .target))
        }
    }
    struct Band: Codable, Sendable, Equatable {
        var min: Double
        var max: Double
        /// "10.0–80.0%", or "fixed at 60.0%" when equal limits pin the value.
        var text: String {
            min == max ? "fixed at \(Status.percentText(min))%" : "\(Status.percentText(min))–\(Status.percentText(max))%"
        }
    }

    /// A percentage as status text writes it: one decimal, "6.7". The values themselves keep
    /// their precision, in `--json` and everywhere they are compared.
    static func percentText(_ value: Double) -> String {
        String(format: "%.1f", locale: Locale(identifier: "en_US_POSIX"), value)
    }

    struct Limits: Codable, Sendable, Equatable {
        var color: Band
        var whitepoint: Band

        /// Auto's limits as the app first has them, in percent of each scale: the white
        /// point's minimum is halfway down its own (`WhitepointScale`).
        static let factory = Limits(
            color: Band(min: 0, max: 100),
            whitepoint: Band(min: WhitepointScale.percent(DisplayManager.Defaults.whitepointMin), max: 100))
    }
    struct Login: Codable, Sendable, Equatable {
        var enabled: Bool
        var requiresApproval: Bool
    }
    /// "Learn my adjustments": whether it is on, how many parts of the day have something
    /// learned over both channels and on each, and what was learned, a sentence per slider.
    struct Learning: Codable, Sendable, Equatable {
        var enabled: Bool
        var anchors: Int = 0
        var summary: [String] = []
        /// Each slider's share of `anchors`. Absent from earlier builds of protocol 5.
        var colorAnchors: Int?
        var whitepointAnchors: Int?
        /// Earlier states kept by resets, for `redlight learn restore`.
        var backups: Int?

        /// What was learned, as `redlight status` and the Shortcuts status put it.
        var text: String {
            if !summary.isEmpty { return summary.joined(separator: " ") }
            return anchors > 0 ? "your settings match Auto's own so far" : "nothing yet"
        }
    }

    var running: Bool = true
    var on: Bool = false
    var displays: [Display] = []
    var color: Level = Level(set: 100, target: 100)
    var whitepoint: Level = Level(set: 100, target: 100)
    /// Global saturation, where 0 is grayscale and 100 is full color.
    var saturation: Level = Level(set: 0, target: 100)
    var saturationEnabled: Bool = false
    var saturationText: String {
        let global = "\(saturation.set)% (\(saturationEnabled ? "on" : "off"))"
        guard activeApp?.rule.saturation != nil else { return global }
        return "\(global), app target \(saturation.target)%"
    }
    var activePreset: CommandPreset?
    var adaptive: Bool = false
    var elevation: Double?
    var statusLine: String = ""
    var limits: Limits = Limits.factory
    var appearance: CommandAppearance = .light
    var login: Login = Login(enabled: false, requiresApproval: false)
    var version: String = ""
    var fading: Bool = false
    var pausedUntil: Date?
    /// Whether a transient Peek is currently hiding the tint. Absent from older status replies.
    var peeking: Bool?
    /// Absent from apps older than protocol 3.
    var locationSource: CommandLocationSource?
    /// Adaptive's bedtime as "22:30"; absent when off, and from older apps.
    var bedtime: String?
    /// Adaptive's wake time as "07:00"; absent when off, and from apps older than protocol 4.
    var wake: String?
    /// Auto's learning; absent from apps older than protocol 5.
    var learning: Learning?
    /// The app in front with a rule, while Redlight is on; absent otherwise.
    var activeApp: App?
    /// Every app with a rule, in the order chosen; absent from JSON when there are none.
    var appRules: [App] = []
    /// Color temp as the colour temperature the first tinted display shows. Absent from
    /// earlier builds of protocol 5.
    var colorKelvin: Kelvin?

    /// A colour temperature in kelvin, nil where the tint is redder than the blackbody curve
    /// goes (below about 1,000 K).
    struct Kelvin: Codable, Sendable, Equatable {
        var set: Double?
        var target: Double?

        /// "4,830 K", or "4,830 K, target 3,400 K" while it moves.
        var text: String {
            let now = KelvinScale.text(kelvin: set)
            guard target != set else { return now }
            return "\(now), target \(KelvinScale.text(kelvin: target))"
        }
    }

    /// An app with a rule. `name` is the installed app's, or the bundle ID.
    struct App: Codable, Sendable, Equatable {
        var bundleID: String
        var name: String
        var rule: AppRule
    }

    static var notRunning: Status { Status(running: false) }

    private enum CodingKeys: String, CodingKey {
        case running, on, displays, color, whitepoint, activePreset, adaptive, elevation
        case statusLine, limits, appearance, login, version, fading, pausedUntil, peeking, locationSource, bedtime
        case wake, learning, activeApp, appRules, colorKelvin, saturation, saturationEnabled
    }

    init(
        running: Bool = true, on: Bool = false, displays: [Display] = [],
        color: Level = Level(set: 100, target: 100),
        whitepoint: Level = Level(set: 100, target: 100), activePreset: CommandPreset? = nil,
        saturation: Level = Level(set: 0, target: 100),
        saturationEnabled: Bool = false,
        adaptive: Bool = false, elevation: Double? = nil, statusLine: String = "",
        limits: Limits = Limits.factory,
        appearance: CommandAppearance = .light,
        login: Login = Login(enabled: false, requiresApproval: false), version: String = "", fading: Bool = false,
        pausedUntil: Date? = nil, peeking: Bool? = nil, locationSource: CommandLocationSource? = nil, bedtime: String? = nil,
        wake: String? = nil, learning: Learning? = nil, activeApp: App? = nil, appRules: [App] = [],
        colorKelvin: Kelvin? = nil
    ) {
        self.running = running
        self.on = on
        self.displays = displays
        self.color = color
        self.whitepoint = whitepoint
        self.saturation = saturation
        self.saturationEnabled = saturationEnabled
        self.activePreset = activePreset
        self.adaptive = adaptive
        self.elevation = elevation
        self.statusLine = statusLine
        self.limits = limits
        self.appearance = appearance
        self.login = login
        self.version = version
        self.fading = fading
        self.pausedUntil = pausedUntil
        self.peeking = peeking
        self.locationSource = locationSource
        self.bedtime = bedtime
        self.wake = wake
        self.learning = learning
        self.activeApp = activeApp
        self.appRules = appRules
        self.colorKelvin = colorKelvin
    }

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        let running = try values.decode(Bool.self, forKey: .running)
        if !running { self = .notRunning; return }
        let pausedUntil = try values.decodeIfPresent(String.self, forKey: .pausedUntil).map { timestamp in
            let formatter = ISO8601DateFormatter()
            if let date = formatter.date(from: timestamp) { return date }
            formatter.formatOptions.insert(.withFractionalSeconds)
            guard let date = formatter.date(from: timestamp) else {
                throw DecodingError.dataCorruptedError(
                    forKey: .pausedUntil, in: values, debugDescription: "Expected an ISO 8601 timestamp.")
            }
            return date
        }
        self.init(
            running: running, on: try values.decode(Bool.self, forKey: .on),
            displays: try values.decode([Display].self, forKey: .displays),
            color: try values.decode(Level.self, forKey: .color),
            whitepoint: try values.decode(Level.self, forKey: .whitepoint),
            activePreset: try values.decodeIfPresent(CommandPreset.self, forKey: .activePreset),
            saturation: try values.decodeIfPresent(Level.self, forKey: .saturation)
                ?? Level(set: 100, target: 100),
            saturationEnabled: try values.decodeIfPresent(Bool.self, forKey: .saturationEnabled) ?? false,
            adaptive: try values.decode(Bool.self, forKey: .adaptive),
            elevation: try values.decodeIfPresent(Double.self, forKey: .elevation),
            statusLine: try values.decode(String.self, forKey: .statusLine),
            limits: try values.decode(Limits.self, forKey: .limits),
            appearance: try values.decode(CommandAppearance.self, forKey: .appearance),
            login: try values.decode(Login.self, forKey: .login),
            version: try values.decode(String.self, forKey: .version),
            fading: try values.decode(Bool.self, forKey: .fading),
            pausedUntil: pausedUntil,
            peeking: try values.decodeIfPresent(Bool.self, forKey: .peeking),
            locationSource: try values.decodeIfPresent(CommandLocationSource.self, forKey: .locationSource),
            bedtime: try values.decodeIfPresent(String.self, forKey: .bedtime),
            wake: try values.decodeIfPresent(String.self, forKey: .wake),
            learning: try values.decodeIfPresent(Learning.self, forKey: .learning),
            activeApp: try values.decodeIfPresent(App.self, forKey: .activeApp),
            appRules: try values.decodeIfPresent([App].self, forKey: .appRules) ?? [],
            colorKelvin: try values.decodeIfPresent(Kelvin.self, forKey: .colorKelvin)
        )
    }

    func encode(to encoder: Encoder) throws {
        var values = encoder.container(keyedBy: CodingKeys.self)
        try values.encode(running, forKey: .running)
        guard running else { return }
        try values.encode(on, forKey: .on)
        try values.encode(displays, forKey: .displays)
        try values.encode(color, forKey: .color)
        try values.encode(whitepoint, forKey: .whitepoint)
        try values.encode(saturation, forKey: .saturation)
        try values.encode(saturationEnabled, forKey: .saturationEnabled)
        try values.encodeIfPresent(activePreset, forKey: .activePreset)
        try values.encode(adaptive, forKey: .adaptive)
        try values.encodeIfPresent(elevation, forKey: .elevation)
        try values.encode(statusLine, forKey: .statusLine)
        try values.encode(limits, forKey: .limits)
        try values.encode(appearance, forKey: .appearance)
        try values.encode(login, forKey: .login)
        try values.encode(version, forKey: .version)
        try values.encode(fading, forKey: .fading)
        try values.encodeIfPresent(
            pausedUntil.map { ISO8601DateFormatter().string(from: $0) }, forKey: .pausedUntil)
        try values.encodeIfPresent(peeking, forKey: .peeking)
        try values.encodeIfPresent(locationSource, forKey: .locationSource)
        try values.encodeIfPresent(bedtime, forKey: .bedtime)
        try values.encodeIfPresent(wake, forKey: .wake)
        try values.encodeIfPresent(learning, forKey: .learning)
        try values.encodeIfPresent(activeApp, forKey: .activeApp)
        if !appRules.isEmpty { try values.encode(appRules, forKey: .appRules) }
        try values.encodeIfPresent(colorKelvin, forKey: .colorKelvin)
    }
}

struct CommandError: Error, LocalizedError, Codable, Sendable, Equatable {
    enum Code: String, Codable, Sendable { case invalidInput, system, unreachable }
    var code: Code
    var message: String
    var errorDescription: String? { message }
    var exitCode: Int { code == .invalidInput ? 1 : 2 }

    static func invalidInput(_ message: String) -> Self { Self(code: .invalidInput, message: message) }
    static func system(_ message: String) -> Self { Self(code: .system, message: message) }
    static func unreachable(_ message: String) -> Self { Self(code: .unreachable, message: message) }
}

struct CommandProtocolHeader: Decodable { var v: Int }

struct CommandRequest: Codable, Sendable, Equatable {
    /// 2 added `step` and `pause`; 3 added `pauseFor`, `location`, `bedtime`, `appsList`,
    /// `apps`, `Status.locationSource` and `Status.bedtime`; 4 added `wake` and `Status.wake`;
    /// 5 added `learn` and `Status.learning`, and replaced the apps that pause the tint with
    /// per-app rules: `apps` sets and removes rules, and `Status.activeApp` and
    /// `Status.appRules` replace `Status.suspendedFor` and `Status.apps`.
    /// An older app answers "update Redlight" instead of failing to decode.
    /// 6 added transient Peek commands and `Status.peeking`.
    /// 7 added global saturation commands and `Status.saturation`.
    /// 8 added the saturation enable switch, `Status.saturationEnabled`, and Peek renewal.
    /// 9 adds saturation to Hold and Shift app rules.
    static let currentVersion = 9
    var v: Int
    var command: RedlightCommand

    init(v: Int = currentVersion, command: RedlightCommand) {
        self.v = v
        self.command = command
    }

    init(from decoder: any Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        v = try values.decode(Int.self, forKey: .v)
        // A future client may send a command this version cannot decode.
        try Self.validateVersion(v)
        command = try values.decode(RedlightCommand.self, forKey: .command)
    }

    func validateVersion() throws {
        try Self.validateVersion(v)
    }

    private static func validateVersion(_ version: Int) throws {
        guard version == currentVersion else {
            throw CommandError.system("Command protocol version mismatch; update Redlight.")
        }
    }
}

struct CommandReply: Codable, Sendable, Equatable {
    var v: Int = CommandRequest.currentVersion
    var ok: Bool
    var error: CommandError?
    var status: Status?

    static func success(_ status: Status) -> Self { Self(ok: true, status: status) }
    static func failure(_ error: CommandError, status: Status? = nil) -> Self {
        Self(ok: false, error: error, status: status)
    }

    func validateVersion() throws {
        guard v == CommandRequest.currentVersion else {
            throw CommandError.system("Command protocol version mismatch; update Redlight.")
        }
    }
}
