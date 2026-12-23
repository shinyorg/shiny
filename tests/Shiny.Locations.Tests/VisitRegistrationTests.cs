using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Shiny.Locations.Tests;


public class VisitRegistrationTests
{
    class TestVisitDelegate : IVisitDelegate
    {
        public Task OnVisit(LocationVisit visit) => Task.CompletedTask;
    }


    [Fact]
    public async Task PlainDotNet_ReportsNotSupported()
    {
        var services = new ServiceCollection();
        services.AddVisits<TestVisitDelegate>();
        using var sp = services.BuildServiceProvider();

        var manager = sp.GetRequiredService<IVisitManager>();
        Assert.False(manager.IsStarted);
        Assert.Equal(AccessState.NotSupported, await manager.RequestAccess());
        await Assert.ThrowsAsync<PlatformNotSupportedException>(manager.Start);
        await manager.Stop();

        Assert.IsType<TestVisitDelegate>(sp.GetRequiredService<IVisitDelegate>());
    }


    [Fact]
    public void Options_AreRegistered()
    {
        var options = new VisitOptions { DwellRadiusMeters = 42 };
        var services = new ServiceCollection();
        services.AddVisits<TestVisitDelegate>(options);
        using var sp = services.BuildServiceProvider();

        Assert.Same(options, sp.GetRequiredService<VisitOptions>());
    }
}
