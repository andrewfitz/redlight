import Foundation
import Testing
@testable import RedlightPortable

@Suite struct ApproximateLocationTests {
    @Test func chicagoTimeZoneMapsNearTheCity() {
        let tz = TimeZone(identifier: "America/Chicago")!
        let coord = ApproximateLocation.from(tz)
        #expect(abs(coord.latitude - 41.85) < 1.5)
        #expect(abs(coord.longitude - (-87.65)) < 1.5)
    }

    @Test func tokyoTimeZoneMapsNearTheCity() {
        let tz = TimeZone(identifier: "Asia/Tokyo")!
        let coord = ApproximateLocation.from(tz)
        #expect(abs(coord.latitude - 35.68) < 1.5)
        #expect(abs(coord.longitude - 139.69) < 1.5)
    }

    @Test func legacyZoneNamesUseTheSameLocation() throws {
        for (alias, canonical) in [("US/Alaska", "America/Anchorage"), ("NZ", "Pacific/Auckland"),
                                   ("Asia/Calcutta", "Asia/Kolkata"), ("NZ-CHAT", "Pacific/Chatham"),
                                   ("Canada/Pacific", "America/Vancouver"), ("Canada/Eastern", "America/Toronto")] {
            #expect(ZoneCoordinates.aliases[alias] == canonical)
            let legacyZone = try #require(TimeZone(identifier: alias))
            let canonicalZone = try #require(TimeZone(identifier: canonical))
            let at = Date(timeIntervalSince1970: 1_750_000_000)
            let legacy = ApproximateLocation.from(legacyZone, at: at)
            let modern = ApproximateLocation.from(canonicalZone, at: at)
            #expect(legacy == modern)
        }
    }

    @Test func chathamQuarterHourZoneUsesTheIslandLocation() throws {
        let zone = try #require(TimeZone(identifier: "Pacific/Chatham"))
        let coord = ApproximateLocation.from(zone)
        #expect(abs(coord.latitude + 43.95) < 0.1)
        #expect(abs(coord.longitude + 176.55) < 0.1)
    }

    @Test func unknownZoneFallsBackToOffsetDerivedLongitude() {
        // Etc/GMT-3 is UTC+3 (POSIX sign inversion), no DST: 3 h × 15° = 45° E.
        let tz = TimeZone(identifier: "Etc/GMT-3")!
        let coord = ApproximateLocation.from(tz)
        #expect(abs(coord.longitude - 45) < 0.01)
        #expect(coord.latitude > -90 && coord.latitude < 90)
    }

