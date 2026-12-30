using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.Notifications;
#if WINDOWS
using Shiny.Hosting;
using Shiny.Infrastructure;
#endif

// Sends real notifications through Shiny to the OS notification service and checks what comes back.
var services = new ServiceCollection();
services.AddLogging(x => x.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
services.AddSingleton<SmokeDelegate>();
services.AddSingleton<INotificationDelegate>(sp => sp.GetRequiredService<SmokeDelegate>());
#if WINDOWS
services.AddShinyCoreServices();
services.AddNotifications();
#else
services.AddNotifications();
#endif
var sp = services.BuildServiceProvider();
#if WINDOWS
// plain .NET on Windows has no hosting layer and no UseShiny() - start the Shiny host directly, as a desktop head would
new Host(sp, sp.GetRequiredService<ILoggerFactory>()).Run();
#else
await sp.UseShiny();
#endif

var mgr = sp.GetRequiredService<INotificationManager>();
var del = sp.GetRequiredService<SmokeDelegate>();
var failures = 0;
var nextId = Random.Shared.Next(10_000, 90_000);

async Task Check(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

async Task<bool> IsDelivered(int id) => (await mgr.GetDeliveredNotifications()).Any(x => x.Notification.Id == id);
async Task<bool> IsPending(int id) => (await mgr.GetPendingNotifications()).Any(x => x.Id == id);

async Task WaitFor(Func<Task<bool>> condition, TimeSpan timeout, string what)
{
    var until = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < until)
    {
        if (await condition())
            return;
        await Task.Delay(250);
    }
    throw new TimeoutException($"timed out waiting for {what}");
}

await mgr.Cancel(CancelScope.All);

await Check("Access_IsAvailable", async () =>
{
    var access = await mgr.RequestAccess();
    Assert(access == AccessState.Available, $"access is {access}");
    var status = await mgr.GetAccessStatus();
    Console.WriteLine($"     {status}");
    Assert(status.State == AccessState.Available, $"status {status.State}");
});

await Check("Send_IsDelivered_WithSubtitleAndPayload", async () =>
{
    var id = ++nextId;
    await mgr.Send(new Notification
    {
        Id = id,
        Title = "Smoke <test> & co",
        Subtitle = "Subtitle",
        Message = "Plain send",
        Payload = new Dictionary<string, string> { ["key"] = "value" }
    });
    await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(5), "delivery");
    var d = (await mgr.GetDeliveredNotifications()).Single(x => x.Notification.Id == id);
    Assert(d.Notification.Subtitle == "Subtitle", $"subtitle {d.Notification.Subtitle}");
    Assert(d.Notification.Payload?["key"] == "value", "payload lost");
    Assert(del.Received.ContainsKey(id), "OnReceived not called");
    Assert(del.Presenting.TryGetValue(id, out var proposed), "OnPresenting not called");
    Console.WriteLine($"     proposed {proposed}");
});

await Check("Send_WithActionsAndImage_IsDelivered", async () =>
{
    var image = Path.Combine(Path.GetTempPath(), "shiny-smoke.png");
    // 1x1 transparent PNG
    File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
    var channel = new Channel
    {
        Identifier = "smoke-actions",
        Importance = ChannelImportance.High,
        Actions =
        [
            ChannelAction.Create("reply", "Reply", ChannelActionType.TextReply),
            ChannelAction.Create("ok", "OK & done")
        ]
    };
    channel.Actions[0].TextInputPlaceholder = "Say <something>";
    mgr.AddChannel(channel);

    var id = ++nextId;
    await mgr.Send(new Notification
    {
        Id = id,
        Channel = "smoke-actions",
        Title = "Actions",
        Message = "With an image",
        ImageUri = image
    });
    await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(5), "delivery");
});

foreach (var sound in new[] { ChannelSound.None, ChannelSound.High, ChannelSound.Default })
{
    await Check($"Send_ChannelSound_{sound}", async () =>
    {
        var cid = "smoke-sound-" + sound.ToString().ToLowerInvariant();
        mgr.AddChannel(new Channel { Identifier = cid, Sound = sound });
        var id = ++nextId;
        await mgr.Send(new Notification { Id = id, Channel = cid, Title = "Sound", Message = sound.ToString() });
        await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(5), "delivery");
    });
}

await Check("Silent_ProposesListAndBadge_AndIsDelivered", async () =>
{
    var id = ++nextId;
    await mgr.Send(new Notification { Id = id, Title = "Silent", Message = "Quiet", Silent = true });
    await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(5), "delivery");
    Assert(del.Presenting[id] == (NotificationPresentation.List | NotificationPresentation.Badge), $"proposed {del.Presenting[id]}");
});

await Check("OnPresenting_Hidden_IsNotShown_ButReceived", async () =>
{
    var id = ++nextId;
    del.Hide.TryAdd(id, 0);
    await mgr.Send(new Notification { Id = id, Title = "Hidden", Message = "Never shown" });
    await Task.Delay(1500);
    Assert(del.Received.ContainsKey(id), "OnReceived not called");
    Assert(!await IsDelivered(id), "hidden notification was delivered");
#if WINDOWS
    Assert(!Toasts.InHistory(id), "hidden notification is in the Windows toast history");
#endif
});

