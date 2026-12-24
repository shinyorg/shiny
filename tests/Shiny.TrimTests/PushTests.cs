using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Extensions.Stores;
using Shiny.Push;

namespace Shiny.TrimTests;


static class PushTests
{
    public static TrimTest[] All =>
    [
        new("Push: subscribing and a received push with data", SubscribeAndReceive),
        new("Push: a clicked push with non-string data values", ClickedWithNonStringData),
        new("Push: attaching at startup reports a renewed subscription and a click", AttachAtStartup)
    ];


    static async Task SubscribeAndReceive()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("subscribe", """{"permission":"granted","subscription":"{\"endpoint\":\"https://push.example/1\"}","endpoint":"https://push.example/1"}""");

        var push = new RecordingPushDelegate();
        var services = new ServiceCollection()
            .AddSingleton<IPushDelegate>(push)
            .BuildServiceProvider();

        var manager = new BrowserPushManager(
            js,
            new WebPushOptions { VapidPublicKey = "BAbc" },
            services,
            new MemoryKeyValueStore(),
            NullLogger<BrowserPushManager>.Instance
        );

        var access = await manager.RequestAccess();
        Assert.Equal(AccessState.Available, access.Status, "access");
        Assert.True(access.RegistrationToken?.Contains("push.example") == true, $"token was '{access.RegistrationToken}'");

        // what push-sw.js forwards: the data payload, then the notification's title/body/image
        await js.InvokeDotNet(js.DotNetObjectIdPassedTo("subscribe"), "OnPushReceived", """[{"orderId":"42"},"Shipped","Your order shipped",null]""");

        var received = Assert.NotNull(push.Received, "received push");
        Assert.Equal("42", received.Data["orderId"], "data value");
        Assert.Equal("Shipped", received.Notification?.Title, "title");
    }


    static async Task ClickedWithNonStringData()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("subscribe", """{"permission":"granted","subscription":"{\"endpoint\":\"https://push.example/2\"}","endpoint":"https://push.example/2"}""");

        var push = new RecordingPushDelegate();
        var services = new ServiceCollection()
            .AddSingleton<IPushDelegate>(push)
            .BuildServiceProvider();

        var manager = new BrowserPushManager(
            js,
            new WebPushOptions { VapidPublicKey = "BAbc" },
            services,
            new MemoryKeyValueStore(),
            NullLogger<BrowserPushManager>.Instance
        );
        await manager.RequestAccess();

        // a Web Push sender's data object isn't limited to strings
        await js.InvokeDotNet(js.DotNetObjectIdPassedTo("subscribe"), "OnNotificationClicked", """[{"orderId":42,"urgent":true,"meta":{"a":"b"}},null,"Tap me",null]""");

        var entry = Assert.NotNull(push.Entry, "clicked push");
        Assert.Equal("42", entry.Data["orderId"], "number value");
        Assert.Equal("true", entry.Data["urgent"], "boolean value");
        Assert.Equal("""{"a":"b"}""", entry.Data["meta"], "object value");
        Assert.Equal("Tap me", entry.Notification?.Message, "body");
    }


    static async Task AttachAtStartup()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("attach", """{"permission":"granted","subscription":"{\"endpoint\":\"https://push.example/renewed\"}","endpoint":"https://push.example/renewed"}""");

        var push = new RecordingPushDelegate();
        var services = new ServiceCollection()
            .AddSingleton<IPushDelegate>(push)
            .BuildServiceProvider();

        // subscribed in an earlier session
        var store = new MemoryKeyValueStore();
        store.Set("Shiny.Push.Blazor.PushManager.RegistrationToken", """{"endpoint":"https://push.example/old"}""");

        var manager = new BrowserPushManager(
            js,
            new WebPushOptions { VapidPublicKey = "BAbc" },
            services,
            store,
            NullLogger<BrowserPushManager>.Instance
        );
        manager.Start();

        // Start doesn't wait for the module - give the attach call time to land
        for (var i = 0; i < 100 && push.NewToken == null; i++)
            await Task.Delay(50);

        Assert.True(push.NewToken?.Contains("renewed") == true, $"new token was '{push.NewToken}'");
        Assert.True(manager.RegistrationToken?.Contains("renewed") == true, $"registration token was '{manager.RegistrationToken}'");

        // the click that opened the page, handed over by attach()
        await js.InvokeDotNet(js.DotNetObjectIdPassedTo("attach"), "OnNotificationClicked", """[{"orderId":"7"},"Order","Ready",null]""");

        var entry = Assert.NotNull(push.Entry, "clicked push");
        Assert.Equal("7", entry.Data["orderId"], "data value");
    }


    class RecordingPushDelegate : IPushDelegate
    {
        public PushNotification? Received { get; private set; }

        public PushNotification? Entry { get; private set; }

        public Task OnEntry(PushNotification notification)
        {
            this.Entry = notification;
            return Task.CompletedTask;
        }
        public Task OnReceived(PushNotification notification)
        {
            this.Received = notification;
            return Task.CompletedTask;
        }
        public string? NewToken { get; private set; }

        public Task OnNewToken(string token)
        {
            this.NewToken = token;
            return Task.CompletedTask;
        }
        public Task OnUnRegistered(string token) => Task.CompletedTask;
    }
}
