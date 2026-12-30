using Shiny.Locations;
using Shiny.Notifications;

namespace Shiny.DeviceTests.Tests;


/// <summary>
/// The notification features added in 7.5 (delivered list, cancel scopes, OnPresenting / OnReceived, expiry, repeats
/// Apple can't express natively, interruption levels, Android content and channel options, foreground service), checked
/// against what the OS actually holds (<see cref="NativeNotifications"/>). The pure decisions behind them are unit
/// tested in tests/Shiny.Notifications.Tests (PlatformRuleTests). Not covered here: anything a person has to tap or
/// swipe (OnEntry from a tap, OnDismissed, LaunchResponse), OpenSettings, and exact alarm timing.
/// </summary>
public class NotificationFeatureTests(INotificationManager notifications, EventHub events) : DeviceTestSuite
{
    public override string Name => "NotificationFeatures";

    readonly List<string> channels = [];
    readonly List<string> groups = [];


    public override async Task SetupAsync(TestContext context)
    {
        var access = await notifications.RequestAccess().ConfigureAwait(false);
        if (access != AccessState.Available)
            throw new SkipException($"Notification permission is {access}");

        await notifications.Cancel(CancelScope.All).ConfigureAwait(false);
    }


    public override async Task TeardownAsync(TestContext context)
    {
        await notifications.Cancel(CancelScope.All).ConfigureAwait(false);
        foreach (var id in this.channels.Where(x => notifications.GetChannel(x) != null))
            notifications.RemoveChannel(id);
        this.channels.Clear();
        TestNotificationDelegate.HideIds.Clear();
#if ANDROID
        foreach (var group in this.groups)
            notifications.RemoveChannelGroup(group);
        this.groups.Clear();
#endif
    }


