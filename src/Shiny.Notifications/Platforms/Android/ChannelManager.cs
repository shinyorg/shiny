using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Android.App;
using Android.Content;
using Android.Media;
using AndroidX.Core.Content;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores.Repositories;

namespace Shiny.Notifications;


public class ChannelManager : IChannelManager
{
    readonly IRepository repository;
    readonly AndroidPlatform platform;
    readonly ILogger logger;
    readonly Android.App.NotificationManager nativeManager;
    readonly object readyLock = new();
    bool ready;


    public ChannelManager(
        IRepository repository,
        ILogger<ChannelManager> logger,
        AndroidPlatform platform
    )
    {
        this.repository = repository;
        this.logger = logger;
        this.platform = platform;
        this.nativeManager = platform.GetSystemService<Android.App.NotificationManager>(Context.NotificationService);
    }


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
                this.logger.LogInformation("Default notification channel created");
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to create default channel");
            }
        }
    }


    /// <summary>
    /// The id of the Android channel behind a Shiny channel - they differ once <see cref="AndroidChannel.RecreateOnChange"/>
    /// has recreated it
    /// </summary>
    public static string GetNativeId(Channel channel)
        => channel is AndroidChannel { NativeIdentifier: { Length: > 0 } native } ? native : channel.Identifier;


    /// <summary>
    /// The id of the Android channel behind the Shiny channel <paramref name="channelId"/>
    /// </summary>
    public string GetNativeId(string channelId)
    {
        var channel = this.repository.Get<AndroidChannel>(channelId);
        return channel == null ? channelId : GetNativeId(channel);
    }


    /// <summary>
    /// The Shiny channel id of an Android channel id
    /// </summary>
    internal string GetShinyId(string nativeId)
    {
        var match = this.repository
            .GetAll<AndroidChannel>()
            .FirstOrDefault(x => GetNativeId(x) == nativeId);

        return match?.Identifier ?? nativeId;
    }


    public void Add(Channel channel)
    {
        this.EnsureReady();
        channel.AssertValid();
        var android = channel.TryToNative<AndroidChannel>();
        var existing = this.repository.Get<AndroidChannel>(android.Identifier);

        var hash = ComputeSettingsHash(android);
        var nativeId = existing == null ? android.Identifier : GetNativeId(existing);
        var native = this.BuildNativeChannel(nativeId, android);
        var recreate = false;
        if (android.RecreateOnChange && existing?.SettingsHash != null)
        {
            recreate = existing.SettingsHash != hash;
        }
        else if (android.RecreateOnChange && existing != null)
        {
            // stored before Shiny kept a settings hash - compare with what Android actually has
            var live = this.nativeManager.GetNotificationChannel(nativeId);
            recreate = live != null && HasDifferentFixedSettings(live, native);
        }

        if (recreate)
        {
            // Android ignores changes to these settings on an existing channel - a new channel id is the only way
            this.logger.LogInformation(
                "Notification channel {ChannelId} changed its sound/vibration/lights/importance - recreating the Android channel",
                android.Identifier
            );
            this.nativeManager.DeleteNotificationChannel(nativeId);
            nativeId = android.Identifier + "." + hash;
            native = this.BuildNativeChannel(nativeId, android);
        }

        this.nativeManager.CreateNotificationChannel(native);

        android.NativeIdentifier = nativeId == android.Identifier ? null : nativeId;
        // the hash of the channel Android actually has - an unchanged id keeps the settings it was first created with
        android.SettingsHash = nativeId == (existing == null ? null : GetNativeId(existing)) && existing?.SettingsHash != null
            ? existing.SettingsHash
            : hash;
        this.repository.Set(android);
    }


    /// <summary>
    /// True when the Android channel differs from the requested one in a setting Android fixes at creation
    /// </summary>
    static bool HasDifferentFixedSettings(NotificationChannel live, NotificationChannel requested)
    {
        if (live.Importance != requested.Importance)
            return true;

        if (live.Sound?.ToString() != requested.Sound?.ToString())
            return true;

        if ((live.AudioAttributes?.Usage ?? AudioUsageKind.Unknown) != (requested.AudioAttributes?.Usage ?? AudioUsageKind.Unknown))
            return true;

        if (live.ShouldVibrate() != requested.ShouldVibrate())
            return true;

        var livePattern = live.GetVibrationPattern() ?? [];
        var requestedPattern = requested.GetVibrationPattern() ?? [];
        if (requestedPattern.Length > 0 && !livePattern.SequenceEqual(requestedPattern))
            return true;

        if (live.ShouldShowLights() != requested.ShouldShowLights())
            return true;

        return requested.ShouldShowLights() && live.LightColor != requested.LightColor;
    }


    NotificationChannel BuildNativeChannel(string nativeId, AndroidChannel android)
    {
        var native = new NotificationChannel(
            nativeId,
            android.Description ?? android.Identifier,
            android.Importance switch
            {
                ChannelImportance.Critical => NotificationImportance.Max,
                ChannelImportance.High => NotificationImportance.High,
                ChannelImportance.Normal => NotificationImportance.Default,
                ChannelImportance.Low => NotificationImportance.Low,
                _ => throw new ArgumentException("Invalid channel importance type")
            }
        );
        var attrBuilder = new AudioAttributes.Builder();
        if (android.Importance == ChannelImportance.Critical)
        {
            attrBuilder.SetUsage(android.AudioUsage ?? AudioUsageKind.Alarm);
            attrBuilder.SetFlags(AudioFlags.AudibilityEnforced);

            native.SetBypassDnd(true);
        }
        else
        {
            attrBuilder.SetUsage(android.AudioUsage ?? AudioUsageKind.Notification);
        }

        switch (android.Sound)
        {
            case ChannelSound.High:
                native.SetSound(Android.Provider.Settings.System.DefaultAlarmAlertUri, attrBuilder.Build());
                break;

            case ChannelSound.Default:
                native.SetSound(Android.Provider.Settings.System.DefaultNotificationUri, attrBuilder.Build());
                break;

            case ChannelSound.Custom:
                var uri = this.GetSoundResourceUri(android.CustomSoundPath!);
                native.SetSound(uri, attrBuilder.Build());
                break;

            case ChannelSound.None:
                native.SetSound(null, null);
                break;
        }
        if (android.Description != null)
            native.Description = android.Description;

        if (android.AllowBubbles != null && OperatingSystem.IsAndroidVersionAtLeast(29))
            native.SetAllowBubbles(android.AllowBubbles.Value!);

        if (android.ShowBadge != null)
            native.SetShowBadge(android.ShowBadge.Value);

        if (android.EnableLights != null)
            native.EnableLights(android.EnableLights.Value);

        if (!android.LightColorResourceName.IsEmpty())
        {
            var colorId = this.platform.GetColorByName(android.LightColorResourceName!);
            if (colorId > 0)
            {
                native.LightColor = ContextCompat.GetColor(this.platform.AppContext, colorId);
                native.EnableLights(true);
            }
            else
            {
                this.logger.LogWarning("Light color resource {Color} of channel {ChannelId} not found", android.LightColorResourceName, android.Identifier);
            }
        }

        if (android.EnableVibration != null)
            native.EnableVibration(android.EnableVibration.Value);

        if (android.VibrationPattern is { Length: > 0 })
        {
            native.SetVibrationPattern(android.VibrationPattern);
            native.EnableVibration(true);
        }

        if (android.LockscreenVisibility != null)
            native.LockscreenVisibility = android.LockscreenVisibility.Value;

#if !MONOANDROID
        if (android.Blockable != null && OperatingSystem.IsAndroidVersionAtLeast(33))
            native.Blockable = android.Blockable.Value;
#endif

        if (android.BypassDnd != null)
            native.SetBypassDnd(android.BypassDnd.Value);

        if (!android.Group.IsEmpty())
        {
            // Android throws for a channel in a group it doesn't know
            var groupExists = this.nativeManager.NotificationChannelGroups?.Any(x => x.Id == android.Group) ?? false;
            if (!groupExists)
            {
                this.logger.LogWarning("Channel group {Group} of channel {ChannelId} does not exist - creating it, named after its id. Call AddChannelGroup first to name it", android.Group, android.Identifier);
                this.nativeManager.CreateNotificationChannelGroup(new NotificationChannelGroup(android.Group, android.Group));
            }
            native.Group = android.Group;
        }

        return native;
    }


    /// <summary>
    /// A stable hash of the settings Android fixes when a channel is created
    /// </summary>
    internal static string ComputeSettingsHash(AndroidChannel channel)
    {
        var sb = new StringBuilder();
        sb.Append(channel.Importance).Append('|');
        sb.Append(channel.Sound).Append('|');
        sb.Append(channel.CustomSoundPath).Append('|');
        sb.Append(channel.AudioUsage?.ToString()).Append('|');
        sb.Append(channel.EnableVibration?.ToString()).Append('|');
        sb.Append(channel.VibrationPattern == null ? String.Empty : String.Join(",", channel.VibrationPattern)).Append('|');
        sb.Append(channel.EnableLights?.ToString()).Append('|');
        sb.Append(channel.LightColorResourceName);

        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }


    public void Clear()
    {
        this.EnsureReady();
        var channels = this.GetAll();
        foreach (var channel in channels)
            this.nativeManager.DeleteNotificationChannel(GetNativeId(channel));

        this.repository.Clear<AndroidChannel>();
        this.Add(Channel.Default);
    }


    public Channel? Get(string channelId)
    {
        this.EnsureReady();
        return this.repository.Get<AndroidChannel>(channelId);
    }


    public IList<Channel> GetAll()
    {
        this.EnsureReady();
        return this.repository.GetAll<AndroidChannel>().OfType<Channel>().ToList();
    }


    public void Remove(string channelId)
    {
        this.EnsureReady();
        this.AssertChannelRemove(channelId);

        this.nativeManager.DeleteNotificationChannel(this.GetNativeId(channelId));
        this.repository.Remove<AndroidChannel>(channelId);
    }


    /// <summary>
    /// Creates (or renames) an Android channel group
    /// </summary>
    public void AddGroup(AndroidChannelGroup group)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(group.Name);

        var native = new NotificationChannelGroup(group.Id, group.Name);
        if (group.Description != null && OperatingSystem.IsAndroidVersionAtLeast(28))
            native.Description = group.Description;

        this.nativeManager.CreateNotificationChannelGroup(native);
    }


    /// <summary>
    /// Deletes an Android channel group - Android deletes its channels with it, so they leave Shiny's channels too
    /// </summary>
    public void RemoveGroup(string groupId)
    {
        this.EnsureReady();
        this.nativeManager.DeleteNotificationChannelGroup(groupId);

        var channels = this.repository
            .GetAll<AndroidChannel>()
            .Where(x => x.Group == groupId && x.Identifier != Channel.Default.Identifier)
            .ToList();

        foreach (var channel in channels)
            this.repository.Remove<AndroidChannel>(channel.Identifier);
    }


    /// <summary>
    /// The Android channel groups
    /// </summary>
    public IList<AndroidChannelGroup> GetGroups()
    {
        var groups = this.nativeManager.NotificationChannelGroups;
        if (groups == null)
            return [];

        return groups
            .Select(x => new AndroidChannelGroup(
                x.Id!,
                x.NameFormatted?.ToString() ?? x.Id!,
                OperatingSystem.IsAndroidVersionAtLeast(28) ? x.Description : null
            ))
            .ToList();
    }


    /// <summary>
    /// The Shiny ids of the channels the user turned off
    /// </summary>
    public IReadOnlyList<string> GetBlockedChannels()
    {
        this.EnsureReady();
        return this.repository
            .GetAll<AndroidChannel>()
            .Where(x => this.nativeManager.GetNotificationChannel(GetNativeId(x))?.Importance == NotificationImportance.None)
            .Select(x => x.Identifier)
            .ToList();
    }


    // Construct a raw resource path of the form
    // "android.resource://<PKG_NAME>/raw/<RES_NAME>", e.g.
    // "android.resource://com.shiny.sample/raw/notification"
    protected Android.Net.Uri GetSoundResourceUri(string soundResourceName)
    {
        // a real file: the system plays channel sounds itself and can't read the app's private files (and a file:// URI
        // leaving the app is rejected on Android 7+) - so the file is copied into Shiny's own folder and served read-only
        // through a content:// URI the system UI is granted
        if (File.Exists(soundResourceName))
            return this.GetSoundFileUri(soundResourceName);

        // Strip file extension and leading slash from resource name to allow users
        // to specify custom sounds like "notification.mp3" or "/raw/notification.mp3"
        soundResourceName = soundResourceName.TrimStart('/').Split('.').First();
        if (soundResourceName.StartsWith("raw/", StringComparison.OrdinalIgnoreCase))
            soundResourceName = soundResourceName.Substring(4);

        var resourceId = this.platform.GetRawResourceIdByName(soundResourceName);
        var resources = this.platform.AppContext.Resources!;

        return new Android.Net.Uri.Builder()
            .Scheme(ContentResolver.SchemeAndroidResource)!
            .Authority(resources.GetResourcePackageName(resourceId))!
            .AppendPath(resources.GetResourceTypeName(resourceId))!
            .AppendPath(resources.GetResourceEntryName(resourceId))!
            .Build()!;
    }


    Android.Net.Uri GetSoundFileUri(string path)
    {
        var context = this.platform.AppContext;
        var directory = ShinyNotificationSoundProvider.GetDirectory(context);
        Directory.CreateDirectory(directory);

        // the content hash in the name: a channel's sound is fixed at creation, so a changed file must be a new URI
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexString(SHA256.HashData(bytes), 0, 6).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(path) + "-" + hash + Path.GetExtension(path).ToLowerInvariant();
        var target = Path.Combine(directory, name);

        if (!File.Exists(target))
            File.WriteAllBytes(target, bytes);

        var uri = ShinyNotificationSoundProvider.GetUri(context, name);
        try
        {
            context.GrantUriPermission("com.android.systemui", uri, ActivityFlags.GrantReadUriPermission);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not grant the system UI read access to notification sound {Sound}", path);
        }
        return uri;
    }
}
