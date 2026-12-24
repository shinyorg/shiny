using System;
using System.Globalization;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// The wire contract shared with the server (Shiny.Extensions.Push) and the Swift extension
/// (buildTransitive/swift/ShinyLocationPushCore.swift). Change all three together.
/// </summary>
static class LocationPushWire
{
    /// <summary>Push key holding the query id - its presence is what marks a push as a location query.</summary>
    public const string QueryIdKey = "shinyLocationQueryId";

    /// <summary>Push key holding the (opaque, normally signed) reply URL.</summary>
    public const string ReplyUriKey = "shinyLocationQueryReplyUri";

    /// <summary>The APNs dictionary - never part of <see cref="LocationQuery.Data"/>.</summary>
    public const string ApsKey = "aps";

    /// <summary>Folder in the app group container (iOS) / app files (Android) holding config.json and the record queue.</summary>
    public const string DirectoryName = "ShinyLocationPush";

    /// <summary>The configuration file the app writes for the iOS extension.</summary>
    public const string ConfigFileName = "config.json";

    /// <summary>
    /// The file both the app and the iOS extension hold an exclusive <c>flock</c> on while they touch the record
    /// queue - the extension while it appends, the app while it drains.
    /// </summary>
    public const string QueueLockFileName = "queue.lock";


    public static string ToWire(this LocationQueryOutcome outcome) => outcome switch
    {
        LocationQueryOutcome.Ok => "ok",
        LocationQueryOutcome.Denied => "denied",
        LocationQueryOutcome.Timeout => "timeout",
        LocationQueryOutcome.Unavailable => "unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };


    public static LocationQueryOutcome? ParseOutcome(string? value) => value switch
    {
        "ok" => LocationQueryOutcome.Ok,
        "denied" => LocationQueryOutcome.Denied,
        "timeout" => LocationQueryOutcome.Timeout,
        "unavailable" => LocationQueryOutcome.Unavailable,
        _ => null
    };


    public static string ToWire(this LocationPushPlatform platform) => platform switch
    {
        LocationPushPlatform.Ios => "ios",
        LocationPushPlatform.Android => "android",
        LocationPushPlatform.Windows => "windows",
        LocationPushPlatform.MacOS => "macos",
        LocationPushPlatform.MacCatalyst => "maccatalyst",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };


    public static string ToWire(this LocationQueryAccuracy accuracy) => accuracy switch
    {
        LocationQueryAccuracy.Best => "best",
        LocationQueryAccuracy.NearestTenMeters => "nearestTenMeters",
        LocationQueryAccuracy.HundredMeters => "hundredMeters",
        LocationQueryAccuracy.Kilometer => "kilometer",
        _ => throw new ArgumentOutOfRangeException(nameof(accuracy))
    };


    /// <summary>ISO-8601 in UTC with milliseconds and a Z suffix - the same as Swift's ISO8601DateFormatter with fractional seconds.</summary>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);


    public static DateTimeOffset? ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result)
            ? result
            : null;


    /// <summary>
    /// Outcome for a query that was allowed to run: a fix wins, otherwise a timeout, otherwise unavailable.
    /// Permission and refusal are decided before a fix is attempted (both are <see cref="LocationQueryOutcome.Denied"/>).
    /// </summary>
    public static LocationQueryOutcome Resolve(bool permitted, LocationFix? fix, bool timedOut)
    {
        if (!permitted)
            return LocationQueryOutcome.Denied;

        if (fix != null)
            return LocationQueryOutcome.Ok;

        return timedOut ? LocationQueryOutcome.Timeout : LocationQueryOutcome.Unavailable;
    }
}
