using System;
using System.Text.Json.Serialization;
using Android.Content;
using AndroidX.Core.App;

namespace Shiny.Notifications;


public class AndroidNotification : Notification
{
    public bool AutoCancel { get; set; } = true;
    public bool OnGoing { get; set; }

    [Obsolete("Misspelling of Ticker, which is the property applied to the notification - this now forwards to it")]
    public string? Ticket
    {
        get => this.Ticker;
        set => this.Ticker = value;
    }

    public string? Category { get; set; }
    public string? SmallIconResourceName { get; set; }
    public string? LargeIconResourceName { get; set; }
    public string? ColorResourceName { get; set; }
    public bool UseBigTextStyle { get; set; }
    /// <summary>
    /// The activity a tap opens. Null uses <see cref="AndroidConfiguration.LaunchActivityType"/>, and when that is null
    /// too, the package's launcher activity.
    /// </summary>
    /// <remarks>
    /// A <see cref="Type"/> can't be persisted, so a scheduled, repeating or geofence notification stores the activity's
    /// Java class name instead and opens it by that name when it fires.
    /// </remarks>
    [JsonIgnore]
    public Type? LaunchActivityType
    {
        get;
        set
        {
            field = value;
            this.LaunchActivityClassName = value == null ? null : Java.Lang.Class.FromType(value).Name;
        }
    }

    /// <summary>
    /// The Java class name of <see cref="LaunchActivityType"/> - what is persisted with a stored notification.
    /// </summary>
    [JsonInclude]
    internal string? LaunchActivityClassName { get; set; }

    /// <summary>
    /// The intent flags of the activity a tap opens. Null uses <see cref="AndroidConfiguration.LaunchActivityFlags"/>
    /// (default <c>NewTask | ClearTask</c>).
    /// </summary>
    public ActivityFlags? LaunchActivityFlags { get; set; }
    public string? Ticker { get; set; }
}