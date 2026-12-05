import Foundation

private struct Coordinate: Equatable, Encodable {
    let latitude: Double
    let longitude: Double
}

private struct PercentBand: Codable {
    let min: Double
    let max: Double

    init(_ range: ClosedRange<Double>) {
        min = range.lowerBound * 100
        max = range.upperBound * 100
    }

    var fraction: ClosedRange<Double> {
        let lower = clamp(min / 100, to: 0...1)
        let upper = clamp(max / 100, to: 0...1)
        return Swift.min(lower, upper)...Swift.max(lower, upper)
    }
}

private func clamp(_ value: Double, to range: ClosedRange<Double>) -> Double {
    min(range.upperBound, max(range.lowerBound, value))
}

private struct Limits: Codable {
    let color: PercentBand
    let whitepoint: PercentBand

    subscript(_ channel: AutomationChannel) -> ClosedRange<Double> {
        (channel == .color ? color : whitepoint).fraction
    }
}

private struct AutomationRequest: Decodable {
    struct Input: Decodable {
        let epochSeconds: Double
        let timeZone: String?
        let fixedOffsetSeconds: Int?
        let latitude: Double?
        let longitude: Double?
        let bedtime: String?
        let wake: String?
        let presets: [Preset]
        let limits: Limits
    }

    enum Operation: String, Decodable { case calculate, sunrise, learn }

    let operation: Operation
    let input: Input
    let state: String?
    let action: Action?
    let timeline: Bool?
    let reuseState: Bool?
}

private enum AutomationChannel: String, CaseIterable {
    case color, whitepoint
}

private struct Action: Decodable {
    enum Kind: String, Decodable { case sample, tick, nudge, reset, restore, disable, enable, preset, resetChannel, setLimits }
    enum ChannelSelection: String, Decodable {
        case color, whitepoint, both

        var channels: [AutomationChannel] {
            switch self {
            case .color: [.color]
            case .whitepoint: [.whitepoint]
            case .both: AutomationChannel.allCases
            }
        }
    }

    let kind: Kind
    let channel: ChannelSelection
    let value: Double?
    let otherValue: Double?
    let slider: Bool
    let attended: Bool
    let away: Bool
    let active: Bool
    let colorOffset: Double
    let whitepointOffset: Double
    let closeDayIfDue: Bool?
    let upperLimit: Bool?

    func offset(for channel: AutomationChannel) -> Double {
        (channel == .color ? colorOffset : whitepointOffset) / 100
    }

    func requested(for channel: AutomationChannel) -> Double? {
        (channel == .color || self.channel == .whitepoint ? value : otherValue).map { clamp($0 / 100, to: 0...1) }
    }
}

private struct AutomationSample: Encodable {
    let color: Double
    let whitepoint: Double
    let elevation: Double
    let statusLine: String
    let locationSource: String
    let fromAnchor: Int
    let toAnchor: Int
    let fraction: Double
    let bandedColor: Double?
    let bandedWhitepoint: Double?
    let effectiveBedtime: Bool?
    let effectiveWake: Bool?
    let rising: Bool?
}

private struct TimelinePrediction: Encodable {
    struct Point: Encodable {
        let epochSeconds: Double
        let elevation: Double
        let color: Double
        let whitepoint: Double
    }

    let points: [Point]
    let nextSunset: Double?
}

private struct LearnedShape: Encodable {
    let learned: [Double]
    let plain: [Double]
    let known: [Bool]

    init?(_ channel: HabitModel.Channel, visible: Bool) {
        guard visible, !channel.isFixed else { return nil }
        let order: [SolarCurve.Anchor] = [.late, .morningNight, .morningNautical, .morningCivil,
            .morningSunset, .morningWarm, .day, .eveningWarm, .eveningSunset, .eveningCivil,
            .eveningNautical, .eveningNight, .late]
        learned = order.map { channel.shown(at: $0.rawValue) }
        plain = order.map { channel.state.base[$0.rawValue] }
        known = order.map { channel.isLearnedAnchor($0.rawValue) }
    }
}

private struct LearningStatus: Encodable {
    let colorShape: LearnedShape?
    let whitepointShape: LearnedShape?
    let enabled: Bool
    let anchors: Int
    let summary: [String]
    let colorAnchors: Int
    let whitepointAnchors: Int
    let backups: Int
}