    @Test func aZoneWithDaylightSavingMapsToTheSameCityAllYear() {
        // Nuuk observes DST. Neither its city nor its standard offset may move with it.
        let tz = TimeZone(identifier: "America/Nuuk")!
        let summer = ISO8601DateFormatter().date(from: "2025-07-01T12:00:00Z")!
        let winter = ISO8601DateFormatter().date(from: "2025-01-01T12:00:00Z")!
        let a = ApproximateLocation.from(tz, at: summer)
        let b = ApproximateLocation.from(tz, at: winter)
        #expect(tz.secondsFromGMT(for: summer) != tz.secondsFromGMT(for: winter))
        #expect(a == b)
        #expect(abs(a.latitude - 64.18) < 0.1 && abs(a.longitude - (-51.73)) < 0.1)
        #expect(ApproximateLocation.standardOffset(of: tz, at: summer)
                == ApproximateLocation.standardOffset(of: tz, at: winter))
        let chicago = TimeZone(identifier: "America/Chicago")!
        #expect(ApproximateLocation.standardOffset(of: chicago, at: summer) == -6 * 3_600)
        #expect(ApproximateLocation.standardOffset(of: chicago, at: winter) == -6 * 3_600)
    }

    @Test func generatedZoneTableIsConsistent() {
        #expect(ZoneCoordinates.table.count == ZoneCoordinates.zoneCount)
        #expect(ZoneCoordinates.aliases.count == ZoneCoordinates.aliasCount)
        #expect(ZoneCoordinates.table.values.allSatisfy { abs($0.latitude) <= 90 && abs($0.longitude) <= 180 })
        #expect(ZoneCoordinates.aliases.values.allSatisfy { ZoneCoordinates.table[$0] != nil })
    }

    #if os(macOS)
    @Test func everyZoneTheSystemKnowsHasACity() {
        // "GMT" is the one zone Foundation lists that is no place at all.
        let missing = TimeZone.knownTimeZoneIdentifiers.filter {
            ZoneCoordinates.table[ZoneCoordinates.aliases[$0] ?? $0] == nil
        }
        #expect(missing.allSatisfy { $0 == "GMT" }, "\(missing)")
    }
    #endif

    @Test func zonesTheOldHeuristicPutInTheWrongHemisphereAreRight() throws {
        for (id, latitude, longitude) in [("America/Coyhaique", -45.57, -72.07), ("Atlantic/Stanley", -51.7, -57.85),
                                          ("Pacific/Pago_Pago", -14.27, -170.7), ("Atlantic/St_Helena", -15.92, -5.7),
                                          ("Asia/Srednekolymsk", 67.47, 153.72), ("America/Thule", 76.57, -68.78)] {
            // Older system tz databases may omit a zone even when the generated table has it.
            let estimated = TimeZone(identifier: id).map { ApproximateLocation.from($0) }
            let generated = ZoneCoordinates.table[ZoneCoordinates.aliases[id] ?? id]
            let coord = try #require(estimated ?? generated, "\(id)")
            #expect(abs(coord.latitude - latitude) < 0.1 && abs(coord.longitude - longitude) < 0.1, "\(id)")
        }
    }

    /// The tz database links EST to Panama, which keeps the same clock at 9° N. It names
    /// US Eastern Standard, where EST5EDT lands too.
    @Test func estIsTheUSEastNotPanama() throws {
        let target = try #require(ZoneCoordinates.aliases["EST"])
        let est = try #require(ZoneCoordinates.table[target])
        #expect(abs(est.latitude - 40.71) < 0.1 && abs(est.longitude + 74.01) < 0.1)
        if let zone = TimeZone(identifier: "EST5EDT") {
            let withDaylightSaving = ApproximateLocation.from(zone)
            #expect(abs(withDaylightSaving.latitude - est.latitude) < 3)
            #expect(abs(withDaylightSaving.longitude - est.longitude) < 5)
        }
    }

    @Test func oldZoneNamesLandOnTheirOwnPlaceNotTheZoneSharingTheirClock() throws {
        // Since 2022 the tz database links these to another country's zone with the same
        // clock: Truk to Port Moresby, Iceland to Abidjan, the South Pole to Auckland (it
        // goes to McMurdo, the nearest city the tz database has).
        for (id, latitude, longitude) in [
            ("Pacific/Truk", 7.42, 151.78), ("Pacific/Yap", 9.52, 138.13), ("Pacific/Ponape", 6.97, 158.22),
            ("Iceland", 64.15, -21.85), ("Atlantic/Jan_Mayen", 70.92, -8.72), ("Antarctica/South_Pole", -77.83, 166.6),
            ("America/Yellowknife", 62.45, -114.35), ("America/Coral_Harbour", 64.13, -83.17),
            ("America/Thunder_Bay", 48.38, -89.25), ("America/Montreal", 45.52, -73.57),
            ("America/Argentina/ComodRivadavia", -45.87, -67.5), ("Africa/Asmera", 15.33, 38.88),
            ("Africa/Timbuktu", 16.77, -3), ("Asia/Harbin", 45.75, 126.68), ("Asia/Chungking", 29.57, 106.58),
            ("Asia/Kashgar", 39.48, 75.98), ("Europe/Belfast", 54.6, -5.93), ("Pacific/Johnston", 16.75, -169.52),
        ] {
            // The table itself, whether or not this macOS still knows the name.
            let coord = try #require(ZoneCoordinates.table[ZoneCoordinates.aliases[id] ?? id], "\(id)")
            #expect(abs(coord.latitude - latitude) < 0.1 && abs(coord.longitude - longitude) < 0.1, "\(id)")
            if let zone = TimeZone(identifier: id) {
                #expect(ApproximateLocation.from(zone) == coord, "\(id)")
            }
        }
    }

    @Test func southernHemisphereZonesGetANegativeLatitude() {
        for id in ["Australia/Darwin", "America/La_Paz", "Africa/Maputo", "Pacific/Apia",
                   "Asia/Makassar", "Pacific/Chatham", "America/Cuiaba"] {
            let tz = TimeZone(identifier: id)!
            #expect(ApproximateLocation.from(tz).latitude < 0, "\(id)")
        }
    }

    @Test func farEasternOffsetsWrapWestOfTheAntimeridian() {
        // Etc/GMT-14 is UTC+14, standard time only. 14 h × 15° = 210° → −150°.
        let tz = TimeZone(identifier: "Etc/GMT-14")!
        let coord = ApproximateLocation.from(tz)
        #expect(abs(coord.longitude - (-150)) < 0.01)
    }
}
