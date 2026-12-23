// Shiny.Locations.Push stock location push service extension. Compiled by Shiny.Locations.Push.targets with swiftc,
// together with ShinyLocationPushCore.swift; there is no Xcode project and no .NET runtime in the extension.
//
// iOS starts it for every push sent with apns-push-type: location to {bundleId}.location-query - even when the app
// is not running. It reads the query from the payload, the configuration the app left in the app group, gets one
// location, POSTs the reply to the query's reply URL and appends a record the app collects on its next run.
// Whatever happens the server hears back exactly once: ok, denied (no Always authorization / not registered),
// timeout, or unavailable.
import CoreLocation
import Foundation
import os

private let log = Logger(subsystem: "Shiny.Locations.Push", category: "Extension")

@objc(ShinyLocationPushService)
final class ShinyLocationPushService: NSObject, CLLocationPushServiceExtension, CLLocationManagerDelegate {

    /// how long the reply POST may take; on termination only this much is waited for
    private static let replyTimeout: TimeInterval = 8
    private static let terminateWait: TimeInterval = 2

    private let lock = NSLock()
    private var finished = false
    private var completion: (() -> Void)?
    private var query: ShinyLocationQuery?
    private var store: ShinyLocationPushStore?
    private var config: ShinyLocationPushConfig?
    private var manager: CLLocationManager?

    func didReceiveLocationPushPayload(_ payload: [String: Any], completion: @escaping () -> Void) {
        self.completion = completion
        let store = Self.sharedStore()
        let config = store?.loadConfig()
        self.store = store
        self.config = config

        switch ShinyLocationQuery.parse(payload, defaultReplyUri: config?.defaultReplyUri) {
        case .notAQuery:
            log.error("location push without \(ShinyLocationPushKeys.queryId, privacy: .public) - ignored")
            completion()
            return
        case .invalid:
            log.error("location query without a usable id or reply URL - it cannot be answered")
            completion()
            return
        case .query(let query):
            self.query = query
        }

        guard store != nil, let config = config else {
            log.info("location push is not registered (no configuration in the app group) - answering denied")
            finish(.denied, nil)
            return
        }

        // CLLocationManager delivers to the run loop it was created on
        DispatchQueue.main.async {
            let manager = CLLocationManager()
            guard manager.authorizationStatus == .authorizedAlways else {
                log.info("location authorization is not Always - answering denied")
                self.finish(.denied, nil)
                return
            }
            manager.delegate = self
            manager.desiredAccuracy = Self.accuracy(config.accuracy)
            self.manager = manager

            DispatchQueue.main.asyncAfter(deadline: .now() + config.timeoutSeconds) {
                self.finish(.timeout, nil)
            }
            manager.requestLocation()
        }
    }

    func serviceExtensionWillTerminate() {
        // no answer yet: a timeout reply, waited for briefly. Already answering: just let iOS go (completion is idempotent)
        finish(.timeout, nil, wait: Self.terminateWait)
        complete()
    }

    func locationManager(_ manager: CLLocationManager, didUpdateLocations locations: [CLLocation]) {
        guard let location = locations.last else { return }
        finish(.ok, Self.fix(location))
    }

    func locationManager(_ manager: CLLocationManager, didFailWithError error: Error) {
        let denied = (error as? CLError)?.code == .denied
        finish(denied ? .denied : .unavailable, nil)
    }

    /// Sends the reply and records it - only the first call does anything. With `wait` (termination) it blocks that
    /// long for the POST and then completes regardless.
    private func finish(_ outcome: ShinyLocationQueryOutcome, _ fix: ShinyLocationFix?, wait: TimeInterval? = nil) {
        lock.lock()
        if finished { lock.unlock(); return }
        finished = true
        lock.unlock()

        if let manager = manager {
            DispatchQueue.main.async { manager.stopUpdatingLocation() }
        }
        guard let query = query else {
            complete()
            return
        }

        let reply = ShinyLocationReply(queryId: query.queryId, outcome: outcome, fix: fix, platform: "ios")
        let headers = config?.headers ?? [:]
        guard let request = reply.request(to: query.replyUri, headers: headers, timeout: Self.replyTimeout) else {
            record(query, outcome, fix, delivered: false)
            complete()
            return
        }

        let done = DispatchSemaphore(value: 0)
        let session = URLSession(configuration: .ephemeral)
        // strong captures on purpose: the extension must stay alive until the reply is recorded
        session.dataTask(with: request) { _, response, error in
            let status = (response as? HTTPURLResponse)?.statusCode ?? 0
            let delivered = error == nil && (200..<300).contains(status)
            if !delivered {
                log.error("reply not delivered (status \(status), error \(error?.localizedDescription ?? "none", privacy: .public))")
            }
            self.record(query, outcome, fix, delivered: delivered)
            done.signal()
            if wait == nil { self.complete() }
        }.resume()
        session.finishTasksAndInvalidate()

        if let wait = wait {
            if done.wait(timeout: .now() + wait) == .timedOut {
                record(query, outcome, fix, delivered: false)
            }
            complete()
        }
    }

    private var recorded = false
    private func record(_ query: ShinyLocationQuery, _ outcome: ShinyLocationQueryOutcome, _ fix: ShinyLocationFix?, delivered: Bool) {
        lock.lock()
        if recorded { lock.unlock(); return }
        recorded = true
        lock.unlock()
        store?.append(ShinyLocationQueryRecord(query: query, outcome: outcome, fix: fix, at: Date(), delivered: delivered, platform: "ios"))
    }

    private func complete() {
        lock.lock()
        let completion = self.completion
        self.completion = nil
        lock.unlock()
        completion?()
    }

    private static func sharedStore() -> ShinyLocationPushStore? {
        guard let group = Bundle.main.object(forInfoDictionaryKey: "ShinyLocationPushAppGroup") as? String,
              let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: group) else {
            log.error("the extension has no app group container - check ShinyLocationPushAppGroup and the extension's entitlements")
            return nil
        }
        return ShinyLocationPushStore(directory: container.appendingPathComponent(ShinyLocationPushKeys.directory))
    }

    private static func accuracy(_ value: String) -> CLLocationAccuracy {
        switch value {
        case "nearestTenMeters": return kCLLocationAccuracyNearestTenMeters
        case "hundredMeters": return kCLLocationAccuracyHundredMeters
        case "kilometer": return kCLLocationAccuracyKilometer
        default: return kCLLocationAccuracyBest
        }
    }

    private static func fix(_ location: CLLocation) -> ShinyLocationFix {
        // CoreLocation marks an unknown value with a negative accuracy / speed / course
        let hasAltitude = location.verticalAccuracy >= 0
        return ShinyLocationFix(
            latitude: location.coordinate.latitude,
            longitude: location.coordinate.longitude,
            horizontalAccuracy: location.horizontalAccuracy,
            altitude: hasAltitude ? location.altitude : nil,
            verticalAccuracy: hasAltitude ? location.verticalAccuracy : nil,
            speed: location.speed >= 0 ? location.speed : nil,
            course: location.course >= 0 ? location.course : nil,
            timestamp: location.timestamp
        )
    }
}
