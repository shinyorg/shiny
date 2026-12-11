using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Extensions.Stores;
using Shiny.Push;

namespace Shiny.TrimTests;


static class PushTests
{
    public static TrimTest[] All =>
    [
        new("Push: subscribing and a received push with data", SubscribeAndReceive)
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


    class RecordingPushDelegate : IPushDelegate
    {
        public PushNotification? Received { get; private set; }

        public Task OnEntry(PushNotification notification) => Task.CompletedTask;
        public Task OnReceived(PushNotification notification)
        {
            this.Received = notification;
            return Task.CompletedTask;
        }
        public Task OnNewToken(string token) => Task.CompletedTask;
        public Task OnUnRegistered(string token) => Task.CompletedTask;
    }
}
