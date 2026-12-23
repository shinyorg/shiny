using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Shiny.Push.Tests;


public class PushMessageHandlerTests
{
    sealed class Handler(Func<PushNotification, Task<bool>> handle) : IPushMessageHandler
    {
        public int Calls { get; private set; }
        public Task<bool> TryHandle(PushNotification push)
        {
            this.Calls++;
            return handle(push);
        }
    }

    static PushNotification Push(string key) => new(new Dictionary<string, string> { [key] = "1" }, null);

    static IServiceProvider Services(params IPushMessageHandler[] handlers)
    {
        var services = new ServiceCollection();
        foreach (var handler in handlers)
            services.AddSingleton(handler);
        return services.BuildServiceProvider();
    }


    [Fact]
    public async Task NoHandlersClaimNothing()
        => Assert.False(await Services().TryClaim(Push("a"), NullLogger.Instance));


    [Fact]
    public async Task FirstClaimWinsInRegistrationOrder()
    {
        var notMine = new Handler(_ => Task.FromResult(false));
        var mine = new Handler(p => Task.FromResult(p.Data.ContainsKey("mine")));
        var after = new Handler(_ => Task.FromResult(true));

        Assert.True(await Services(notMine, mine, after).TryClaim(Push("mine"), NullLogger.Instance));
        Assert.Equal(1, notMine.Calls);
        Assert.Equal(1, mine.Calls);
        Assert.Equal(0, after.Calls);
    }


    [Fact]
    public async Task AThrowingHandlerDoesNotClaim()
    {
        var broken = new Handler(_ => throw new InvalidOperationException("boom"));
        var none = new Handler(_ => Task.FromResult(false));
        Assert.False(await Services(broken, none).TryClaim(Push("x"), NullLogger.Instance));
        Assert.Equal(1, none.Calls);
    }
}
