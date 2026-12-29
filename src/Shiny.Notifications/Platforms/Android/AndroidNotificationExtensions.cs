using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Android.Content.PM;

namespace Shiny.Notifications;


/// <summary>
/// Android-only notification features
/// </summary>
public static class AndroidNotificationExtensions
{
    static NotificationManager Android(this INotificationManager manager)
        => manager as NotificationManager
           ?? throw new InvalidOperationException("These Android extensions need Shiny's Android INotificationManager");


    /// <summary>
    /// Creates (or renames) a channel group - channels set <see cref="AndroidChannel.Group"/> to be listed under it in the
    /// system settings
    /// </summary>
    public static void AddChannelGroup(this INotificationManager manager, AndroidChannelGroup group)
        => manager.Android().AddChannelGroup(group);


    /// <summary>
    /// Deletes a channel group - Android deletes its channels with it, so they are removed from Shiny's channels too
    /// </summary>
    public static void RemoveChannelGroup(this INotificationManager manager, string groupId)
        => manager.Android().RemoveChannelGroup(groupId);


    /// <summary>
    /// The channel groups Android has for the app
    /// </summary>
    public static IList<AndroidChannelGroup> GetChannelGroups(this INotificationManager manager)
        => manager.Android().GetChannelGroups();


    /// <summary>
    /// Updates the progress bar (<see cref="AndroidNotification.Progress"/>) of a notification - re-posted quietly
    /// (only alerting once) when it is showing, or remembered for when a pending one fires. <paramref name="max"/> null
    /// keeps the notification's own Max (100 when it has none).
    /// </summary>
    public static Task UpdateProgress(this INotificationManager manager, int id, int current, int? max = null)
        => manager.Android().UpdateProgress(id, current, max);


    /// <summary>
    /// Starts a foreground service that shows <paramref name="notification"/> as its (ongoing) notification - the app
    /// keeps running in the background until <see cref="StopForeground"/>. Update it with <see cref="UpdateProgress"/>
    /// or by sending the same id again. On Android 10+ <paramref name="serviceType"/> must be declared on
    /// <c>com.shiny.notifications.ShinyNotificationForegroundService</c> in the app manifest, with its
    /// FOREGROUND_SERVICE_* permission (Shiny declares FOREGROUND_SERVICE itself). Throws InvalidOperationException
    /// before anything starts when a permission or the declared type is missing (Android 14+ also needs a non-zero
    /// type), and with Android's reason when it refuses (e.g. a start from the background on Android 12+). Android 15
    /// limits dataSync and mediaProcessing services to 6 hours a day - Shiny stops the service when Android times it out.
    /// </summary>
    public static Task StartForeground(this INotificationManager manager, AndroidNotification notification, ForegroundService serviceType)
        => manager.Android().StartForeground(notification, serviceType);


    /// <summary>
    /// Stops the foreground service <see cref="StartForeground"/> started - <paramref name="removeNotification"/> false
    /// leaves its notification on screen as an ordinary one
    /// </summary>
    public static void StopForeground(this INotificationManager manager, bool removeNotification = true)
        => manager.Android().StopForeground(removeNotification);
}
