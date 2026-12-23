using System;
using System.Collections.Generic;

namespace Shiny.Locations;


/// <summary>
/// How precise a location the device should try for when it answers a query. Higher accuracy can take longer and
/// costs more power; a fix that is not ready within <see cref="LocationPushConfig.Timeout"/> is answered as a timeout.
/// </summary>
public enum LocationQueryAccuracy
{
    /// <summary>The best the hardware can do (iOS kCLLocationAccuracyBest, Android PRIORITY_HIGH_ACCURACY).</summary>
    Best,

    /// <summary>About ten meters (iOS kCLLocationAccuracyNearestTenMeters, Android PRIORITY_HIGH_ACCURACY).</summary>
    NearestTenMeters,

    /// <summary>About a hundred meters (iOS kCLLocationAccuracyHundredMeters, Android PRIORITY_BALANCED_POWER_ACCURACY).</summary>
    HundredMeters,

    /// <summary>About a kilometer (iOS kCLLocationAccuracyKilometer, Android PRIORITY_LOW_POWER).</summary>
    Kilometer
}


/// <summary>
/// Configuration for location query pushes. On iOS it is written to the app group when
/// <see cref="ILocationPushManager.Register"/> runs (and on every launch while registered), because the reply is made
/// by the Swift location push service extension, which cannot read anything else of the app's.
/// </summary>
public record LocationPushConfig
{
    /// <summary>How precise a location to request for each query. Default: <see cref="LocationQueryAccuracy.Best"/>.</summary>
    public LocationQueryAccuracy DesiredAccuracy { get; init; } = LocationQueryAccuracy.Best;

    /// <summary>
    /// How long to wait for a fix before answering <c>timeout</c>. Default 10 seconds. Keep it short: iOS gives the
    /// extension a limited time, and Android only lets a high-priority FCM message run for a few seconds more than this.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Where to send a reply when a push carries no <c>shinyLocationQueryReplyUri</c>. Normally null - the server puts a
    /// one-time signed reply URL in every push, so nothing secret has to live on the device.
    /// </summary>
    public Uri? DefaultReplyUri { get; init; }

    /// <summary>
    /// Static HTTP headers added to every reply (for a server that authenticates replies with a header instead of a
    /// signed URL). Can be changed later with <see cref="ILocationPushManager.UpdateReplyHeaders"/>.
    /// On iOS they are stored in the app group container so the extension can read them - that file is protected
    /// until first unlock, not encrypted with a keychain item, so prefer signed reply URLs.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ReplyHeaders { get; init; }

    /// <summary>How many answered queries <see cref="ILocationPushManager.GetRecentQueries"/> keeps. Default 50.</summary>
    public int RecentQueryLimit { get; init; } = 50;
}
