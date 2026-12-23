// Shiny.Locations.Push - the location push extension's platform-free half: payload parsing, the reply body, the
// configuration the app writes, and the record queue. Foundation only, so the tests compile it for macOS with swiftc
// and check it against the C# side (tests/Shiny.Locations.Push.Tests). The wire contract lives in three places - this
// file, src/Shiny.Locations.Push/Infrastructure and the server (Shiny.Extensions.Push) - change them together.
import Foundation

enum ShinyLocationPushKeys {
    static let queryId = "shinyLocationQueryId"
    static let replyUri = "shinyLocationQueryReplyUri"
    static let aps = "aps"
    static let directory = "ShinyLocationPush"
    static let configFile = "config.json"
    static let queueFile = "queue.jsonl"
}

enum ShinyLocationQueryOutcome: String {
    case ok, denied, timeout, unavailable

    /// A query that was allowed to run: a fix wins, otherwise a timeout, otherwise unavailable.
    static func resolve(permitted: Bool, fix: ShinyLocationFix?, timedOut: Bool) -> ShinyLocationQueryOutcome {
        if !permitted { return .denied }
        if fix != nil { return .ok }
        return timedOut ? .timeout : .unavailable
    }
}

/// ISO-8601 in UTC with milliseconds, e.g. 2026-12-23T10:15:30.123Z - the same string the C# side writes.
enum ShinyLocationPushTime {
    private static let formatter: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        f.timeZone = TimeZone(identifier: "UTC")
        return f
    }()
    private static let lock = NSLock()

    static func format(_ date: Date) -> String {
        lock.lock(); defer { lock.unlock() }
        return formatter.string(from: date)
    }

    static func parse(_ value: String) -> Date? {
        lock.lock(); defer { lock.unlock() }
        return formatter.date(from: value)
    }
}

struct ShinyLocationFix {
    var latitude: Double
    var longitude: Double
    var horizontalAccuracy: Double
    var altitude: Double?
    var verticalAccuracy: Double?
    var speed: Double?
    var course: Double?
    var timestamp: Date
}

struct ShinyLocationQuery {
    let queryId: String
    /// exactly as the server sent it - the reply URL is opaque (normally signed) and never rewritten
    let replyUri: String
    let data: [String: String]

    enum ParseResult {
        /// no shinyLocationQueryId - not ours
        case notAQuery
        /// a location query that cannot be answered: an empty id, or no usable reply URL
        case invalid
        case query(ShinyLocationQuery)
    }

    static func parse(_ payload: [AnyHashable: Any], defaultReplyUri: String?) -> ParseResult {
        guard let rawId = payload[ShinyLocationPushKeys.queryId] else { return .notAQuery }
        guard let queryId = rawId as? String, !queryId.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return .invalid }

        let sent = payload[ShinyLocationPushKeys.replyUri] as? String
        guard let replyUri = [sent, defaultReplyUri].compactMap({ $0 }).first(where: isReplyUri) else { return .invalid }

        var data: [String: String] = [:]
        for (key, value) in payload {
            if let key = key as? String, let value = value as? String,
               key != ShinyLocationPushKeys.queryId, key != ShinyLocationPushKeys.replyUri, key != ShinyLocationPushKeys.aps {
                data[key] = value
            }
        }
        return .query(ShinyLocationQuery(queryId: queryId, replyUri: replyUri, data: data))
    }

    static func isReplyUri(_ value: String) -> Bool {
        guard let url = URL(string: value), let scheme = url.scheme?.lowercased(), url.host != nil else { return false }
        return scheme == "https" || scheme == "http"
    }
}

/// config.json in the app group - written by the app at Register and on every launch while registered. Its absence
/// means location push is not registered, so the extension answers denied.
struct ShinyLocationPushConfig {
    var accuracy = "best"
    var timeoutSeconds: Double = 10
    var defaultReplyUri: String?
    var headers: [String: String] = [:]

    static func decode(_ data: Data) -> ShinyLocationPushConfig? {
        guard let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return nil }
        var config = ShinyLocationPushConfig()
        if let accuracy = json["accuracy"] as? String { config.accuracy = accuracy }
        if let timeout = json["timeoutSeconds"] as? NSNumber, timeout.doubleValue > 0 { config.timeoutSeconds = timeout.doubleValue }
        config.defaultReplyUri = json["defaultReplyUri"] as? String
        if let headers = json["headers"] as? [String: String] { config.headers = headers }
        return config
    }
}

private extension KeyedEncodingContainer {
    mutating func encodeOrNull<T: Encodable>(_ value: T?, forKey key: Key) throws {
        if let value = value { try encode(value, forKey: key) } else { try encodeNil(forKey: key) }
    }
}

/// The reply body - every key is always written, the numbers and timestamp are null without a fix.
struct ShinyLocationReply: Encodable {
    let queryId: String
    let outcome: ShinyLocationQueryOutcome
    let fix: ShinyLocationFix?
    let platform: String

