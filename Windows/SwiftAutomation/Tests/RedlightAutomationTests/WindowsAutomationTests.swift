import Foundation
import Testing
@testable import RedlightAutomation

private final class Session {
    private let pointer = automationCreate()
    deinit { automationDestroy(pointer) }

    func call(_ operation: String, time: String, zone: String = "America/Chicago",
              coordinate: (Double, Double)? = (41.88, -87.63),
              limits: [String: [String: Double]] = ["color": ["min": 0, "max": 100],
                                                  "whitepoint": ["min": 50, "max": 100]],
              bedtime: String? = nil, wake: String? = nil,
              state: String? = nil, kind: String = "sample", channel: String = "both",
              value: Double? = nil, otherValue: Double? = nil, slider: Bool = false,
              attended: Bool = false, away: Bool = false, colorOffset: Double = 0,
              whitepointOffset: Double = 0, timeline: Bool? = nil, active: Bool = true,
              fixedOffsetSeconds: Int? = nil, closeDayIfDue: Bool = false, reuseState: Bool? = nil) throws -> [String: Any] {
        let date = try #require(ISO8601DateFormatter().date(from: time))
        var input: [String: Any] = [
            "epochSeconds": date.timeIntervalSince1970, "timeZone": zone, "presets": [], "limits": limits,
        ]
        input["latitude"] = coordinate?.0
        input["longitude"] = coordinate?.1
        input["bedtime"] = bedtime
        input["wake"] = wake
        input["fixedOffsetSeconds"] = fixedOffsetSeconds
        var action: [String: Any] = [
            "kind": kind, "channel": channel, "slider": slider, "attended": attended, "away": away,
            "active": active, "closeDayIfDue": closeDayIfDue, "colorOffset": colorOffset, "whitepointOffset": whitepointOffset,
        ]
        action["value"] = value
        action["otherValue"] = otherValue
        var request: [String: Any] = ["operation": operation, "input": input, "action": action]
        request["state"] = state
        request["timeline"] = timeline
        request["reuseState"] = reuseState
        let payload = try JSONSerialization.data(withJSONObject: request)
        var size: Int32 = 0
        let raw = try #require(payload.withUnsafeBytes { bytes in
            automationCall(pointer, bytes.bindMemory(to: UInt8.self).baseAddress, Int32(bytes.count), &size)
        })
        defer { automationFree(raw) }
        let response = try #require(JSONSerialization.jsonObject(with: Data(bytes: raw, count: Int(size))) as? [String: Any])
        #expect(response["error"] == nil)
        return response
    }
}

@Test func chartPredictsLearnedPhasesWithoutChangingSessionTiming() throws {
    let session = Session()
    let noon = "2025-06-21T17:00:00Z"
    let dusk = "2025-06-22T01:00:00Z"
    let initial = try object(session.call("learn", time: noon, kind: "preset", channel: "both",
                                         value: 70, otherValue: 63), "learned")
    let state = try #require(initial["state"] as? String)
    let tweaked = try object(session.call("learn", time: dusk, state: state, kind: "nudge",
                                         channel: "color", value: 25), "learned")
    let learnedState = try #require(tweaked["state"] as? String)

    let model = try storedModel(learnedState)
    let learning = try object(tweaked, "learning")
    for (key, channel) in [("colorShape", model.color), ("whitepointShape", model.whitepoint)] {
        let shape = try object(learning, key)
        let samples = try #require(shape["learned"] as? [Double])
        let baseline = try #require(shape["plain"] as? [Double])
        let known = try #require(shape["known"] as? [Bool])
        #expect(samples.count == 13 && baseline.count == 13 && known.count == 13)
        #expect(samples.first == samples.last)
        #expect(samples[6] == channel.shown(at: SolarCurve.Anchor.day.rawValue))
        #expect(known[6] == channel.isLearnedAnchor(SolarCurve.Anchor.day.rawValue))
        #expect(baseline[6] == channel.state.base[SolarCurve.Anchor.day.rawValue])
    }

    let timeline = try object(session.call("calculate", time: noon, state: learnedState, timeline: true), "timeline")
    let points = try #require(timeline["points"] as? [[String: Double]])
    #expect(points.count == 73)
    let disabled = try object(session.call("calculate", time: noon, state: learnedState,
                                           colorOffset: -5, timeline: true, active: false), "timeline")
    let plain = try #require(disabled["points"] as? [[String: Double]])
    #expect(plain[36]["color"] == 95)
    for time in [noon, dusk] {
        let date = try #require(ISO8601DateFormatter().date(from: time))
        let point = try #require(points.first { $0["epochSeconds"] == date.timeIntervalSince1970 })
        let live = try object(object(Session().call("learn", time: time, state: learnedState), "learned"), "sample")
        #expect(point["color"] == live["color"] as? Double)
        #expect(point["whitepoint"] == live["whitepoint"] as? Double)
    }
    #expect(points[36]["color"] != points[60]["color"])

    // A chart read for another date and older model must preserve the live gesture.
    let control = Session()
    let observed = Session()
    func nudge(_ target: Session, time: String, state: String?, value: Double) throws -> [String: Any] {
        try object(target.call("learn", time: time, state: state, kind: "nudge", channel: "color",
                               value: value, slider: true), "learned")
    }
    let baseline = try #require(nudge(control, time: noon, state: nil, value: 70)["state"] as? String)
    let interposed = try #require(nudge(observed, time: noon, state: nil, value: 70)["state"] as? String)
    _ = try observed.call("calculate", time: dusk, state: learnedState, timeline: true)
    let next = "2025-06-21T17:00:01Z"
    #expect(try nudge(control, time: next, state: baseline, value: 80)["state"] as? String
        == nudge(observed, time: next, state: interposed, value: 80)["state"] as? String)
}

