using System.Text.Json.Serialization;
using Android.App;

namespace Shiny.Notifications;


public class AndroidChannel : Channel
{
#if !MONOANDROID
    public bool? Blockable { get; set; }
#endif
    public bool? AllowBubbles { get; set; }
    public bool? ShowBadge { get; set; }
    public bool? EnableLights { get; set; }
    public bool? EnableVibration { get; set; }
    public bool? BypassDnd { get; set; }
    public NotificationVisibility? LockscreenVisibility { get; set; }

    /// <summary>
    /// The vibration pattern (off/on durations in milliseconds, starting with a delay) - also turns vibration on.
    /// </summary>
    public long[]? VibrationPattern { get; set; }

    /// <summary>
    /// A color resource name for the notification light - also turns the light on.
    /// </summary>
    public string? LightColorResourceName { get; set; }

    /// <summary>
    /// The audio usage the channel's sound plays as. Null: Alarm for a critical channel, otherwise Notification.
    /// </summary>
    public Android.Media.AudioUsageKind? AudioUsage { get; set; }

    /// <summary>
    /// The channel group (<c>AddChannelGroup</c>) the channel is listed under in the system settings.
    /// </summary>
    public string? Group { get; set; }

    /// <summary>
    /// Android fixes a channel's sound, vibration, lights, importance and audio usage when it is first created - later
    /// changes are ignored. With this set, adding the channel again with different values deletes the Android channel
    /// and creates a new one (<c>&lt;Identifier&gt;.&lt;hash&gt;</c>), so the change takes effect. The user's own
    /// settings for the old channel are lost, and Android's settings screen shows a deleted-channel count.
    /// </summary>
    public bool RecreateOnChange { get; set; }

    /// <summary>
    /// The id of the Android channel - <see cref="Channel.Identifier"/> unless <see cref="RecreateOnChange"/> recreated it
    /// </summary>
    [JsonInclude]
    internal string? NativeIdentifier { get; set; }

    /// <summary>
    /// The hash of the settings Android fixes at creation, from when the Android channel was created
    /// </summary>
    [JsonInclude]
    internal string? SettingsHash { get; set; }
}


/// <summary>
/// An Android notification channel group - channels set <see cref="AndroidChannel.Group"/> to be listed under it.
/// </summary>
/// <param name="Id">The group id.</param>
/// <param name="Name">The name the system settings show.</param>
/// <param name="Description">The description (Android 9+).</param>
public record AndroidChannelGroup(string Id, string Name, string? Description = null);
