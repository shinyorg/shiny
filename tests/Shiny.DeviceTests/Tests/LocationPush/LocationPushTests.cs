using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Shiny.Locations;
using Shiny.Push;

namespace Shiny.DeviceTests.Tests;


/// <summary>
/// Android: a location query arrives as an FCM data message - here the message is handed straight to Shiny.Push's
/// IPushMessageHandlers (FCM itself needs google-services.json, which this app doesn't carry), so the claim, the reply
/// POST to the runner and the record are the real code path. The app is left unregistered, which makes the answer
/// deterministic (denied, no location) and the reply body byte-exact.
/// iOS: the reply is made by the location push service extension, which only a real device with Apple's location push
/// entitlement runs (simctl push never starts extensions) - skipped.
/// </summary>
public class LocationPushTests(ILocationPushManager manager, IEnumerable<IPushMessageHandler> handlers) : DeviceTestSuite
{
    public override string Name => "LocationPush";


    protected override void Define()
    {
        this.Test("Android_QueryPush_IsClaimedAndAnswered", async ctx =>
        {
            ctx.SkipUnless(ctx.Platform == "android", "Android only - iOS answers from the service extension");
            ctx.RequireCapability(HostCapability.Server);
            await manager.Unregister();

            var id = "lp-" + Guid.NewGuid().ToString("N")[..12];
            var push = new PushNotification(new Dictionary<string, string>
            {
                ["shinyLocationQueryId"] = id,
                ["shinyLocationQueryReplyUri"] = ctx.Host.Url($"files/upload/{id}"),
                ["requester"] = "device-tests"
            }, null);

            Assert.True(await Claim(push), "no IPushMessageHandler claimed the location query");

            var response = await ctx.Host.GetAsync($"files/upload/{id}", ctx.CancellationToken);
            Assert.True(response.IsSuccessStatusCode, $"The runner never received the reply for {id} ({(int)response.StatusCode})");
            var upload = (await response.Content.ReadFromJsonAsync(HttpFixtureJsonContext.Default.UploadRecord, ctx.CancellationToken))!;

            var expected = $$"""{"queryId":"{{id}}","outcome":"denied","latitude":null,"longitude":null,"horizontalAccuracy":null,"altitude":null,"verticalAccuracy":null,"speed":null,"course":null,"timestamp":null,"platform":"android"}""";
            Assert.Equal("POST", upload.Method);
            Assert.Equal("application/json", upload.ContentType);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expected))), upload.Sha256);

            var record = manager.GetRecentQueries().FirstOrDefault(x => x.Query.QueryId == id);
            Assert.NotNull(record);
            Assert.Equal(LocationQueryOutcome.Denied, record.Outcome);
            Assert.True(record.Delivered);
            Assert.Equal("device-tests", record.Query.Data["requester"]);
        });

        this.Test("Android_RegularPush_IsNotClaimed", async ctx =>
        {
            ctx.SkipUnless(ctx.Platform == "android", "Android only");
            var push = new PushNotification(new Dictionary<string, string> { ["title"] = "hello" }, null);
            Assert.False(await Claim(push));
        });

        this.Test("Ios_Register_WithoutExtension_Explains", async ctx =>
        {
            ctx.SkipUnless(ctx.Platform == "ios", "iOS only");
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.Register());
            Assert.Contains("ShinyLocationPushExtension", ex.Message);
        });

        this.Test("Ios_QueryPush_ExtensionAnswers", ctx =>
        {
            ctx.SkipUnless(ctx.Platform == "ios", "iOS only");
            ctx.RequireRealDevice("location pushes need APNs, Apple's com.apple.developer.location.push entitlement and the extension - simctl push never starts extensions");
            TestContext.Skip("needs a server sending apns-push-type: location to a device whose app carries the entitlement");
            return Task.CompletedTask;
        });
    }


    async Task<bool> Claim(PushNotification push)
    {
        foreach (var handler in handlers)
        {
            if (await handler.TryHandle(push))
                return true;
        }
        return false;
    }
}