private struct LearnedResponse: Encodable {
    let sample: AutomationSample
    let limits: Limits
    let state: String?
    let learning: LearningStatus
    let colorOffset: Double
    let whitepointOffset: Double
    var stateUnavailable: Bool? = nil
    var dayClosed: Bool? = nil
    var usesCachedState: Bool? = nil
    var stateUnchanged: Bool? = nil
}

private struct AutomationResponse: Encodable {
    var sample: AutomationSample?
    var sunrise: Double?
    var location: Coordinate?
    var elevation: Double?
    var learned: LearnedResponse?
    var timeline: TimelinePrediction?
    var error: String?
}

private struct LearningState: Codable {
    var model: Data
    var backups: [Data]
    var enabled: Bool

    func encoded() throws -> String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .sortedKeys
        return try encoder.encode(self).base64EncodedString()
    }

    static func decode(_ string: String?) -> LearningState? {
        guard let string, let data = Data(base64Encoded: string) else { return nil }
        return try? JSONDecoder().decode(Self.self, from: data)
    }
}

private struct SolarMoment {
    let date: Date
    let calendar: Calendar
    let coordinate: Coordinate
    let source: String
    let presets: [Preset]
    let phase: SolarCurve.Phase
    let solar: SolarCalculator.PositionAndBounds
    let weights: BedtimeRamp.Weights
    let bedtime: Bedtime?
    let wake: Bedtime?

    init(_ input: AutomationRequest.Input, at overrideDate: Date? = nil, coordinate fixed: Coordinate? = nil) {
        let date = overrideDate ?? Date(timeIntervalSince1970: input.epochSeconds)
        let locationZone = input.timeZone.flatMap(TimeZone.init(identifier:)) ?? .current
        let timeZone = input.fixedOffsetSeconds.flatMap(TimeZone.init(secondsFromGMT:)) ?? locationZone
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = timeZone

        let coordinate: Coordinate
        if let fixed {
            coordinate = fixed
            source = "manual"
        } else if let latitude = input.latitude, let longitude = input.longitude,
           (-90...90).contains(latitude), (-180...180).contains(longitude) {
            coordinate = Coordinate(latitude: latitude, longitude: longitude)
            source = "manual"
        } else {
            let approximate = ApproximateLocation.from(locationZone, at: date)
            coordinate = Coordinate(latitude: approximate.latitude, longitude: approximate.longitude)
            source = "timeZone"
        }

        self.date = date
        self.calendar = calendar
        self.coordinate = coordinate
        presets = input.presets.count == 5 ? input.presets : Preset.defaults
        solar = SolarCalculator.positionAndBounds(
            at: date, latitude: coordinate.latitude, longitude: coordinate.longitude)
        phase = SolarCurve.phase(elevation: solar.elevation, minElevation: solar.minElevation,
                                 maxElevation: solar.maxElevation, rising: solar.rising)
        bedtime = input.bedtime.flatMap { try? Bedtime.parse($0) }
        wake = input.wake.flatMap { try? Bedtime.parse($0) }
        weights = BedtimeRamp.weights(at: date, bedtime: bedtime, wake: wake, longitude: coordinate.longitude, calendar: calendar)
    }

    // Same night selection and admission rules as DisplayManager.effectiveBedtime.
    var nightSchedule: BedtimeRamp.Schedule {
        BedtimeRamp.schedule(bedtime: bedtime, wake: wake,
            solarMidnight: SolarCalculator.nextSolarMidnight(after: date, longitude: coordinate.longitude),
            calendar: calendar)
    }

    func target(color: ClosedRange<Double>, whitepoint: ClosedRange<Double>) -> AdaptiveMapping.Target {
        AdaptiveMapping.target(
            elevation: solar.elevation, minElevation: solar.minElevation,
            maxElevation: solar.maxElevation, rising: solar.rising, presets: presets,
            intensityMin: color.lowerBound, intensityMax: color.upperBound,
            whitepointMin: WhitepointScale.output(whitepoint.lowerBound),
            whitepointMax: WhitepointScale.output(whitepoint.upperBound), bedtime: weights)
    }

    func anchors(_ band: ClosedRange<Double>, for channel: AutomationChannel) -> [Double] {
        let result = AdaptiveMapping.anchorTargets(
            presets: presets, intensityMin: band.lowerBound, intensityMax: band.upperBound,
            whitepointMin: WhitepointScale.output(band.lowerBound),
            whitepointMax: WhitepointScale.output(band.upperBound))
        return channel == .color ? result.intensity : result.whitepoint.map(WhitepointScale.shown)
    }

