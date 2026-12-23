using Shiny.Locations;

namespace Shiny.DeviceTests.Tests;


public static class LocationPushRegistration
{
    public static IServiceCollection AddLocationPushDeviceTests(this IServiceCollection services)
    {
        // after AddGps / AddPush (registered by their suites) - AddLocationPush reuses both. No ShinyLocationPushExtension
        // and no location push entitlement here, so iOS only checks the "extension missing" contract.
        services.AddLocationPush();
        services.AddDeviceTestSuite<LocationPushTests>();
        return services;
    }
}
