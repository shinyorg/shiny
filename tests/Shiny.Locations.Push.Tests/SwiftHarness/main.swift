// Drives ShinyLocationPushCore.swift (the iOS extension's platform-free half) from the C# contract tests.
//   parse <payload.json> [defaultReplyUri]          -> {"kind":"query|notAQuery|invalid", "queryId", "replyUri", "data"}
//   reply <queryId> <outcome> <fix.json|-> <platform> -> the reply body
//   request <replyUri> <headers.json> <queryId>     -> {"method","url","contentType","headers"} of the reply request
//   record <dir> <payload.json> <outcome> <fix.json|-> <delivered> <atUnixMs>  -> appends to <dir>/queue.jsonl
//   config <dir>                                    -> the decoded config.json, or null
//   resolve <permitted> <hasFix> <timedOut>         -> the outcome
import Foundation

func fail(_ message: String) -> Never {
    FileHandle.standardError.write((message + "\n").data(using: .utf8)!)
    exit(1)
}

func readJson(_ path: String) -> Any {
    guard let data = FileManager.default.contents(atPath: path),
          let json = try? JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed]) else { fail("bad json: \(path)") }
    return json
}

func readFix(_ path: String) -> ShinyLocationFix? {
    if path == "-" { return nil }
    guard let d = readJson(path) as? [String: Any] else { fail("fix is not an object") }
    func opt(_ key: String) -> Double? { (d[key] as? NSNumber)?.doubleValue }
    guard let ts = d["timestamp"] as? String, let date = ShinyLocationPushTime.parse(ts) else { fail("fix timestamp") }
    return ShinyLocationFix(
        latitude: opt("latitude")!, longitude: opt("longitude")!, horizontalAccuracy: opt("horizontalAccuracy")!,
        altitude: opt("altitude"), verticalAccuracy: opt("verticalAccuracy"), speed: opt("speed"), course: opt("course"),
        timestamp: date
    )
}

func printJson(_ value: Any) {
    let data = try! JSONSerialization.data(withJSONObject: value, options: [.sortedKeys, .fragmentsAllowed])
    print(String(data: data, encoding: .utf8)!)
}

func outcome(_ s: String) -> ShinyLocationQueryOutcome {
    guard let o = ShinyLocationQueryOutcome(rawValue: s) else { fail("outcome \(s)") }
    return o
}

let args = CommandLine.arguments
guard args.count >= 2 else { fail("command?") }

switch args[1] {
case "parse":
    guard let payload = readJson(args[2]) as? [String: Any] else { fail("payload is not an object") }
    switch ShinyLocationQuery.parse(payload, defaultReplyUri: args.count > 3 ? args[3] : nil) {
    case .notAQuery: printJson(["kind": "notAQuery"])
    case .invalid: printJson(["kind": "invalid"])
    case .query(let q): printJson(["kind": "query", "queryId": q.queryId, "replyUri": q.replyUri, "data": q.data])
    }

case "reply":
    let reply = ShinyLocationReply(queryId: args[2], outcome: outcome(args[3]), fix: readFix(args[4]), platform: args[5])
    print(String(data: reply.json(), encoding: .utf8)!)

case "request":
    let headers = readJson(args[3]) as? [String: String] ?? [:]
    let reply = ShinyLocationReply(queryId: args[4], outcome: .denied, fix: nil, platform: "ios")
    guard let request = reply.request(to: args[2], headers: headers, timeout: 8) else { fail("no request") }
    printJson([
        "method": request.httpMethod ?? "",
        "url": request.url?.absoluteString ?? "",
        "headers": request.allHTTPHeaderFields ?? [:]
    ])

case "record":
    guard let payload = readJson(args[3]) as? [String: Any],
          case .query(let q) = ShinyLocationQuery.parse(payload, defaultReplyUri: nil) else { fail("record needs a valid query") }
    let at = Date(timeIntervalSince1970: Double(args[7])! / 1000)
    let store = ShinyLocationPushStore(directory: URL(fileURLWithPath: args[2]))
    store.append(ShinyLocationQueryRecord(query: q, outcome: outcome(args[4]), fix: readFix(args[5]), at: at, delivered: args[6] == "true", platform: "ios"))

case "config":
    let store = ShinyLocationPushStore(directory: URL(fileURLWithPath: args[2]))
    guard let c = store.loadConfig() else { print("null"); break }
    printJson([
        "accuracy": c.accuracy,
        "timeoutSeconds": c.timeoutSeconds,
        "defaultReplyUri": c.defaultReplyUri as Any? ?? NSNull(),
        "headers": c.headers
    ])

case "resolve":
    let fix = args[3] == "true" ? ShinyLocationFix(latitude: 0, longitude: 0, horizontalAccuracy: 0, timestamp: Date()) : nil
    print(ShinyLocationQueryOutcome.resolve(permitted: args[2] == "true", fix: fix, timedOut: args[4] == "true").rawValue)

default:
    fail("unknown command \(args[1])")
}