    func curve(_ band: ClosedRange<Double>, for channel: AutomationChannel) -> Double {
        let result = target(color: band, whitepoint: band)
        return channel == .color ? result.intensity : WhitepointScale.shown(result.whitepoint)
    }

    func sample(color: Double, whitepoint: Double, target: AdaptiveMapping.Target,
                learned: Bool = false, adjusted: Bool = false, includeBanded: Bool = false) -> AutomationSample {
        let rounded = (solar.elevation * 10).rounded() / 10
        let sign = rounded > 0 ? "+" : rounded < 0 ? "−" : ""
        var status = "Following the sun · \(sign)\(String(format: "%.1f", abs(rounded)))°"
        if target.wake { status += " · wake time" } else if target.bedtime { status += " · bedtime" }
        if learned { status += " · learned" }
        if adjusted { status += " · adjusted" }
        status += source == "manual" ? " · manual" : " · time zone"
        let schedule = bedtime != nil || wake != nil ? nightSchedule : nil
        return AutomationSample(color: color * 100, whitepoint: whitepoint * 100,
                                elevation: solar.elevation, statusLine: status, locationSource: source,
                                fromAnchor: phase.from.rawValue, toAnchor: phase.to.rawValue,
                                fraction: phase.fraction,
                                bandedColor: includeBanded ? target.intensity * 100 : nil,
                                bandedWhitepoint: includeBanded ? WhitepointScale.shown(target.whitepoint) * 100 : nil,
                                effectiveBedtime: bedtime.map { _ in schedule?.bedtime != nil },
                                effectiveWake: wake.map { _ in schedule?.wake != nil }, rising: solar.rising)
    }

    var sunrise: Double? {
        SunCycle.nextSunrise(after: date, latitude: coordinate.latitude, longitude: coordinate.longitude)?
            .timeIntervalSince1970
    }
}

extension HabitModel {
    fileprivate subscript(_ channel: AutomationChannel) -> HabitModel.Channel {
        get { channel == .color ? color : whitepoint }
        set {
            if channel == .color { color = newValue } else { whitepoint = newValue }
        }
    }
}

private final class AutomationSession {
    private struct TimelineKey: Equatable {
        let day: DateInterval
        let zone: TimeZone
        let coordinate: Coordinate
        let presets: [Preset]
        let bedtime: Bedtime?
        let wake: Bedtime?
    }

    private var lastTick: Date?
    private var lastNudgeWasSlider: [AutomationChannel: Bool] = [:]
    private var cachedState: String?
    private var cachedStateEnvelope: LearningState?
    private var cachedModel: HabitModel?
    private var timelineFrame: (key: TimelineKey, moments: [SolarMoment])?

    func respond(_ request: AutomationRequest) throws -> AutomationResponse {
        let moment = SolarMoment(request.input)
        let state = request.reuseState == true ? cachedState : request.state
        if request.reuseState == true && state == nil {
            return AutomationResponse(error: "Missing cached learning state.")
        }
        switch request.operation {
        case .calculate:
            if request.timeline == true {
                guard let action = request.action else { return AutomationResponse(error: "Missing timeline settings.") }
                return AutomationResponse(timeline: timeline(request, at: moment, action: action, state: state))
            }
            let target = moment.target(color: 0...1, whitepoint: 0...1)
            let banded = moment.target(color: request.input.limits[.color], whitepoint: request.input.limits[.whitepoint])
            return AutomationResponse(sample: moment.sample(
                color: target.intensity, whitepoint: WhitepointScale.shown(target.whitepoint),
                target: banded, includeBanded: true))
        case .sunrise:
            return AutomationResponse(sunrise: moment.sunrise, location: moment.coordinate, elevation: moment.solar.elevation)
        case .learn:
            guard let action = request.action else { return AutomationResponse(error: "Missing learning action.") }
            return AutomationResponse(learned: try learn(
                moment: moment, limits: request.input.limits, state: state, action: action, omitUnchangedState: request.reuseState == true))
        }
    }