@Test func leavingAutoEndsTheSliderGestureBeforeTheNextNudge() throws {
    func upperLimitAfterSecondNudge(leaveAuto: Bool) throws -> Double {
        let session = Session()
        let time = "2025-06-21T17:00:00Z"
        let limits = ["color": ["min": 20.0, "max": 70.0], "whitepoint": ["min": 50.0, "max": 100.0]]
        let first = try object(session.call("learn", time: time, limits: limits, kind: "nudge",
                                            channel: "color", value: 90, slider: true), "learned")
        var state = try #require(first["state"] as? String)
        let pushed = try #require(first["limits"] as? [String: [String: Double]])
        #expect(pushed["color"]?["max"] == 90)
        if leaveAuto {
            for active in [false, true] {
                let tick = try object(session.call("learn", time: time, limits: pushed, state: state,
                                                   kind: "tick", active: active), "learned")
                state = try #require(tick["state"] as? String)
            }
        }
        let next = try object(session.call("learn", time: "2025-06-21T17:00:01Z", limits: pushed,
                                           state: state, kind: "nudge", channel: "color", value: 80,
                                           slider: true), "learned")
        return try #require(object(object(next, "limits"), "color")["max"] as? Double)
    }

    #expect(try upperLimitAfterSecondNudge(leaveAuto: false) == 80)
    #expect(try upperLimitAfterSecondNudge(leaveAuto: true) == 90)
}

@Test func chartUsesRealLocalDayLengthAndSharedBedtimeAdmission() throws {
    let session = Session()
    for (time, hours) in [("2025-03-09T17:00:00Z", 23), ("2025-11-02T18:00:00Z", 25)] {
        let timeline = try object(session.call("calculate", time: time, timeline: true), "timeline")
        let points = try #require(timeline["points"] as? [[String: Double]])
        let first = try #require(points.first?["epochSeconds"])
        let last = try #require(points.last?["epochSeconds"])
        #expect(last - first == Double(hours * 3600))
    }
    let evening = "2025-06-21T22:00:00Z"
    let accepted = try object(session.call("calculate", time: evening, bedtime: "22:15"), "sample")
    let rejected = try object(session.call("calculate", time: evening, bedtime: "12:00"), "sample")
    #expect(accepted["effectiveBedtime"] as? Bool == true)
    #expect(rejected["effectiveBedtime"] as? Bool == false)
    let late = try object(object(session.call("learn", time: evening, bedtime: "02:00", wake: "06:00"),
                                 "learned"), "sample")
    #expect(late["effectiveBedtime"] as? Bool == true)
}

private func object(_ response: [String: Any], _ name: String) throws -> [String: Any] {
    try #require(response[name] as? [String: Any])
}

private func storedModel(_ state: String) throws -> HabitModel {
    let payload = try #require(Data(base64Encoded: state))
    let envelope = try #require(JSONSerialization.jsonObject(with: payload) as? [String: Any])
    let encoded = try #require(envelope["model"] as? String)
    let modelData = try #require(Data(base64Encoded: encoded))
    return try #require(HabitModel.decode(modelData))
}

