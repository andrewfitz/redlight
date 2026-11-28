import AppKit
import SwiftUI

/// How the popover writes Color temp: as a percent of the slider, or as the colour
/// temperature the displays show, in kelvin.
enum ColorTempUnit: String, CaseIterable, Sendable {
    case percent
    case kelvin
}

/// The chosen unit, kept in the defaults.
@MainActor
@Observable
final class ColorTempPreference {
    static let key = "redlight.colorTempUnit"

    var unit: ColorTempUnit {
        didSet { defaults.set(unit.rawValue, forKey: Self.key) }
    }
    @ObservationIgnored private let defaults: UserDefaults

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        unit = defaults.string(forKey: Self.key).flatMap(ColorTempUnit.init) ?? .percent
    }
}

/// The colour temperature, in kelvin, that each whole percent of Color temp gives on one display.
///
/// Color temp keeps red at full, scales green by its value and blue twice as fast, on the
/// display's own output curve. That colour, the display's white with those gains, is taken to
/// CIE XYZ through the display's ColorSync profile, absolutely, so the display's own white
/// counts and is not adapted to the profile connection space's D50. Its correlated colour
/// temperature is the temperature of the nearest point on the blackbody curve in the CIE 1960
/// uv diagram (Krystek's approximation, good from 1,000 to 15,000 K).
///
/// 100% is the display's white: D65, about 6,500 K, on a standard or Apple display. The tint
/// stays close to the blackbody curve down to about 1,000 K; below that, near pure red, it is
/// redder than any temperature on the curve, which `text` says as "< 1,000 K".
struct KelvinScale: Equatable, Sendable {
    /// One per whole percent, 0 to 100; nil where the colour is redder than 1,000 K.
    let kelvins: [Double?]

    /// Below this the approximation of the blackbody curve stops.
    static let floor = 1_000.0
    /// Farther than this from the blackbody curve, in uv, a colour has no temperature worth
    /// naming.
    static let maximumDistance = 0.02

    /// The kelvin a value shows, or nil below 1,000 K.
    func kelvin(_ value: Double) -> Double? {
        kelvins[min(100, max(0, SliderCore.percent(value)))]
    }

    /// "2,600 K", to the nearest 10 K, or "< 1,000 K".
    func text(_ value: Double) -> String {
        Self.text(kelvin: kelvin(value))
    }

    static func text(kelvin: Double?) -> String {
        guard let kelvin else { return "< 1,000 K" }
        return number((kelvin / 10).rounded() * 10) + " K"
    }

    /// The warmest and coolest temperatures this display's Color temp reaches.
    var bounds: ClosedRange<Double>? {
        let known = kelvins.compactMap { $0 }
        guard let low = known.min(), let high = known.max() else { return nil }
        return low...high
    }

    /// The Color temp percent, 0 to 100, that shows `kelvin`, between the whole percents
    /// either side of it; nil outside what this display reaches (within 5 K of its ends).
    func percent(forKelvin kelvin: Double) -> Double? {
        guard kelvin.isFinite, let bounds, kelvin >= bounds.lowerBound - 5, kelvin <= bounds.upperBound + 5 else {
            return nil
        }
        let target = min(bounds.upperBound, max(bounds.lowerBound, kelvin))
        for percent in 0..<100 {
            guard let low = kelvins[percent], let high = kelvins[percent + 1], low <= target, target <= high else { continue }
            return Double(percent) + (high > low ? (target - low) / (high - low) : 0)
        }
        return kelvins.lastIndex { $0 == target }.map(Double.init)
    }

    /// "2600 kelvin", for VoiceOver.
    func spoken(_ value: Double) -> String {
        guard let kelvin = kelvin(value) else { return "below 1000 kelvin" }
        return "\(Int((kelvin / 10).rounded() * 10)) kelvin"
    }

    private static func number(_ value: Double) -> String {
        value.formatted(.number.grouping(.automatic).precision(.fractionLength(0)))
    }

    // MARK: Working it out

    /// The scale on a display, worked out once for each display's profile.
    @MainActor static func forDisplay(_ id: CGDirectDisplayID) -> KelvinScale {
        let space = CGDisplayCopyColorSpace(id)
        let key = (space.copyICCData() as Data?).map { $0.hashValue } ?? Int(id)
        if let known = cache[key] { return known }
        let scale = KelvinScale(space: space)
        cache[key] = scale
        return scale
    }

    @MainActor private static var cache: [Int: KelvinScale] = [:]

    init(kelvins: [Double?]) {
        self.kelvins = kelvins
    }