    private func timeline(_ request: AutomationRequest, at moment: SolarMoment, action: Action, state: String?) -> TimelinePrediction {
        let day = moment.calendar.dateInterval(of: .day, for: moment.date)
            ?? DateInterval(start: moment.calendar.startOfDay(for: moment.date), duration: 86_400)
        let key = TimelineKey(day: day, zone: moment.calendar.timeZone, coordinate: moment.coordinate,
                              presets: moment.presets, bedtime: moment.bedtime, wake: moment.wake)
        let moments: [SolarMoment]
        if let timelineFrame, timelineFrame.key == key {
            moments = timelineFrame.moments
        } else {
            // Match SunCycle's uniform sampling of the real 23-, 24- or 25-hour local day.
            moments = (0...72).map { index in
                let date = day.start.addingTimeInterval(day.duration * Double(index) / 72)
                return SolarMoment(request.input, at: date, coordinate: moment.coordinate)
            }
            timelineFrame = (key, moments)
        }
        // This is a read of the stored model. It must not advance a learning day,
        // close the current gesture, or overwrite the session's live timing.
        let stored = action.active ? learningState(state) : nil
        let model = stored?.enabled == true
            ? (state == cachedState ? cachedModel : stored.flatMap { HabitModel.decode($0.model) }) : nil
        let colorBand = model?.color.handBand ?? request.input.limits[.color]
        let whitepointBand = model?.whitepoint.handBand ?? request.input.limits[.whitepoint]
        let points = moments.map { sample in
            let target = sample.target(color: colorBand, whitepoint: whitepointBand)
            let shown = WhitepointScale.shown(target.whitepoint)
            let color = model?.color.output(curve: target.intensity, phase: sample.phase)
                ?? clamp(target.intensity + action.offset(for: .color), to: colorBand)
            let whitepoint = model?.whitepoint.output(curve: shown, phase: sample.phase)
                ?? clamp(shown + action.offset(for: .whitepoint), to: whitepointBand)
            return TimelinePrediction.Point(epochSeconds: sample.date.timeIntervalSince1970,
                                            elevation: sample.solar.elevation, color: color * 100, whitepoint: whitepoint * 100)
        }
        let sunset = SunCycle.findNextEvent(now: moment.date, latitude: moment.coordinate.latitude,
                                           longitude: moment.coordinate.longitude,
                                           thresholds: [SolarCurve.apparentHorizonElevation], rising: false, horizon: 90_000)
        return TimelinePrediction(points: points, nextSunset: sunset.map { moment.date.addingTimeInterval($0.seconds).timeIntervalSince1970 })
    }

