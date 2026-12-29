using System;
using System.Linq;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores.Repositories;
using Foundation;
using UserNotifications;

namespace Shiny.Notifications;


public class ChannelManager(IRepository repository, ILogger<ChannelManager> logger) : IChannelManager
{
    readonly object readyLock = new();
    bool ready;


    void EnsureReady()
    {
        if (this.ready)
            return;

        lock (this.readyLock)
        {
            if (this.ready)
                return;
            this.ready = true;
            try
            {
                this.Add(Channel.Default);
                logger.LogDebug("Channel manager initialized successfully");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create default channel");
            }
        }
    }


    public void Add(Channel channel)
    {
        this.EnsureReady();
        channel.AssertValid();
        var apple = channel.TryToNative<AppleChannel>();
        repository.Set(apple);
        this.RebuildNativeCategories();
    }


    public void Clear()
    {
        this.EnsureReady();
        repository.Clear<AppleChannel>();

        // there must always be a default
        this.Add(Channel.Default);
    }


    public Channel? Get(string channelId)
    {
        this.EnsureReady();
        return repository.Get<AppleChannel>(channelId);
    }


    public IList<Channel> GetAll()
    {
        this.EnsureReady();
        return repository.GetAll<AppleChannel>().OfType<Channel>().ToList();
    }


    public void Remove(string channelId)
    {
        this.EnsureReady();
        this.AssertChannelRemove(channelId);

        repository.Remove<AppleChannel>(channelId);
        this.RebuildNativeCategories();
    }


    protected void RebuildNativeCategories()
    {
        var list = repository.GetAll<AppleChannel>();
        var categories = new List<UNNotificationCategory>();

        foreach (var channel in list)
        {
            var actions = new List<UNNotificationAction>();
            foreach (var action in channel.Actions)
            {
                var nativeAction = this.CreateAction(action);
                actions.Add(nativeAction);
            }

            var native = UNNotificationCategory.FromIdentifier(
                channel.Identifier,
                actions.ToArray(),
                channel.IntentIdentifiers ?? new[] { String.Empty },
                // the dismiss action routes a swipe-away to INotificationDelegate.OnDismissed
                channel.CategoryOptions | UNNotificationCategoryOptions.CustomDismissAction
            );
            categories.Add(native);
        }
        var set = new NSSet<UNNotificationCategory>(categories.ToArray());
        UNUserNotificationCenter.Current.SetNotificationCategories(set);
    }


    protected virtual UNNotificationAction CreateAction(ChannelAction action)
    {
        var unlock = action.RequiresUnlock
            ? UNNotificationActionOptions.AuthenticationRequired
            : UNNotificationActionOptions.None;

        var options = action.ActionType switch
        {
            ChannelActionType.Destructive => UNNotificationActionOptions.Destructive | unlock,
            ChannelActionType.OpenApp => UNNotificationActionOptions.Foreground | unlock,
            ChannelActionType.TextReply => unlock,
            ChannelActionType.None => unlock,
            _ => throw new InvalidOperationException("Invalid action type")
        };
        // action icons are macOS 12
        if (!OperatingSystem.IsMacOSVersionAtLeast(12))
        {
            return action.ActionType == ChannelActionType.TextReply
                ? UNTextInputNotificationAction.FromIdentifier(
                    action.Identifier,
                    action.Title,
                    options,
                    action.TextInputButtonTitle ?? action.Title,
                    action.TextInputPlaceholder ?? String.Empty
                )
                : UNNotificationAction.FromIdentifier(action.Identifier, action.Title, options);
        }
        var icon = this.CreateIcon(action);

        if (action.ActionType == ChannelActionType.TextReply)
        {
            return UNTextInputNotificationAction.FromIdentifier(
                action.Identifier,
                action.Title,
                options,
                icon,
                action.TextInputButtonTitle ?? action.Title,
                action.TextInputPlaceholder ?? String.Empty
            );
        }
        return UNNotificationAction.FromIdentifier(action.Identifier, action.Title, options, icon);
    }


    /// <summary>
    /// <see cref="ChannelAction.Icon"/> as an SF Symbol, or "asset:&lt;name&gt;" as a template image from the asset catalog.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("macos12.0")]
    protected virtual UNNotificationActionIcon? CreateIcon(ChannelAction action)
    {
        if (action.Icon.IsEmpty())
            return null;

        const string assetPrefix = "asset:";
        if (action.Icon!.StartsWith(assetPrefix, StringComparison.OrdinalIgnoreCase))
            return UNNotificationActionIcon.CreateFromTemplate(action.Icon.Substring(assetPrefix.Length));

        return UNNotificationActionIcon.CreateFromSystem(action.Icon);
    }
}
