using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Infrastructure;
using Shiny.Net;

namespace Shiny.TrimTests;


static class CoreConnectivityTests
{
    public static TrimTest[] All =>
    [
        new("Core connectivity: access, connection type and metered are read from the module", ReadState),
        new("Core connectivity: a change from JS raises Changed", RaisesChanged)
    ];


    // the functions wwwroot/connectivity.js exports
    static FakeInProcessJSRuntime CreateJs(bool metered) => new FakeInProcessJSRuntime()
        .HandleImport()
        .Handle("init", (string?)null)
        .Handle("startListener", (string?)null)
        .Handle("stopListener", (string?)null)
        .Handle("isConnected", "true")
        .Handle("getConnType", "\"cellular\"")
        .Handle("isMetered", metered ? "true" : "false");


    static async Task ReadState()
    {
        var js = CreateJs(true);
        var conn = new ConnectivityManager(js, NullLogger<ConnectivityManager>.Instance);
        await conn.StartAsync();

        Assert.Equal(NetworkAccess.Internet, conn.Access, "access");
        Assert.Equal(ConnectionTypes.Cellular, conn.ConnectionTypes, "connection types");
        Assert.True(conn.IsMetered, "IsMetered should come from isMetered()");

        // read through the interface, as an app does, so the property is the one the interface dispatches to
        IConnectivity asInterface = conn;
        Assert.True(asInterface.IsMetered, "IConnectivity.IsMetered");
        Assert.True(!asInterface.IsUnmeteredInternetAvailable(), "metered internet is not unmetered");

        await conn.DisposeAsync();
    }


    static async Task RaisesChanged()
    {
        var js = CreateJs(false);
        var conn = new ConnectivityManager(js, NullLogger<ConnectivityManager>.Instance);
        await conn.StartAsync();

        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Changed += (_, _) => raised.TrySetResult();

        await js.InvokeDotNet(js.DotNetObjectIdPassedTo("startListener"), "OnChange", "[]");
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(((IConnectivity)conn).IsUnmeteredInternetAvailable(), "unmetered once isMetered() is false");

        await conn.DisposeAsync();
    }
}
