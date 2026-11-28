import Foundation

struct Preset: Codable, Equatable {
    var name: String
    private(set) var colorPercent: Int
    private(set) var whitepointPercent: Int

    var intensity: Double {
        get { SliderPercent.unit(colorPercent) }
        set { colorPercent = SliderPercent.whole(newValue * 100) }
    }

    var whitepoint: Double {
        get { WhitepointScale.output(percent: Double(whitepointPercent)) }
        set { whitepointPercent = SliderPercent.whole(WhitepointScale.percent(newValue)) }
    }

    init(name: String, intensity: Double, whitepoint: Double) {
        self.name = name
        colorPercent = SliderPercent.whole(intensity * 100)
        whitepointPercent = SliderPercent.whole(WhitepointScale.percent(whitepoint))
    }

    private enum LegacyKeys: CodingKey { case intensity, whitepoint }
    private enum CodingKeys: CodingKey { case name, colorPercent, whitepointPercent }

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        let legacy = try decoder.container(keyedBy: LegacyKeys.self)
        name = try values.decode(String.self, forKey: .name)
        colorPercent = try values.decodeIfPresent(Int.self, forKey: .colorPercent).map { min(100, max(0, $0)) }
            ?? SliderPercent.whole(legacy.decode(Double.self, forKey: .intensity) * 100)
        whitepointPercent = try values.decodeIfPresent(Int.self, forKey: .whitepointPercent).map { min(100, max(0, $0)) }
            ?? SliderPercent.whole(WhitepointScale.percent(legacy.decode(Double.self, forKey: .whitepoint)))
    }

    static let defaults: [Preset] = [
        Preset(name: "Day", intensity: 1.0, whitepoint: 1.0),
        Preset(name: "Warm", intensity: 0.7, whitepoint: 0.85),
        Preset(name: "Sunset", intensity: 0.5, whitepoint: 0.65),
        Preset(name: "Night", intensity: 0.25, whitepoint: 0.45),
        Preset(name: "Late", intensity: 0.0, whitepoint: 0.3),
    ]

    /// The last slot's name before it became "Late". Presets cannot be renamed in the app,
    /// so a saved last slot with exactly this name is the old default and is migrated on load.
    static let legacyLastName = "Deep Red"
}
