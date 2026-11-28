/// Slider settings use integer percentages. Only geometry, Auto and display output use fractions.
enum SliderPercent {
    static func whole(_ percent: Double) -> Int {
        guard percent.isFinite else { return 100 }
        // Ignore round-off from converting a display value back to slider units.
        let bounded = min(100, max(0, percent))
        return Int(((bounded * 1e10).rounded() / 1e10).rounded())
    }

    static func unit(_ percent: Int) -> Double { Double(percent) / 100 }
}

/// The white point as people are shown it and as they set it: 0 to 100 %.
///
/// What the displays take runs from 0.25 to 1, and that is what is handed
/// to the gamma tables. Below a quarter the screen is too dark to find the way back, so the
/// output stops there; a scale that began at 25 % only made people ask why. So the popover,
/// the command line and Shortcuts all show the output's place in its own range: 0.25 reads
/// 0 % and 1 reads 100 %. This is the one place that knows both.
enum WhitepointScale {
    /// What the displays take.
    static let output: ClosedRange<Double> = 0.25...1

    /// An output value as a fraction of the scale, 0…1. A value that is not a number is
    /// the top: no reduction.
    static func shown(_ output: Double) -> Double {
        guard output.isFinite else { return 1 }
        let span = Self.output.upperBound - Self.output.lowerBound
        return min(1, max(0, (output - Self.output.lowerBound) / span))
    }

    /// The output value for a fraction of the scale.
    static func output(_ shown: Double) -> Double {
        guard shown.isFinite else { return output.upperBound }
        let span = output.upperBound - output.lowerBound
        return min(output.upperBound, max(output.lowerBound, output.lowerBound + min(1, max(0, shown)) * span))
    }

    /// An output value in percent of the scale, as a status reports it. Rounded far below
    /// anything shown, so that a whole percent that was set reads back as itself and not as
    /// 79.99999999999999.
    static func percent(_ output: Double) -> Double {
        (shown(output) * 100 * 1e9).rounded() / 1e9
    }

    /// The output value for a percent of the scale.
    static func output(percent: Double) -> Double { output(percent / 100) }
}
