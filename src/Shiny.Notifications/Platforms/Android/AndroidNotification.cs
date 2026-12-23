using System;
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
    public Type? LaunchActivityType { get; set; }

    /// <summary>
    /// The intent flags of the activity a tap opens. Null uses <see cref="AndroidConfiguration.LaunchActivityFlags"/>
    /// (default <c>NewTask | ClearTask</c>).
    /// </summary>
    public ActivityFlags? LaunchActivityFlags { get; set; }
    public string? Ticker { get; set; }
}