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
        new("Push: a clicked push with non-string data values", ClickedWithNonStringData)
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
        public Task OnNewToken(string token) => Task.CompletedTask;
        public Task OnUnRegistered(string token) => Task.CompletedTask;
    }
}
