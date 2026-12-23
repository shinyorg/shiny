using System;
using System.Collections.Generic;

namespace Shiny.Locations;


/// <summary>Which platform answers a device's location queries - sent as the reply's <c>platform</c>.</summary>
public enum LocationPushPlatform
{
    /// <summary>iOS - native location push (<c>apns-push-type: location</c>) answered by a service extension.</summary>
    Ios,

    /// <summary>Android - a high-priority FCM data message answered by the app.</summary>
    Android,

    /// <summary>Windows (reserved - not supported yet).</summary>
    Windows,

    /// <summary>macOS (reserved - not supported yet).</summary>
    MacOS,

    /// <summary>Mac Catalyst (reserved - not supported yet).</summary>
    MacCatalyst
}


/// <summary>How reliably a device can answer a location query - tell your server so it knows what to expect.</summary>
public enum LocationPushCapabilities
{
    /// <summary>The OS wakes a dedicated extension for every query, even if the app was force-quit (iOS).</summary>
    Native,

    /// <summary>
    /// Emulated over a regular push: answered while the app can be woken by a high-priority data message (Android).
    /// The OS can delay or drop it (force-stopped app, FCM deprioritizing messages that show no notification).
    /// </summary>
    PushEmulated,

    /// <summary>Answered only while the app is running in the foreground.</summary>
    ForegroundOnly
}


/// <summary>The result of a location query, sent as the reply's <c>outcome</c>.</summary>
public enum LocationQueryOutcome
{
    /// <summary><c>ok</c> - a location was found and sent.</summary>
    Ok,

    /// <summary><c>denied</c> - location permission (Always / background) is missing, the app refused the query, or location push is unregistered.</summary>
    Denied,

    /// <summary><c>timeout</c> - no fix arrived within <see cref="LocationPushConfig.Timeout"/>.</summary>
    Timeout,

    /// <summary><c>unavailable</c> - location services are off or the device could not get a fix.</summary>
    Unavailable
}


/// <summary>What to send to your server so it can ask this device for its location.</summary>
/// <param name="Token">
/// iOS: the location push token from <c>CLLocationManager.startMonitoringLocationPushes</c> as a lowercase hex string -
/// a separate token from the regular push token; send it with <c>apns-push-type: location</c> to topic
/// <c>{bundleId}.location-query</c>. Android: the FCM token (Shiny.Push's native registration token).
/// </param>
/// <param name="Platform">The platform the token belongs to.</param>
/// <param name="Capabilities">How reliably this device can answer.</param>
public record LocationPushRegistration(
    string Token,
    LocationPushPlatform Platform,
    LocationPushCapabilities Capabilities
);


/// <summary>A location query that arrived in a push.</summary>
/// <param name="QueryId">The server's id for the query (<c>shinyLocationQueryId</c>), echoed in the reply.</param>
/// <param name="ReplyUri">Where the reply is POSTed (<c>shinyLocationQueryReplyUri</c>, or <see cref="LocationPushConfig.DefaultReplyUri"/>). Opaque - normally a one-time signed URL.</param>
/// <param name="Data">Every other top-level string value of the push (excluding <c>aps</c>).</param>
public record LocationQuery(
    string QueryId,
    Uri ReplyUri,
    IReadOnlyDictionary<string, string> Data
);


/// <summary>A location fix sent in a reply. Optional values are null when the device did not report them.</summary>
/// <param name="Latitude">Latitude in degrees.</param>
/// <param name="Longitude">Longitude in degrees.</param>
/// <param name="HorizontalAccuracy">Horizontal accuracy radius in meters.</param>
/// <param name="Timestamp">When the fix was taken.</param>
/// <param name="Altitude">Altitude in meters, when known.</param>
/// <param name="VerticalAccuracy">Vertical accuracy in meters, when known.</param>
/// <param name="Speed">Speed in meters per second, when known.</param>
/// <param name="Course">Course (direction of travel) in degrees from true north, when known.</param>
public record LocationFix(
    double Latitude,
    double Longitude,
    double HorizontalAccuracy,
    DateTimeOffset Timestamp,
    double? Altitude = null,
    double? VerticalAccuracy = null,
    double? Speed = null,
    double? Course = null
)
{
    /// <summary>The fix as a Shiny.Gps reading. Values the device did not report are -1 (0 for altitude).</summary>
    public GpsReading ToGpsReading() => new(
        new Position(this.Latitude, this.Longitude),
        this.HorizontalAccuracy,
        this.Timestamp,
        this.Course ?? -1,
        -1,
        this.Altitude ?? 0,
        this.Speed ?? -1,
        -1
    );
}


/// <summary>A query this device answered (or failed to answer).</summary>
/// <param name="Query">The query.</param>
/// <param name="Outcome">The outcome that was sent.</param>
/// <param name="Fix">The location that was sent; null unless <paramref name="Outcome"/> is <see cref="LocationQueryOutcome.Ok"/>.</param>
/// <param name="At">When the reply was made.</param>
/// <param name="Delivered">True when the reply endpoint answered with a 2xx status.</param>
public record LocationQueryRecord(
    LocationQuery Query,
    LocationQueryOutcome Outcome,
    LocationFix? Fix,
    DateTimeOffset At,
    bool Delivered
)
{
    /// <summary>The fix as a Shiny.Gps reading, or null when no location was sent.</summary>
    public GpsReading? Reading => this.Fix?.ToGpsReading();
}