    private func learn(moment: SolarMoment, limits: Limits, state: String?, action: Action,
                       omitUnchangedState: Bool) throws -> LearnedResponse {
        let stored = learningState(state)
        let existing = state == cachedState ? cachedModel : stored.flatMap { HabitModel.decode($0.model) }
        if let state, existing == nil {
            let target = moment.target(color: limits[.color], whitepoint: limits[.whitepoint])
            let color = clamp(target.intensity + action.offset(for: .color), to: limits[.color])
            let whitepoint = clamp(WhitepointScale.shown(target.whitepoint) + action.offset(for: .whitepoint), to: limits[.whitepoint])
            return LearnedResponse(
                sample: moment.sample(color: color, whitepoint: whitepoint, target: target),
                limits: limits, state: state, learning: LearningStatus(colorShape: nil, whitepointShape: nil,
                    enabled: false, anchors: 0, summary: [], colorAnchors: 0, whitepointAnchors: 0, backups: 0),
                colorOffset: action.colorOffset, whitepointOffset: action.whitepointOffset, stateUnavailable: true)
        }
        if state != cachedState {
            lastTick = nil
            lastNudgeWasSlider.removeAll()
        }
        var enabled = stored?.enabled ?? true
        var backups = stored?.backups ?? []
        func fresh(_ channel: AutomationChannel, offset: Double) -> HabitModel.Channel {
            let band = limits[channel]
            return HabitModel.Channel(band: band, flat: offset, base: moment.anchors(band, for: channel))
        }
        var model = existing ?? HabitModel(
            color: fresh(.color, offset: action.offset(for: .color)),
            whitepoint: fresh(.whitepoint, offset: action.offset(for: .whitepoint)),
            dayStart: HabitDay.start(containing: moment.date, calendar: moment.calendar))

        if action.kind == .enable || enabled {
            for channel in AutomationChannel.allCases {
                if action.kind == .resetChannel && action.channel.channels.contains(channel) { continue }
                var value = model[channel]
                value.reshape(to: moment.anchors(value.handBand, for: channel))
                let requested = limits[channel]
                let lower = abs(requested.lowerBound - value.flags.lowerBound) > 1e-9
                    ? requested.lowerBound : value.flags.lowerBound
                let upper = abs(requested.upperBound - value.flags.upperBound) > 1e-9
                    ? requested.upperBound : value.flags.upperBound
                let band = min(lower, upper)...max(lower, upper)
                let explicit = action.kind == .setLimits && action.channel.channels.contains(channel)
                let requestedEnds: [HabitModel.End] = action.upperLimit.map { [$0 ? .upper : .lower] } ?? [.lower, .upper]
                let learnedEnds = explicit ? requestedEnds.filter(value.hasLearnedFlag) : []
                if band != value.flags || !learnedEnds.isEmpty {
                    value.setHandBand(band, setAt: learnedEnds.first) { moment.anchors($0, for: channel) }
                    if learnedEnds.count == 2 {
                        value.setHandBand(band, setAt: learnedEnds.last) { moment.anchors($0, for: channel) }
                    }
                }
                model[channel] = value
            }
        }

        var offsets = [AutomationChannel.color: action.offset(for: .color), .whitepoint: action.offset(for: .whitepoint)]
        let timestamp = moment.date.timeIntervalSinceReferenceDate
        func nudge(_ channel: AutomationChannel, value: Double, slider: Bool, preset: Bool = false) {
            var learned = model[channel]
            if learned.isFixed {
                guard !preset else { return }
                if learned.flags.lowerBound != value {
                    learned.setHandBand(value...value) { moment.anchors($0, for: channel) }
                }
                learned.setFlat(0)
                learned.dropGesture()
                model[channel] = learned
                return
            }
            if preset || lastNudgeWasSlider[channel] != slider { learned.dropGesture() }
            lastNudgeWasSlider[channel] = slider
            let flat = learned.flat
            learned.write(
                value, slider: slider, phase: moment.phase, at: timestamp,
                curve: { moment.curve($0, for: channel) }, anchors: { moment.anchors($0, for: channel) })
            if preset {
                learned.keepOpenAnchors(at: moment.phase, flat: flat)
                learned.dropGesture()
            }
            model[channel] = learned
        }

        var dayClosed = false
        switch action.kind {
        case .enable:
            if !enabled {
                for channel in AutomationChannel.allCases {
                    let held = channel == .color ? model.heldColor : model.heldWhitepoint
                    let offset = action.offset(for: channel)
                    if held.map({ abs($0 - offset) > 1e-9 }) ?? true { model[channel].setFlat(offset) }
                    model[channel].discardDay()
                }
                model.heldColor = nil
                model.heldWhitepoint = nil
                model.dayStart = HabitDay.start(containing: moment.date, calendar: moment.calendar)
            }
            enabled = true
            lastTick = nil
        case .disable:
            if enabled {
                for channel in AutomationChannel.allCases {
                    var learned = model[channel]
                    let shown = action.requested(for: channel) ??
                        learned.output(curve: moment.curve(learned.handBand, for: channel), phase: moment.phase)
                    learned.fold { moment.anchors($0, for: channel) }
                    learned.discardDay()
                    if action.active && !learned.isFixed {
                        offsets[channel] = clamp(shown - moment.curve(learned.flags, for: channel), to: -1...1)
                    } else {
                        offsets[channel] = clamp(learned.flat, to: -1...1)
                    }
                    model[channel] = learned
                }
                model.heldColor = offsets[.color]
                model.heldWhitepoint = offsets[.whitepoint]
            }
            enabled = false
            lastTick = nil
        case .reset:
            archiveCurrent(model, into: &backups)
            model.color.openAll()
            model.whitepoint.openAll()
            model.dayStart = HabitDay.start(containing: moment.date, calendar: moment.calendar)
            if !enabled {
                model.heldColor = nil
                model.heldWhitepoint = nil
            }
            lastTick = nil
        case .restore:
            if let archive = backups.last, let restored = HabitModel.decode(archive) {
                backups.removeLast()
                archiveCurrent(model, into: &backups)
                model = restored
                for channel in AutomationChannel.allCases {
                    let band = model[channel].handBand
                    model[channel].reshape(to: moment.anchors(band, for: channel))
                    model[channel].discardDay()
                }
                model.dayStart = HabitDay.start(containing: moment.date, calendar: moment.calendar)
                lastTick = nil
            }
        case .nudge, .preset:
            if enabled {
                for channel in action.channel.channels {
                    if let value = action.requested(for: channel) {
                        nudge(channel, value: value, slider: action.slider, preset: action.kind == .preset)
                    }
                }
            }
        case .resetChannel:
            archiveCurrent(model, into: &backups)
            for channel in action.channel.channels {
                model[channel] = fresh(channel, offset: 0)
                offsets[channel] = 0
                if channel == .color { model.heldColor = nil } else { model.heldWhitepoint = nil }
            }
        case .tick:
            if !action.active || action.closeDayIfDue == true {
                lastTick = nil
                lastNudgeWasSlider.removeAll()
                model.color.dropGesture()
                model.whitepoint.dropGesture()
            }
            if enabled && (action.active || action.closeDayIfDue == true) {
                dayClosed = tick(model: &model, moment: moment, attended: action.active && action.attended,
                     away: action.away || action.closeDayIfDue == true)
            } else {
                lastTick = nil
            }
        case .sample, .setLimits:
            if !action.active { lastTick = nil }
        }

        let color = model.color
        let whitepoint = model.whitepoint
        let usesModelFlags = enabled || action.kind == .disable
        let colorBand = usesModelFlags ? color.flags : limits[.color]
        let whitepointBand = usesModelFlags ? whitepoint.flags : limits[.whitepoint]
        let target = moment.target(color: enabled ? color.handBand : colorBand,
                                   whitepoint: enabled ? whitepoint.handBand : whitepointBand)
        let colorCurve = target.intensity
        let whitepointCurve = WhitepointScale.shown(target.whitepoint)
        let colorOffset = offsets[.color] ?? 0
        let whitepointOffset = offsets[.whitepoint] ?? 0
        let colorAnchors = enabled && !color.isFixed ? color.learnedAnchors : 0
        let whitepointAnchors = enabled && !whitepoint.isFixed ? whitepoint.learnedAnchors : 0
        let learnedHere = enabled && ((!color.isFixed && color.isLearned(at: moment.phase))
            || (!whitepoint.isFixed && whitepoint.isLearned(at: moment.phase)))
        let adjustedHere = enabled
            ? AutomationChannel.allCases.contains { channel in
                let value = model[channel]
                return !value.isFixed && !value.isLearned(at: moment.phase) && value.offset(at: moment.phase) != 0
            }
            : colorOffset != 0 || whitepointOffset != 0
        let sample = moment.sample(
            color: enabled ? color.output(curve: colorCurve, phase: moment.phase) : clamp(colorCurve + colorOffset, to: colorBand),
            whitepoint: enabled ? whitepoint.output(curve: whitepointCurve, phase: moment.phase)
                : clamp(whitepointCurve + whitepointOffset, to: whitepointBand),
            target: target, learned: learnedHere, adjusted: adjustedHere)
        let newState: String
        let newEnvelope: LearningState
        if let state, let stored, model == existing, stored.enabled == enabled, stored.backups == backups {
            newState = state
            newEnvelope = stored
        } else {
            guard let modelData = model.encoded() else { throw AutomationFailure.stateEncoding }
            newEnvelope = LearningState(model: modelData, backups: backups, enabled: enabled)
            newState = try newEnvelope.encoded()
        }
        cachedState = newState
        cachedStateEnvelope = newEnvelope
        cachedModel = model
        let stateUnchanged = omitUnchangedState && newState == state
        return LearnedResponse(
            sample: sample, limits: Limits(color: PercentBand(colorBand), whitepoint: PercentBand(whitepointBand)),
            state: stateUnchanged ? nil : newState, learning: LearningStatus(
                colorShape: LearnedShape(color, visible: colorAnchors + whitepointAnchors > 0),
                whitepointShape: LearnedShape(whitepoint, visible: colorAnchors + whitepointAnchors > 0),
                enabled: enabled, anchors: colorAnchors + whitepointAnchors,
                summary: enabled ? model.sentences() : [], colorAnchors: colorAnchors,
                whitepointAnchors: whitepointAnchors, backups: backups.count),
            colorOffset: clamp(enabled ? color.flat : colorOffset, to: -1...1) * 100,
            whitepointOffset: clamp(enabled ? whitepoint.flat : whitepointOffset, to: -1...1) * 100,
            dayClosed: dayClosed ? true : nil, usesCachedState: true, stateUnchanged: stateUnchanged ? true : nil)
    }

