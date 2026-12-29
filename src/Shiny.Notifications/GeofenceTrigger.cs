using System;
using Shiny.Locations;

namespace Shiny.Notifications;


/// <summary>
/// A geofence-based trigger that fires a notification when the device enters and/or exits the configured region.
/// </summary>
public class GeofenceTrigger
{
    /// <summary>
    /// When true the notification fires every time the region is entered; when false it fires once and is removed.
    /// </summary>
    public bool Repeat { get; set; }

    /// <summary>
    /// The geographic center of the geofence region.
    /// </summary>
    public Position? Center { get; set; }

    /// <summary>
    /// The radius around <see cref="Center"/> that defines the geofence region.
    /// </summary>
    public Distance? Radius { get; set; }

    /// <summary>
    /// Fires when the device enters the region. Defaults to true.
    /// </summary>
    public bool NotifyOnEntry { get; set; } = true;

    /// <summary>
    /// Fires when the device leaves the region. Defaults to false.
    /// </summary>
    public bool NotifyOnExit { get; set; }

    /// <summary>
    /// The trigger is removed after this time. Android stops monitoring the region; iOS has no expiring location trigger,
    /// so it is removed the next time the app is active and may still fire until then.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; set; }


    /// <summary>
    /// True once <see cref="ExpiresAt"/> has passed
    /// </summary>
    public bool IsExpired(DateTimeOffset now) => this.ExpiresAt != null && this.ExpiresAt <= now;


    /// <summary>
    /// Throws if <see cref="Center"/> or <see cref="Radius"/> is not set.
    /// </summary>
    public void AssertValid()
    {
        if (this.Radius == null)
            throw new InvalidOperationException("Radius is not set");

        if (this.Center == null)
            throw new InvalidOperationException("Center is not set");

        if (!this.NotifyOnEntry && !this.NotifyOnExit)
            throw new InvalidOperationException("NotifyOnEntry and/or NotifyOnExit must be set");

        if (this.ExpiresAt != null && this.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("ExpiresAt must be in the future");
    }
}