@Test func solarUsesSharedPositionAndIanaFallback() throws {
    #expect(automationABIVersion() == 1)
    let session = Session()
    let time = "2025-06-21T01:30:00Z"
    let fallback = try object(session.call("calculate", time: time, coordinate: nil), "sample")
    let date = try #require(ISO8601DateFormatter().date(from: time))
    let zone = try #require(TimeZone(identifier: "America/Chicago"))
    let point = ApproximateLocation.from(zone, at: date)
    let manual = try object(session.call("calculate", time: time, coordinate: (point.latitude, point.longitude)), "sample")
    let elevation = try #require(fallback["elevation"] as? Double)
    #expect(abs(elevation - SolarCalculator.elevation(at: date, latitude: point.latitude, longitude: point.longitude)) < 1e-10)
    #expect(elevation == manual["elevation"] as? Double)
    #expect(fallback["locationSource"] as? String == "timeZone")
    #expect(manual["locationSource"] as? String == "manual")
    let normalWhitepoint = try #require(fallback["whitepoint"] as? Double)
    let bandedWhitepoint = try #require(fallback["bandedWhitepoint"] as? Double)
    #expect(abs(bandedWhitepoint - (50 + normalWhitepoint / 2)) < 1e-8)
    #expect(try session.call("sunrise", time: time)["sunrise"] as? Double ?? 0 > date.timeIntervalSince1970)
    #expect(try session.call("sunrise", time: time, coordinate: (90, 0))["sunrise"] == nil)
}

@Test(arguments: [90.0, -90.0])
func polarTimelineAndLearnedAutoReachDayAndLate(latitude: Double) throws {
    let session = Session()
    let time = "2025-06-21T12:00:00Z"
    let coordinate = (latitude, 0.0)
    let timeline = try object(session.call("calculate", time: time, zone: "Etc/UTC",
                                           coordinate: coordinate, timeline: true), "timeline")
    let points = try #require(timeline["points"] as? [[String: Double]])
    let colors = points.compactMap { $0["color"] }
    #expect(colors.count == 73)
    #expect(try #require(colors.min()) < 1)
    #expect(try #require(colors.max()) > 99)
    #expect(colors.count { $0 > 2 && $0 < 98 } > colors.count / 3)

    let sample = try object(object(session.call("learn", time: time, zone: "Etc/UTC",
                                                coordinate: coordinate), "learned"), "sample")
    let date = try #require(ISO8601DateFormatter().date(from: time))
    let point = try #require(points.first { $0["epochSeconds"] == date.timeIntervalSince1970 })
    #expect(sample["color"] as? Double == point["color"])
    #expect(sample["fromAnchor"] as? Int == SolarCurve.Anchor.day.rawValue)
}

@Test func bedAndWakeUseTheLocalWallClock() throws {
    let session = Session()
    let time = "2025-06-21T09:00:00Z"
    let normal = try object(session.call("calculate", time: time), "sample")
    let scheduled = try object(session.call(
        "calculate", time: time, bedtime: "22:30", wake: "04:00"), "sample")
    #expect(normal["color"] as? Double ?? 100 < 100)
    #expect(scheduled["color"] as? Double == 100)
    #expect(scheduled["whitepoint"] as? Double == 100)
    #expect((scheduled["statusLine"] as? String)?.contains("wake time") == true)
    let evening = "2025-06-21T03:15:00Z"
    let bedtime = try object(session.call(
        "calculate", time: evening, bedtime: "22:15"), "sample")
    #expect(bedtime["color"] as? Double == 0)
    #expect((bedtime["statusLine"] as? String)?.contains("bedtime") == true)

    let springForward = try object(session.call(
        "calculate", time: "2025-03-09T08:00:00Z", wake: "02:30"), "sample")
    #expect(springForward["color"] as? Double == 100)
}

@Test func learnedNudgePersistsAndCanBeResetRestoredAndDisabled() throws {
    let session = Session()
    let time = "2025-06-21T01:30:00Z"
    let adjusted = try object(session.call("learn", time: time, kind: "nudge", channel: "color", value: 35), "learned")
    #expect(abs((try object(adjusted, "sample")["color"] as? Double ?? 0) - 35) < 1e-8)
    let state = try #require(adjusted["state"] as? String)
    let relaunched = Session()
    let recalled = try object(relaunched.call("learn", time: time, state: state), "learned")
    #expect(try object(recalled, "sample")["color"] as? Double == object(adjusted, "sample")["color"] as? Double)

    let reset = try object(relaunched.call("learn", time: time, state: state, kind: "reset"), "learned")
    let resetState = try #require(reset["state"] as? String)
    let resetStatus = try object(reset, "learning")
    #expect(resetStatus["backups"] as? Int == 1)
    #expect(resetStatus["anchors"] as? Int == 0)
    let restored = try object(relaunched.call("learn", time: time, state: resetState, kind: "restore"), "learned")
    #expect(abs((try object(restored, "sample")["color"] as? Double ?? 0) - 35) < 1e-8)

    let disabled = try object(session.call("learn", time: time, state: state, kind: "disable"), "learned")
    #expect(try object(disabled, "learning")["enabled"] as? Bool == false)
    #expect(abs((try object(disabled, "sample")["color"] as? Double ?? 0) - 35) < 1e-8)
    let disabledState = try #require(disabled["state"] as? String)
    let colorOffset = try #require(disabled["colorOffset"] as? Double)
    let whitepointOffset = try #require(disabled["whitepointOffset"] as? Double)
    let enabled = try object(session.call(
        "learn", time: time, state: disabledState, kind: "enable",
        colorOffset: colorOffset, whitepointOffset: whitepointOffset), "learned")
    #expect(try object(enabled, "learning")["enabled"] as? Bool == true)
    #expect(abs((try object(enabled, "sample")["color"] as? Double ?? 0) - 35) < 1e-8)
}