    private func learningState(_ state: String?) -> LearningState? {
        state == cachedState ? cachedStateEnvelope : LearningState.decode(state)
    }

    private func archiveCurrent(_ model: HabitModel, into backups: inout [Data]) {
        guard model.color.knownAnchors + model.whitepoint.knownAnchors > 0
            || model.color.hasLearnedFlags || model.whitepoint.hasLearnedFlags,
              let snapshot = model.encoded() else { return }
        backups.append(snapshot)
        backups = Array(backups.suffix(5))
    }

    private func tick(model: inout HabitModel, moment: SolarMoment, attended: Bool, away: Bool) -> Bool {
        var closed = false
        let date = moment.date
        if let start = model.dayStart, date >= start {
            let end = HabitDay.end(of: start, calendar: moment.calendar)
            if date >= end && (away || date >= end.addingTimeInterval(12 * 3600)) {
                let offer = HabitDay.offer(from: start, to: end, latitude: moment.coordinate.latitude,
                                           longitude: moment.coordinate.longitude)
                model.color.close(offer: offer)
                model.whitepoint.close(offer: offer)
                closed = true
                model.dayStart = HabitDay.start(containing: date, calendar: moment.calendar)
                lastTick = nil
            }
        } else {
            model.color.discardDay()
            model.whitepoint.discardDay()
            model.dayStart = HabitDay.start(containing: date, calendar: moment.calendar)
            lastTick = nil
        }

        guard attended else {
            lastTick = nil
            return closed
        }
        let seconds = lastTick.map { clamp(date.timeIntervalSince($0), to: 0...60) } ?? 0
        if let lastTick, date < lastTick {
            model.color.clockWasSet(at: date.timeIntervalSinceReferenceDate)
            model.whitepoint.clockWasSet(at: date.timeIntervalSinceReferenceDate)
        }
        lastTick = date
        guard seconds > 0 else { return closed }
        for channel in AutomationChannel.allCases {
            var learned = model[channel]
            guard !learned.isFixed else { continue }
            learned.record(phase: moment.phase, seconds: seconds, at: date.timeIntervalSinceReferenceDate,
                           curve: moment.curve(learned.handBand, for: channel))
            model[channel] = learned
        }
        return closed
    }
}