    protected override void Define()
    {
        // -------- every platform --------

        this.Test("Delivered_ReturnsTheSentNotification", async ctx =>
        {
            var id = NewId();
            await notifications.Send(new Notification
            {
                Id = id,
                Title = "Delivered list",
                Message = "Body",
                Subtitle = "Subtitle"
            }).ConfigureAwait(false);

            await DeliveredNotifications.WaitForDeliveryAsync(ctx, id, TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            var delivered = await notifications.GetDeliveredNotifications().ConfigureAwait(false);
            var match = Assert.Single(delivered, x => x.Notification.Id == id);
            Assert.Equal("Delivered list", match.Notification.Title);
            Assert.Equal("Body", match.Notification.Message);
            Assert.Equal("Subtitle", match.Notification.Subtitle);
            Assert.InRange(match.DeliveredAt, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        });

        this.Test("Cancel_PendingOnly_KeepsTheDisplayed", async ctx =>
        {
            var id = NewId();
            await notifications.Send(new Notification { Id = id, Title = "Cancel scope", Message = "Shown" }).ConfigureAwait(false);
            await DeliveredNotifications.WaitForDeliveryAsync(ctx, id, TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            await notifications.Cancel(id, CancelScope.Pending).ConfigureAwait(false);
            await Task.Delay(1000).ConfigureAwait(false);
            Assert.True(await DeliveredNotifications.IsDeliveredAsync(id).ConfigureAwait(false), "Cancel(id, Pending) removed the displayed notification");

            await notifications.Cancel(id, CancelScope.DisplayedOnly).ConfigureAwait(false);
            await DeliveredNotifications.WaitForRemovalAsync(ctx, id, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        });

        // a repeat that has fired once is both displayed and pending
        this.Test("Cancel_DisplayedOnly_KeepsTheSchedule", async ctx =>
        {
            var id = NewId();
            var start = DateTimeOffset.Now.AddSeconds(3);
            await notifications.Send(new Notification
            {
                Id = id,
                Title = "Cancel scope",
                Message = "Repeating",
                RepeatInterval = new IntervalTrigger
                {
                    Interval = TimeSpan.FromMinutes(1),
                    StartAt = start,
                    EndAt = start.AddMinutes(30)
                }
            }).ConfigureAwait(false);

            await DeliveredNotifications.WaitForDeliveryAsync(ctx, id, TimeSpan.FromSeconds(75)).ConfigureAwait(false);
            Assert.Contains(await notifications.GetPendingNotifications().ConfigureAwait(false), x => x.Id == id);

            await notifications.Cancel(id, CancelScope.DisplayedOnly).ConfigureAwait(false);
            await DeliveredNotifications.WaitForRemovalAsync(ctx, id, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.Contains(await notifications.GetPendingNotifications().ConfigureAwait(false), x => x.Id == id);

            await notifications.Cancel(id, CancelScope.Pending).ConfigureAwait(false);
            Assert.DoesNotContain(await notifications.GetPendingNotifications().ConfigureAwait(false), x => x.Id == id);
        }, TimeSpan.FromSeconds(110));

        this.Test("OnPresenting_And_OnReceived_FireInTheForeground", async ctx =>
        {
            var id = NewId();
            await notifications.Send(new Notification { Id = id, Title = "Delegates", Message = "Foreground" }).ConfigureAwait(false);

            var presenting = await events
                .WaitAsync<PresentingCall>(TestNotificationDelegate.PresentingTopic, TimeSpan.FromSeconds(15), ctx.CancellationToken, x => x.Notification.Id == id)
                .ConfigureAwait(false);
            ctx.Log($"Proposed: {presenting.Proposed}");
            Assert.True(presenting.Proposed.HasFlag(NotificationPresentation.Banner), $"Proposed {presenting.Proposed}");

            await events
                .WaitAsync<Notification>(TestNotificationDelegate.ReceivedTopic, TimeSpan.FromSeconds(15), ctx.CancellationToken, x => x.Id == id)
                .ConfigureAwait(false);
        });

        this.Test("OnPresenting_Silent_ProposesListAndBadge", async ctx =>
        {
            var id = NewId();
            await notifications.Send(new Notification { Id = id, Title = "Silent", Message = "Quiet", Silent = true }).ConfigureAwait(false);

            var presenting = await events
                .WaitAsync<PresentingCall>(TestNotificationDelegate.PresentingTopic, TimeSpan.FromSeconds(15), ctx.CancellationToken, x => x.Notification.Id == id)
                .ConfigureAwait(false);
            Assert.Equal(NotificationPresentation.List | NotificationPresentation.Badge, presenting.Proposed);
        });

        this.Test("OnPresenting_Hidden_IsNotDisplayed", async ctx =>
        {
            var id = NewId();
            TestNotificationDelegate.HideIds[id] = 0;
            await notifications.Send(new Notification { Id = id, Title = "Hidden", Message = "Never shown" }).ConfigureAwait(false);

            // OnReceived still runs for a hidden notification
            await events
                .WaitAsync<Notification>(TestNotificationDelegate.ReceivedTopic, TimeSpan.FromSeconds(15), ctx.CancellationToken, x => x.Id == id)
                .ConfigureAwait(false);

            await Task.Delay(2000).ConfigureAwait(false);
            Assert.False(await DeliveredNotifications.IsDeliveredAsync(id).ConfigureAwait(false), "OnPresenting returned Hidden, but the notification was displayed");
        });

        this.Test("ExpiresAfter_RemovesTheDisplayed", async ctx =>
        {
            var id = NewId();
            await notifications.Send(new Notification
            {
                Id = id,
                Title = "Expiring",
                Message = "Gone in 3s",
                ExpiresAfter = TimeSpan.FromSeconds(3)
            }).ConfigureAwait(false);

            await DeliveredNotifications.WaitForDeliveryAsync(ctx, id, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            await DeliveredNotifications.WaitForRemovalAsync(ctx, id, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }, TimeSpan.FromSeconds(45));

        this.Test("GetAccessStatus_ReportsAccess", async ctx =>
        {
            var status = await notifications.GetAccessStatus().ConfigureAwait(false);
            ctx.Log(status.ToString());
            Assert.Equal(AccessState.Available, status.State);

            if (ctx.IsApple)
            {
                // the suites run with provisional authorization
                Assert.True(status.Provisional, "the device tests authorize provisionally");
                Assert.NotNull(status.Alert);
                Assert.Null(status.ExactAlarms);
            }
            else if (ctx.IsAndroid)
            {
                Assert.NotNull(status.ExactAlarms);
                Assert.NotNull(status.BlockedChannels);
                Assert.Null(status.Provisional);
            }
        });

        this.Test("Repeat_MonthlyAndYearly_RoundTrip", async ctx =>
        {
            var monthly = NewId();
            var yearly = NewId();
            await notifications.Send(new Notification
            {
                Id = monthly,
                Title = "Monthly",
                Message = "15th",
                RepeatInterval = new IntervalTrigger { DayOfMonth = 15, TimeOfDay = new TimeSpan(9, 30, 0) }
            }).ConfigureAwait(false);
            await notifications.Send(new Notification
            {
                Id = yearly,
                Title = "Yearly",
                Message = "March 10",
                RepeatInterval = new IntervalTrigger { Month = 3, DayOfMonth = 10, TimeOfDay = new TimeSpan(8, 0, 0) }
            }).ConfigureAwait(false);

            var pending = await notifications.GetPendingNotifications().ConfigureAwait(false);
            var m = Assert.Single(pending, x => x.Id == monthly);
            Assert.Equal(15, m.RepeatInterval?.DayOfMonth);
            Assert.Null(m.RepeatInterval?.Month);
            Assert.Equal(new TimeSpan(9, 30, 0), m.RepeatInterval?.TimeOfDay);

            var y = Assert.Single(pending, x => x.Id == yearly);
            Assert.Equal(3, y.RepeatInterval?.Month);
            Assert.Equal(10, y.RepeatInterval?.DayOfMonth);

#if IOS || MACCATALYST
            // open-ended calendar repeats are native repeating calendar triggers - no expansion
            var nm = Assert.Single(await NativeNotifications.GetPendingForAsync(monthly).ConfigureAwait(false));
            Assert.Equal(monthly.ToString(), nm.Identifier);
            Assert.NotNull(nm.Calendar);
            Assert.True(nm.Calendar.Repeats);
            Assert.Equal(15, nm.Calendar.Day);
            Assert.Null(nm.Calendar.Month);
            Assert.Equal(9, nm.Calendar.Hour);
            Assert.Equal(30, nm.Calendar.Minute);
            Assert.Null(nm.Calendar.Year);

            var ny = Assert.Single(await NativeNotifications.GetPendingForAsync(yearly).ConfigureAwait(false));
            Assert.NotNull(ny.Calendar);
            Assert.True(ny.Calendar.Repeats);
            Assert.Equal(3, ny.Calendar.Month);
            Assert.Equal(10, ny.Calendar.Day);
            Assert.Equal(8, ny.Calendar.Hour);
#endif
        });

        // -------- Apple --------

        this.Test("Apple_InterruptionLevel_FollowsChannelImportance", async ctx =>
        {
            ctx.RequirePlatform("ios", "maccatalyst");
#if IOS || MACCATALYST
            // Apple's raw values: passive 0, active 1, time-sensitive 2, critical 3. 7.4.0 delivered Critical as Active
            var expected = new (ChannelImportance Importance, long Level)[]
            {
                (ChannelImportance.Low, 0),
                (ChannelImportance.Normal, 1),
                (ChannelImportance.High, 2),
                (ChannelImportance.Critical, 3)
            };
            foreach (var (importance, level) in expected)
            {
                var channelId = this.AddChannel(new Channel { Identifier = "dt-importance-" + importance.ToString().ToLowerInvariant(), Importance = importance });
                var id = NewId();
                await notifications.Send(new Notification
                {
                    Id = id,
                    Channel = channelId,
                    Title = importance.ToString(),
                    Message = "Interruption level",
                    ScheduleDate = DateTimeOffset.Now.AddHours(1)
                }).ConfigureAwait(false);

                var native = Assert.Single(await NativeNotifications.GetPendingForAsync(id).ConfigureAwait(false));
                ctx.Log($"{importance} -> {native.InterruptionLevel}");
                Assert.Equal(level, native.InterruptionLevel);
            }

            // an explicit level wins over the channel
            var overrideId = NewId();
            await notifications.Send(new AppleNotification
            {
                Id = overrideId,
                Title = "Override",
                Message = "Time sensitive",
                ScheduleDate = DateTimeOffset.Now.AddHours(1),
                InterruptionLevel = UserNotifications.UNNotificationInterruptionLevel.TimeSensitive2
            }).ConfigureAwait(false);
            Assert.Equal(2, Assert.Single(await NativeNotifications.GetPendingForAsync(overrideId).ConfigureAwait(false)).InterruptionLevel);

            // no banner (Silent) goes quietly to the list
            var silentId = NewId();
            var critical = this.AddChannel(new Channel { Identifier = "dt-importance-critical", Importance = ChannelImportance.Critical });
            await notifications.Send(new Notification
            {
                Id = silentId,
                Channel = critical,
                Title = "Silent critical",
                Message = "Passive",
                Silent = true,
                ScheduleDate = DateTimeOffset.Now.AddHours(1)
            }).ConfigureAwait(false);
            Assert.Equal(0, Assert.Single(await NativeNotifications.GetPendingForAsync(silentId).ConfigureAwait(false)).InterruptionLevel);
#endif
        });

        this.Test("Apple_EndAt_SchedulesEachOccurrence", async ctx =>
        {
            ctx.RequirePlatform("ios", "maccatalyst");
#if IOS || MACCATALYST
            var id = NewId();
            var start = DateTimeOffset.UtcNow.AddHours(1);
            await notifications.Send(new Notification
            {
                Id = id,
                Title = "Ends",
                Message = "4 occurrences",
                RepeatInterval = new IntervalTrigger
                {
                    Interval = TimeSpan.FromHours(1),
                    StartAt = start,
                    EndAt = start.AddHours(3.5)
                }
            }).ConfigureAwait(false);

            var native = await NativeNotifications.GetPendingForAsync(id).ConfigureAwait(false);
            ctx.Log(String.Join(", ", native.Select(x => x.Identifier)));
            Assert.Equal(4, native.Count);
            Assert.All(native, x =>
            {
                Assert.Contains('#', x.Identifier);
                Assert.NotNull(x.Calendar);
                Assert.False(x.Calendar.Repeats);
                Assert.NotNull(x.Calendar.Year);
            });

            // Shiny shows them as the one notification they belong to
            Assert.Single(await notifications.GetPendingNotifications().ConfigureAwait(false), x => x.Id == id);

            await notifications.Cancel(id, CancelScope.Pending).ConfigureAwait(false);
            Assert.Empty(await NativeNotifications.GetPendingForAsync(id).ConfigureAwait(false));
#endif
        });

        this.Test("Apple_AnchoredInterval_ExpandsToMaxOccurrences", async ctx =>
        {
            ctx.RequirePlatform("ios", "maccatalyst");
#if IOS || MACCATALYST
            var id = NewId();
            await notifications.Send(new Notification
            {
                Id = id,
                Title = "Anchored",
                Message = "Hourly",
                RepeatInterval = new IntervalTrigger { Interval = TimeSpan.FromHours(1), StartAt = DateTimeOffset.UtcNow.AddHours(1) }
            }).ConfigureAwait(false);

            // IosConfiguration.MaxExpandedOccurrences defaults to 16
            var native = await NativeNotifications.GetPendingForAsync(id).ConfigureAwait(false);
            Assert.Equal(16, native.Count);
            Assert.Equal(16, native.Select(x => x.Identifier).Distinct().Count());
#endif
        });

        this.Test("iOS_Geofence_ExitOnly", async ctx =>
        {
            ctx.RequirePlatform("ios");
#if IOS && !MACCATALYST
            var access = await notifications.GetCurrentAccess(AccessRequestFlags.LocationAware).ConfigureAwait(false);
            ctx.SkipUnless(access == AccessState.Available, $"Location-aware notification access is {access}");

            var id = NewId();
            var expires = DateTimeOffset.UtcNow.AddDays(1);
            await notifications.Send(new Notification
            {
                Id = id,
                Title = "Leaving",
                Message = "Exit only",
                Geofence = new GeofenceTrigger
                {
                    Center = new Position(43.6532, -79.3832),
                    Radius = Distance.FromMeters(200),
                    NotifyOnEntry = false,
                    NotifyOnExit = true,
                    ExpiresAt = expires
                }
            }).ConfigureAwait(false);

            var native = Assert.Single(await NativeNotifications.GetPendingForAsync(id).ConfigureAwait(false));
            Assert.NotNull(native.Region);
            Assert.False(native.Region.NotifyOnEntry);
            Assert.True(native.Region.NotifyOnExit);

            var pending = Assert.Single(await notifications.GetPendingNotifications().ConfigureAwait(false), x => x.Id == id);
            Assert.False(pending.Geofence?.NotifyOnEntry);
            Assert.True(pending.Geofence?.NotifyOnExit);
            Assert.NotNull(pending.Geofence?.ExpiresAt);
            Assert.Equal(expires.ToUnixTimeSeconds(), pending.Geofence!.ExpiresAt!.Value.ToUnixTimeSeconds());
#endif
        });

        // -------- Android --------

        this.Test("Android_Progress_AndUpdateProgress", async ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            var id = NewId();
            await notifications.Send(new AndroidNotification
            {
                Id = id,
                Title = "Progress",
                Message = "Uploading",
                Progress = new AndroidProgress(100, 30)
            }).ConfigureAwait(false);

            var first = await NativeNotifications.WaitForActiveAsync(ctx, id).ConfigureAwait(false);
            Assert.Equal(30, first.Progress);
            Assert.Equal(100, first.ProgressMax);
            Assert.False(first.ProgressIndeterminate);

            await notifications.UpdateProgress(id, 60).ConfigureAwait(false);
            await NativeNotifications.WaitForActiveAsync(ctx, id, x => x.Progress == 60).ConfigureAwait(false);

            await notifications.UpdateProgress(id, 10, 20).ConfigureAwait(false);
            var last = await NativeNotifications.WaitForActiveAsync(ctx, id, x => x.ProgressMax == 20).ConfigureAwait(false);
            Assert.Equal(10, last.Progress);
#endif
        });

        this.Test("Android_ContentOptions", async ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            var id = NewId();
            await notifications.Send(new AndroidNotification
            {
                Id = id,
                Title = "Options",
                Message = "Inbox",
                InboxLines = ["first line", "second line"],
                UsesChronometer = true,
                ChronometerCountDown = true,
                When = DateTimeOffset.Now.AddMinutes(5),
                Visibility = Android.App.NotificationVisibility.Secret,
                Tag = "dt-tag",
                OnlyAlertOnce = true
            }).ConfigureAwait(false);

            var active = await NativeNotifications.WaitForActiveAsync(ctx, id).ConfigureAwait(false);
            ctx.Log(active.ToString());
            Assert.Equal(new[] { "first line", "second line" }, active.TextLines);
            Assert.True(active.ShowsChronometer);
            Assert.True(active.ChronometerCountDown);
            Assert.Equal(Android.App.NotificationVisibility.Secret, active.Visibility);
            Assert.Equal("dt-tag", active.Tag);
            Assert.True(active.OnlyAlertOnce);

            // posted with a tag - cancelling by id has to use it
            await notifications.Cancel(id).ConfigureAwait(false);
            await DeliveredNotifications.WaitForRemovalAsync(ctx, id, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
#endif
        });

        this.Test("Android_FullScreenIntent", async ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            var status = await notifications.GetAccessStatus().ConfigureAwait(false);
            ctx.SkipUnless(status.FullScreenIntent == true, "Full-screen intents are not allowed for this app");

            var id = NewId();
            await notifications.Send(new AndroidNotification
            {
                Id = id,
                Title = "Full screen",
                Message = "Incoming",
                FullScreenIntent = true
            }).ConfigureAwait(false);

            var active = await NativeNotifications.WaitForActiveAsync(ctx, id).ConfigureAwait(false);
            Assert.True(active.HasFullScreenIntent);
#endif
        });

        this.Test("Android_ChannelOptions", ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            notifications.AddChannelGroup(new AndroidChannelGroup("dt-group", "Device test group"));
            this.groups.Add("dt-group");

            var id = this.AddChannel(new AndroidChannel
            {
                Identifier = "dt-options",
                Importance = ChannelImportance.High,
                EnableVibration = true,
                VibrationPattern = [0, 100, 50, 100],
                Group = "dt-group",
                AudioUsage = Android.Media.AudioUsageKind.Alarm
            });

            var native = NativeNotifications.GetChannel(ChannelManager.GetNativeId(notifications.GetChannel(id)!));
            Assert.NotNull(native);
            ctx.Log(native.ToString());
            Assert.Equal(Android.App.NotificationImportance.High, native.Importance);
            Assert.True(native.ShouldVibrate);
            Assert.Equal(new long[] { 0, 100, 50, 100 }, native.VibrationPattern);
            Assert.Equal("dt-group", native.Group);
            Assert.Equal(Android.Media.AudioUsageKind.Alarm, native.AudioUsage);
#endif
            return Task.CompletedTask;
        });

        this.Test("Android_ChannelGroups_AddGetRemove", ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            notifications.AddChannelGroup(new AndroidChannelGroup("dt-group-2", "Second group", "Described"));
            this.groups.Add("dt-group-2");

            Assert.Contains(notifications.GetChannelGroups(), x => x.Id == "dt-group-2" && x.Name == "Second group");
            Assert.Contains(NativeNotifications.GetGroups(), x => x.Id == "dt-group-2" && x.Name == "Second group");

            notifications.RemoveChannelGroup("dt-group-2");
            Assert.DoesNotContain(notifications.GetChannelGroups(), x => x.Id == "dt-group-2");
            Assert.DoesNotContain(NativeNotifications.GetGroups(), x => x.Id == "dt-group-2");
#endif
            return Task.CompletedTask;
        });

        // 7.4.0 handed the channel a file:// URI the system can't read - the sound must be served as content://
        this.Test("Android_CustomSoundFile_IsServedAsContent", async ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            var path = Path.Combine(Android.App.Application.Context.CacheDir!.AbsolutePath, "dt-sound.wav");
            var bytes = TestSound.Wav();
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);

            var id = this.AddChannel(new AndroidChannel
            {
                Identifier = "dt-sound",
                Sound = ChannelSound.Custom,
                CustomSoundPath = path
            });

            var native = NativeNotifications.GetChannel(ChannelManager.GetNativeId(notifications.GetChannel(id)!));
            Assert.NotNull(native?.SoundUri);
            ctx.Log(native.SoundUri);
            Assert.StartsWith("content://", native.SoundUri);

            // and the provider serves the file
            using var stream = Android.App.Application.Context.ContentResolver!.OpenInputStream(Android.Net.Uri.Parse(native.SoundUri)!);
            Assert.NotNull(stream);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy).ConfigureAwait(false);
            Assert.Equal(bytes, copy.ToArray());
#endif
        });

        this.Test("Android_RecreateOnChange_RecreatesTheChannel", ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            var id = this.AddChannel(new AndroidChannel { Identifier = "dt-recreate", Importance = ChannelImportance.Normal, RecreateOnChange = true });
            var before = ChannelManager.GetNativeId(notifications.GetChannel(id)!);
            Assert.Equal(Android.App.NotificationImportance.Default, NativeNotifications.GetChannel(before)?.Importance);

            // Android ignores an importance change on an existing channel - RecreateOnChange replaces it
            this.AddChannel(new AndroidChannel { Identifier = "dt-recreate", Importance = ChannelImportance.High, RecreateOnChange = true });
            var after = ChannelManager.GetNativeId(notifications.GetChannel(id)!);
            ctx.Log($"{before} -> {after}");
            Assert.NotEqual(before, after);
            Assert.Equal(Android.App.NotificationImportance.High, NativeNotifications.GetChannel(after)?.Importance);
            Assert.DoesNotContain(before, NativeNotifications.GetChannelIds());

            notifications.RemoveChannel(id);
            Assert.DoesNotContain(after, NativeNotifications.GetChannelIds());
#endif
            return Task.CompletedTask;
        });