@Test func aSliderCanPushTheFlagsAndAnUnattendedTickCanCloseTheDay() throws {
    let session = Session()
    let time = "2025-06-21T01:30:00Z"
    let limits: [String: [String: Double]] = [
        "color": ["min": 30, "max": 85], "whitepoint": ["min": 50, "max": 100],
    ]
    let nudged = try object(session.call("learn", time: time, limits: limits, kind: "nudge",
                                        channel: "color", value: 15, slider: true), "learned")
    let state = try #require(nudged["state"] as? String)
    let returnedLimits = try object(nudged, "limits")
    let color = try object(returnedLimits, "color")
    #expect(color["min"] as? Double == 15)

    let model = try storedModel(state)
    let day = try #require(model.dayStart)

    let pushedLimits = try #require(returnedLimits as? [String: [String: Double]])
    let result = try object(session.call("learn", time: "2025-06-21T10:00:00Z", limits: pushedLimits,
                                         state: state, kind: "tick", away: true), "learned")
    let closedState = try #require(result["state"] as? String)
    let advanced = try storedModel(closedState)
    #expect(advanced.dayStart?.timeIntervalSince(day) == 86_400)
}

@Test func attendedTicksAccumulateVotesAndPresenceBreaksDoNotBridgeTime() throws {
    let session = Session()
    let noon = "2025-06-21T17:00:00Z"
    let nudged = try object(session.call("learn", time: noon, kind: "nudge", channel: "color", value: 63), "learned")
    var state = try #require(nudged["state"] as? String)
    let unchanged = try object(session.call("learn", time: noon, state: state, kind: "tick", attended: true), "learned")
    #expect(unchanged["state"] as? String == state)
    for minute in 1...14 {
        let time = "2025-06-21T17:\(String(format: "%02d", minute)):00Z"
        let result = try object(session.call("learn", time: time, state: state, kind: "tick", attended: true), "learned")
        state = try #require(result["state"] as? String)
    }
    let dayAnchor = SolarCurve.Anchor.day.rawValue
    let accumulated = try storedModel(state)
    #expect(accumulated.color.state.buckets[dayAnchor].total >= HabitModel.Rules.dwell)
    let suspended = try object(session.call("learn", time: "2025-06-21T17:15:00Z",
                                            state: state, kind: "tick", away: true), "learned")
    #expect(suspended["state"] as? String == state)
    let resumed = try object(session.call("learn", time: "2025-06-21T19:00:00Z",
                                          state: state, kind: "tick", attended: true), "learned")
    #expect(resumed["state"] as? String == state)

    let closed = try object(session.call("learn", time: "2025-06-22T10:00:00Z",
                                          state: state, kind: "tick", away: true), "learned")
    let closedState = try #require(closed["state"] as? String)
    let model = try storedModel(closedState)
    #expect(model.color.votes(at: dayAnchor) == [HabitModel.Vote(value: -0.37, weight: 3)])
}

@Test func changingAFixedValueMovesThePin() throws {
    let session = Session()
    let limits: [String: [String: Double]] = [
        "color": ["min": 80, "max": 80], "whitepoint": ["min": 50, "max": 100],
    ]
    let result = try object(session.call("learn", time: "2025-06-21T17:00:00Z", limits: limits,
                                        kind: "nudge", channel: "color", value: 30), "learned")
    let color = try object(object(result, "limits"), "color")
    #expect(color["min"] as? Double == 30)
    #expect(color["max"] as? Double == 30)
    #expect(try object(result, "sample")["color"] as? Double == 30)
}

