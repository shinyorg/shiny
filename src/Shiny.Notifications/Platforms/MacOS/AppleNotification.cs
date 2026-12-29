using System.Text.Json.Serialization;
using UserNotifications;

namespace Shiny.Notifications;


public class AppleNotification : Notification
{
    public string? FilterCriteria { get; set; }
    public double RelevanceScore { get; set; }
    public string? TargetContentIdentifier { get; set; }

    /// <summary>
    /// Attachments added as they are. Not persisted - they are handed to the OS when the notification is sent, which
    /// moves their files. A repeat scheduled one occurrence at a time (a <see cref="IntervalTrigger"/> with
    /// <see cref="IntervalTrigger.EndAt"/>, an anchored interval, or a <see cref="IntervalTrigger.StartAt"/> still ahead)
    /// carries them on its first occurrence only; <see cref="Notification.ImageUri"/> / <see cref="Notification.ImageData"/>
    /// is shown on every occurrence.
    /// </summary>
    [JsonIgnore]
    public UNNotificationAttachment[]? Attachments { get; set; }

    /// <summary>
    /// The interruption level - overrides the one mapped from the channel's importance (Low = Passive, High =
    /// TimeSensitive, Critical = Critical, else Active). Use the <c>*2</c> members (<c>Active2</c>, <c>Passive2</c>,
    /// <c>TimeSensitive2</c>, <c>Critical2</c>); the others carry the wrong native values. TimeSensitive needs the time
    /// sensitive entitlement, Critical the critical alerts entitlement and <c>UNAuthorizationOptions.CriticalAlert</c>.
    /// </summary>
    public UNNotificationInterruptionLevel? InterruptionLevel { get; set; }

    /// <summary>
    /// The volume (0 - 1) of a critical alert's sound. Applies only when the notification is critical (its
    /// <see cref="InterruptionLevel"/> or its channel's importance) and critical alerts are authorized.
    /// </summary>
    public float? CriticalSoundVolume { get; set; }

    /// <summary>
    /// Hides the image attachment's thumbnail in the collapsed notification.
    /// </summary>
    public bool? HideThumbnail { get; set; }

    /// <summary>
    /// The part of the image used for the thumbnail, as a unit rectangle (0 - 1 on each axis).
    /// </summary>
    public AppleClipRect? ThumbnailClippingRect { get; set; }
}


/// <summary>
/// A rectangle in unit coordinates (0 - 1) - <see cref="AppleNotification.ThumbnailClippingRect"/>.
/// </summary>
public record AppleClipRect(double X, double Y, double Width, double Height);