private enum AutomationFailure: Error { case stateEncoding }

@_cdecl("redlight_automation_abi_version")
public func automationABIVersion() -> UInt32 { 1 }

@_cdecl("redlight_automation_create")
public func automationCreate() -> UnsafeMutableRawPointer {
    Unmanaged.passRetained(AutomationSession()).toOpaque()
}

@_cdecl("redlight_automation_destroy")
public func automationDestroy(_ context: UnsafeMutableRawPointer?) {
    if let context { Unmanaged<AutomationSession>.fromOpaque(context).release() }
}

@_cdecl("redlight_automation_call")
public func automationCall(
    _ context: UnsafeMutableRawPointer?, _ bytes: UnsafePointer<UInt8>?, _ count: Int32,
    _ responseCount: UnsafeMutablePointer<Int32>?
) -> UnsafeMutablePointer<UInt8>? {
    guard let context, let bytes, let responseCount, (1...4_194_304).contains(count) else { return nil }
    responseCount.pointee = 0
    let session = Unmanaged<AutomationSession>.fromOpaque(context).takeUnretainedValue()
    // The caller owns these bytes for the duration of the synchronous ABI call.
    let input = Data(bytesNoCopy: UnsafeMutableRawPointer(mutating: bytes), count: Int(count), deallocator: .none)
    let response: AutomationResponse
    do {
        response = try session.respond(JSONDecoder().decode(AutomationRequest.self, from: input))
    } catch {
        response = AutomationResponse(error: String(describing: error))
    }
    guard let output = try? JSONEncoder().encode(response), let size = Int32(exactly: output.count) else { return nil }
    let allocation = UnsafeMutablePointer<UInt8>.allocate(capacity: Int(size))
    output.copyBytes(to: allocation, count: Int(size))
    responseCount.pointee = size
    return allocation
}

@_cdecl("redlight_automation_free")
public func automationFree(_ buffer: UnsafeMutablePointer<UInt8>?) {
    buffer?.deallocate()
}