@Test func aHandSetLimitTakesOwnershipOfALearnedFlag() throws {
    let session = Session()
    let nudged = try object(session.call("learn", time: "2025-06-21T17:00:00Z",
                                        kind: "nudge", channel: "color", value: 80), "learned")
    var state = try #require(nudged["state"] as? String)
    var result = nudged
    for day in 21...24 {
        for minute in 0...12 {
            let time = "2025-06-\(day)T17:\(String(format: "%02d", minute)):00Z"
            result = try object(session.call("learn", time: time, state: state, kind: "tick", attended: true), "learned")
            state = try #require(result["state"] as? String)
        }
        result = try object(session.call("learn", time: "2025-06-\(day + 1)T10:00:00Z",
                                         state: state, kind: "tick", away: true), "learned")
        state = try #require(result["state"] as? String)
    }
    let learned = try storedModel(state)
    #expect(learned.color.hasLearnedFlag(.upper))
    #expect(learned.color.flags.upperBound == 0.8)
    let limits = try #require(result["limits"] as? [String: [String: Double]])
    let accepted = try object(session.call("learn", time: "2025-06-25T17:00:00Z", limits: limits,
                                           state: state, kind: "setLimits", channel: "color"), "learned")
    let acceptedState = try #require(accepted["state"] as? String)
    let hand = try storedModel(acceptedState)
    #expect(!hand.color.hasLearnedFlag(.upper))
    #expect(hand.color.flags.upperBound == 0.8)
    #expect(hand.color.votes(at: SolarCurve.Anchor.day.rawValue) == HabitModel.Channel.standing)
}

@Test func launchOrWakeClosesAnElapsedLearningDayBeforeAttendedTicks() throws {
    let earlier = Session()
    let initial = try object(earlier.call("learn", time: "2025-06-21T01:30:00Z", kind: "tick"), "learned")
    let state = try #require(initial["state"] as? String)
    let day = try #require(storedModel(state).dayStart)

    let relaunched = Session()
    let result = try object(relaunched.call("learn", time: "2025-06-21T10:00:00Z", state: state,
                                            kind: "tick", attended: true, closeDayIfDue: true), "learned")
    let closed = try #require(result["state"] as? String)
    #expect(try storedModel(closed).dayStart?.timeIntervalSince(day) == 86_400)
}

@Test func newerAndDamagedLearningStateStayUntouched() throws {
    let session = Session()
    let time = "2025-06-21T01:30:00Z"
    let newer = try JSONSerialization.data(withJSONObject: [
        "model": Data(#"{"version":2}"#.utf8).base64EncodedString(), "enabled": true, "backups": [],
    ]).base64EncodedString()
    for state in [newer, "not a learning save"] {
        for kind in ["tick", "nudge", "reset"] {
            let result = try object(session.call("learn", time: time, state: state, kind: kind, value: 35), "learned")
            #expect(result["state"] as? String == state)
            #expect(result["stateUnavailable"] as? Bool == true)
            #expect(try object(result, "learning")["enabled"] as? Bool == false)
        }
    }
}

@Test func disablingDSTChangesWallTimeButKeepsTheIanaFallbackCoordinate() throws {
    let session = Session()
    let time = "2025-06-21T03:30:00Z"
    let dst = try object(session.call("calculate", time: time, coordinate: nil, bedtime: "22:30"), "sample")
    let fixed = try object(session.call("calculate", time: time, coordinate: nil, bedtime: "22:30",
                                        fixedOffsetSeconds: -6 * 3600), "sample")
    #expect(dst["elevation"] as? Double == fixed["elevation"] as? Double)
    #expect(dst["color"] as? Double == 0)
    #expect((fixed["color"] as? Double ?? 0) > 0)
    let atBedtime = try object(session.call("calculate", time: "2025-06-21T04:30:00Z", coordinate: nil,
                                            bedtime: "22:30", fixedOffsetSeconds: -6 * 3600), "sample")
    #expect(atBedtime["color"] as? Double == 0)
}

@Test func aReusedLearningStateOmitsAnUnchangedPayloadButReturnsEdits() throws {
    let session = Session()
    let time = "2025-06-21T01:30:00Z"
    let before = try object(session.call("learn", time: time), "learned")
    #expect(before["usesCachedState"] as? Bool == true)
    #expect(before["state"] is String)
    let same = try object(session.call("learn", time: time, reuseState: true), "learned")
    #expect(same["stateUnchanged"] as? Bool == true)
    #expect(same["state"] == nil)
    let edit = try object(session.call("learn", time: time, kind: "nudge", channel: "color",
                                       value: 35, reuseState: true), "learned")
    #expect(edit["state"] is String)
    #expect(edit["stateUnchanged"] == nil)
}