        this.Test("Android_StartForeground_AndStop", async ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            var id = NewId();
            await notifications.StartForeground(
                new AndroidNotification { Id = id, Title = "Foreground", Message = "Working" },
                Android.Content.PM.ForegroundService.TypeDataSync
            ).ConfigureAwait(false);

            try
            {
                Assert.True(ShinyNotificationForegroundService.IsStarted);
                Assert.Equal(id, ShinyNotificationForegroundService.CurrentNotificationId);
                await NativeNotifications.WaitForActiveAsync(ctx, id).ConfigureAwait(false);
            }
            finally
            {
                notifications.StopForeground(true);
            }

            await ctx.WaitUntilAsync(() => !ShinyNotificationForegroundService.IsStarted, TimeSpan.FromSeconds(10), "the foreground service to stop").ConfigureAwait(false);
            await DeliveredNotifications.WaitForRemovalAsync(ctx, id, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
#endif
        });

        this.Test("Android_AlarmClock_SetsTheSystemAlarm", async ctx =>
        {
            ctx.RequirePlatform("android");
#if ANDROID
            var status = await notifications.GetAccessStatus().ConfigureAwait(false);
            ctx.SkipUnless(status.ExactAlarms == true, "Exact alarm access is not granted");

            var alarms = (Android.App.AlarmManager)Android.App.Application.Context.GetSystemService(Android.Content.Context.AlarmService)!;
            var id = NewId();
            var at = DateTimeOffset.UtcNow.AddMinutes(30);
            await notifications.Send(new AndroidNotification
            {
                Id = id,
                Title = "Alarm clock",
                Message = "Wake up",
                ScheduleDate = at,
                AlarmMode = AndroidAlarmMode.AlarmClock
            }).ConfigureAwait(false);

            try
            {
                var next = alarms.NextAlarmClock;
                Assert.NotNull(next);
                ctx.Log($"Next alarm clock {DateTimeOffset.FromUnixTimeMilliseconds(next.TriggerTime):O} (scheduled {at:O})");
                Assert.InRange(next.TriggerTime, at.AddSeconds(-5).ToUnixTimeMilliseconds(), at.AddSeconds(5).ToUnixTimeMilliseconds());
            }
            finally
            {
                await notifications.Cancel(id).ConfigureAwait(false);
            }
            Assert.Null(alarms.NextAlarmClock);
#endif
        });
    }


    string AddChannel(Channel channel)
    {
        notifications.AddChannel(channel);
        if (!this.channels.Contains(channel.Identifier))
            this.channels.Add(channel.Identifier);
        return channel.Identifier;
    }


    static int NewId() => Random.Shared.Next(800_000, 900_000);
}


/// <summary>A tiny valid WAV (8 kHz mono, 0.1 s of silence) for the custom sound test.</summary>
public static class TestSound
{
    public static byte[] Wav()
    {
        const int sampleRate = 8000;
        const int samples = 800;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(36 + samples * 2);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(sampleRate);
        w.Write(sampleRate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples * 2);
        w.Write(new byte[samples * 2]);
        w.Flush();
        return ms.ToArray();
    }
}