    private enum CodingKeys: String, CodingKey {
        case queryId, outcome, latitude, longitude, horizontalAccuracy, altitude, verticalAccuracy, speed, course, timestamp, platform
    }

    func encode(to encoder: Encoder) throws {
        // a fix only goes out with ok
        let sent = outcome == .ok ? fix : nil
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(queryId, forKey: .queryId)
        try c.encode(outcome.rawValue, forKey: .outcome)
        try c.encodeOrNull(sent?.latitude, forKey: .latitude)
        try c.encodeOrNull(sent?.longitude, forKey: .longitude)
        try c.encodeOrNull(sent?.horizontalAccuracy, forKey: .horizontalAccuracy)
        try c.encodeOrNull(sent?.altitude, forKey: .altitude)
        try c.encodeOrNull(sent?.verticalAccuracy, forKey: .verticalAccuracy)
        try c.encodeOrNull(sent?.speed, forKey: .speed)
        try c.encodeOrNull(sent?.course, forKey: .course)
        try c.encodeOrNull(sent.map { ShinyLocationPushTime.format($0.timestamp) }, forKey: .timestamp)
        try c.encode(platform, forKey: .platform)
    }

    func json() -> Data {
        (try? JSONEncoder().encode(self)) ?? Data()
    }

    /// POST {replyUri} with Content-Type: application/json and the configured static headers.
    func request(to replyUri: String, headers: [String: String], timeout: TimeInterval) -> URLRequest? {
        guard let url = URL(string: replyUri) else { return nil }
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        request.httpMethod = "POST"
        for (key, value) in headers { request.setValue(value, forHTTPHeaderField: key) }
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = json()
        return request
    }
}

/// One line of queue.jsonl - read by the app (LocationQueryStore) when it next runs.
struct ShinyLocationQueryRecord: Encodable {
    let query: ShinyLocationQuery
    let outcome: ShinyLocationQueryOutcome
    let fix: ShinyLocationFix?
    let at: Date
    let delivered: Bool
    let platform: String

    private enum CodingKeys: String, CodingKey { case queryId, replyUri, data, outcome, fix, at, delivered, platform }
    private enum FixKeys: String, CodingKey { case latitude, longitude, horizontalAccuracy, altitude, verticalAccuracy, speed, course, timestamp }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(query.queryId, forKey: .queryId)
        try c.encode(query.replyUri, forKey: .replyUri)
        try c.encode(query.data, forKey: .data)
        try c.encode(outcome.rawValue, forKey: .outcome)
        if let fix = outcome == .ok ? fix : nil {
            var f = c.nestedContainer(keyedBy: FixKeys.self, forKey: .fix)
            try f.encode(fix.latitude, forKey: .latitude)
            try f.encode(fix.longitude, forKey: .longitude)
            try f.encode(fix.horizontalAccuracy, forKey: .horizontalAccuracy)
            try f.encodeOrNull(fix.altitude, forKey: .altitude)
            try f.encodeOrNull(fix.verticalAccuracy, forKey: .verticalAccuracy)
            try f.encodeOrNull(fix.speed, forKey: .speed)
            try f.encodeOrNull(fix.course, forKey: .course)
            try f.encode(ShinyLocationPushTime.format(fix.timestamp), forKey: .timestamp)
        } else {
            try c.encodeNil(forKey: .fix)
        }
        try c.encode(ShinyLocationPushTime.format(at), forKey: .at)
        try c.encode(delivered, forKey: .delivered)
        try c.encode(platform, forKey: .platform)
    }
}

/// The ShinyLocationPush folder in the app group container.
struct ShinyLocationPushStore {
    let directory: URL

    var configURL: URL { directory.appendingPathComponent(ShinyLocationPushKeys.configFile) }
    var queueURL: URL { directory.appendingPathComponent(ShinyLocationPushKeys.queueFile) }

    /// nil when the app has not registered (or has unregistered)
    func loadConfig() -> ShinyLocationPushConfig? {
        guard let data = try? Data(contentsOf: configURL) else { return nil }
        return ShinyLocationPushConfig.decode(data)
    }

    /// Appends one JSON line. The app drains the queue by renaming it, so this always opens (or creates) the current one.
    func append(_ record: ShinyLocationQueryRecord) {
        guard var line = try? JSONEncoder().encode(record) else { return }
        line.append(0x0A)
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        if !FileManager.default.fileExists(atPath: queueURL.path) {
            FileManager.default.createFile(atPath: queueURL.path, contents: nil)
        }
        guard let handle = try? FileHandle(forWritingTo: queueURL) else { return }
        defer { try? handle.close() }
        _ = try? handle.seekToEnd()
        try? handle.write(contentsOf: line)
    }
}