    /// The scale in a display colour space.
    init(space: CGColorSpace) {
        guard let xyz = CGColorSpace(name: CGColorSpace.genericXYZ) else {
            kelvins = Array(repeating: nil, count: 101)
            return
        }
        kelvins = (0...100).map { percent in
            let t = CGFloat(percent) / 100
            guard let color = CGColor(colorSpace: space, components: [1, t, max(0, 2 * t - 1), 1]),
                  let converted = color.converted(to: xyz, intent: .absoluteColorimetric, options: nil),
                  let c = converted.components, c.count >= 3 else { return nil }
            return Self.correlatedTemperature(x: Double(c[0]), y: Double(c[1]), z: Double(c[2]))
        }
    }

    /// The temperature of the nearest point on the blackbody curve, or nil where that is the
    /// curve's red end or the colour is far from it.
    static func correlatedTemperature(x: Double, y: Double, z: Double) -> Double? {
        let d = x + 15 * y + 3 * z
        guard d > 0 else { return nil }
        let u = 4 * x / d, v = 6 * y / d
        func distance(_ t: Double) -> Double {
            let p = planckianUV(t)
            return hypot(u - p.u, v - p.v)
        }
        // Coarse, then fine around the nearest.
        var best = floor
        var bestDistance = distance(floor)
        var t = floor
        while t <= 15_000 {
            let d = distance(t)
            if d < bestDistance { best = t; bestDistance = d }
            t += 50
        }
        var low = max(floor, best - 50), high = min(15_000, best + 50)
        for _ in 0..<40 {
            let a = low + (high - low) / 3, b = high - (high - low) / 3
            if distance(a) < distance(b) { high = b } else { low = a }
        }
        best = (low + high) / 2
        bestDistance = distance(best)
        guard best > floor + 1, bestDistance <= maximumDistance else { return nil }
        return best
    }

    /// Krystek's 1985 rational approximation of the blackbody curve in CIE 1960 uv.
    static func planckianUV(_ t: Double) -> (u: Double, v: Double) {
        let u = (0.860117757 + 1.54118254e-4 * t + 1.28641212e-7 * t * t)
            / (1 + 8.42420235e-4 * t + 7.08145163e-7 * t * t)
        let v = (0.317398726 + 4.22806245e-5 * t + 4.20481691e-8 * t * t)
            / (1 - 2.89741816e-5 * t + 1.61456053e-7 * t * t)
        return (u, v)
    }
}

/// How a slider writes its value.
enum SliderUnit: Equatable, Sendable {
    /// Its place in its range, "40%".
    case percent
    /// Color temp in kelvin, on a display.
    case kelvin(KelvinScale)

    func text(_ value: Double, in range: ClosedRange<Double>) -> String {
        switch self {
        case .percent: SliderCore.percentText(value, in: range)
        case .kelvin(let scale): scale.text(value)
        }
    }

    func spoken(_ value: Double, in range: ClosedRange<Double>) -> String {
        switch self {
        case .percent: SliderCore.spokenPercent(value, in: range)
        case .kelvin(let scale): scale.spoken(value)
        }
    }
}

extension EnvironmentValues {
    /// How the slider this is in writes its value.
    @Entry var emberSliderUnit: SliderUnit = .percent
    /// How Color temp is written in the popover: percent, or kelvin on the displays.
    @Entry var emberColorTempUnit: SliderUnit = .percent
    /// The Color temp unit setting, for the row that changes it.
    @Entry var colorTempPreference: ColorTempPreference? = nil
}

/// Settings: Color temp as a percent or in kelvin.
struct ColorTempUnitRow: View {
    static let title = "Show color temp as"

    @Environment(\.colorTempPreference) private var preference

    var body: some View {
        if let preference {
            EmberRow {
                Text(Self.title)
                    .accessibilityHidden(true)
                Spacer(minLength: 0)
                EmberSegmented(
                    label: Self.title,
                    options: [(value: ColorTempUnit.percent, title: "%"), (value: .kelvin, title: "K")],
                    selection: preference.unit, onCard: true, compact: true,
                    help: "Kelvin is the colour temperature the displays show, worked out from each display's colour profile: 100% is the display's own white, about 6,500 K."
                ) { preference.unit = $0 }
                .frame(width: 64)
            }
            if preference.unit == .kelvin {
                // Tucked under its row, with the card's own margin below it.
                Text(Self.calibrated)
                    .font(.ember(11))
                    .foregroundStyle(palette.tertiary)
                    .lineLimit(1)
                    .padding(.top, -4)
                    .padding(.bottom, 8)
            }
        }
    }

    static let calibrated = "Calibrated to your display's color profile"

    @Environment(\.emberPalette) private var palette
}