await Check("ExpiresAfter_RemovesTheDisplayed", async () =>
{
    var id = ++nextId;
    await mgr.Send(new Notification { Id = id, Title = "Expiring", Message = "2s", ExpiresAfter = TimeSpan.FromSeconds(2) });
    await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(5), "delivery");
    await WaitFor(async () => !await IsDelivered(id), TimeSpan.FromSeconds(15), "expiry");
});

await Check("Schedule_IsPending_ThenDelivered", async () =>
{
    var id = ++nextId;
    await mgr.Send(new Notification { Id = id, Title = "Scheduled", Message = "In 3s", ScheduleDate = DateTimeOffset.Now.AddSeconds(3) });
    Assert(await IsPending(id), "not pending");
    // Linux checks schedules every 30s
    await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(45), "scheduled delivery");
});

await Check("Repeat_Cancel_DisplayedOnly_KeepsSchedule", async () =>
{
    var id = ++nextId;
    var start = DateTimeOffset.Now.AddSeconds(2);
    await mgr.Send(new Notification
    {
        Id = id,
        Title = "Repeat",
        Message = "Every minute",
        RepeatInterval = new IntervalTrigger { Interval = TimeSpan.FromMinutes(1), StartAt = start, EndAt = start.AddMinutes(10) }
    });
    // Linux checks schedules every 30s
    await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(45), "first occurrence");
    Assert(await IsPending(id), "repeat no longer pending after first fire");

    await mgr.Cancel(id, CancelScope.DisplayedOnly);
    await WaitFor(async () => !await IsDelivered(id), TimeSpan.FromSeconds(5), "displayed removal");
    Assert(await IsPending(id), "DisplayedOnly cancelled the schedule");

    await mgr.Cancel(id, CancelScope.Pending);
    Assert(!await IsPending(id), "Pending cancel left the schedule");
});

await Check("Cancel_Pending_KeepsDisplayed", async () =>
{
    var id = ++nextId;
    await mgr.Send(new Notification { Id = id, Title = "Keep", Message = "Displayed" });
    await WaitFor(() => IsDelivered(id), TimeSpan.FromSeconds(5), "delivery");
    await mgr.Cancel(id, CancelScope.Pending);
    await Task.Delay(500);
    Assert(await IsDelivered(id), "Pending cancel removed the displayed");
    await mgr.Cancel(id);
    await WaitFor(async () => !await IsDelivered(id), TimeSpan.FromSeconds(5), "removal");
#if WINDOWS
    Assert(!Toasts.InHistory(id), "cancelled toast still in the Windows history");
#endif
});

#if WINDOWS
await Check("Windows_History_MatchesDelivered", async () =>
{
    var delivered = (await mgr.GetDeliveredNotifications()).Select(x => x.Notification.Id).OrderBy(x => x).ToList();
    var history = Toasts.HistoryIds();
    Console.WriteLine($"     delivered [{string.Join(",", delivered)}] history [{string.Join(",", history)}]");
    Assert(delivered.Count > 0, "nothing delivered");
    Assert(delivered.SequenceEqual(history), "Shiny's delivered list differs from the Windows toast history");
});
#endif

await Check("CancelAll_ClearsEverything", async () =>
{
    await mgr.Cancel(CancelScope.All);
    await WaitFor(async () => (await mgr.GetDeliveredNotifications()).Count == 0, TimeSpan.FromSeconds(5), "clear");
    Assert((await mgr.GetPendingNotifications()).Count == 0, "pending left");
#if WINDOWS
    Assert(Toasts.HistoryIds().Count == 0, "Windows toast history not cleared");
#endif
});

Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;


public class SmokeDelegate : INotificationDelegate
{
    public ConcurrentDictionary<int, NotificationPresentation> Presenting { get; } = new();
    public ConcurrentDictionary<int, byte> Received { get; } = new();
    public ConcurrentDictionary<int, byte> Hide { get; } = new();

    public Task OnEntry(NotificationResponse response) => Task.CompletedTask;

    public Task OnReceived(Notification notification)
    {
        this.Received[notification.Id] = 0;
        return Task.CompletedTask;
    }

    public ValueTask<NotificationPresentation> OnPresenting(Notification notification, NotificationPresentation proposed)
    {
        this.Presenting[notification.Id] = proposed;
        return ValueTask.FromResult(this.Hide.ContainsKey(notification.Id) ? NotificationPresentation.Hidden : proposed);
    }
}

#if WINDOWS
static class Toasts
{
    // an unpackaged app - Shiny uses the process name as its AUMID
    static string Aumid => AppDomain.CurrentDomain.FriendlyName;

    public static List<int> HistoryIds()
        => Windows.UI.Notifications.ToastNotificationManager.History
            .GetHistory(Aumid)
            .Select(x => int.TryParse(x.Tag, out var id) ? id : -1)
            .OrderBy(x => x)
            .ToList();

    public static bool InHistory(int id) => HistoryIds().Contains(id);
}
#endif
