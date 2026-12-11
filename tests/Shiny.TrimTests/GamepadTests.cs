using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Gamepad;

namespace Shiny.TrimTests;


static class GamepadTests
{
    public static TrimTest[] All =>
    [
        new("Gamepad: a controller connects and its state arrives", ConnectAndState),
        new("Gamepad: a controller already present at start is reported", AlreadyConnected)
    ];


    static FakeJSRuntime CreateJs(string existing = "[]") => new FakeJSRuntime()
        .HandleImport()
        .Handle("probe", """{"supported":true,"secureContext":true}""")
        .Handle("start", existing)
        .Handle("stop", (string?)null);


    // the payloads below are what wwwroot/gamepad.js sends (describe() and pack())
    static async Task ConnectAndState()
    {
        var js = CreateJs();
        var manager = new BlazorGamepadManager(js, NullLogger<BlazorGamepadManager>.Instance);

        var initial = await manager.GetGamepads();
        Assert.Equal(0, initial.Count, "controllers at start");

        var dotNet = js.DotNetObjectIdPassedTo("start");
        await js.InvokeDotNet(dotNet, "OnConnected",
            """[{"index":0,"id":"Xbox Wireless Controller (STANDARD GAMEPAD Vendor: 045e Product: 0b13)","mapping":"standard","connected":true,"canVibrate":true}]""");

        var pads = await manager.GetGamepads();
        Assert.Equal(1, pads.Count, "controllers after OnConnected");
        Assert.Equal(GamepadKind.Xbox, pads[0].Kind, "kind");

        await js.InvokeDotNet(dotNet, "OnStates",
            """[[{"index":0,"buttons":1,"leftX":0.5,"leftY":-0.25,"rightX":0,"rightY":0,"leftTrigger":0.75,"rightTrigger":0}]]""");

        var state = pads[0].GetState();
        Assert.True(state.Buttons.HasFlag(GamepadButton.A), $"A should be pressed, buttons were {state.Buttons}");
        Assert.True(state.Buttons.HasFlag(GamepadButton.LeftTrigger), "left trigger past the threshold should press");
        Assert.Equal(0.5f, state.LeftStick.X, "left stick X");

        await manager.DisposeAsync();
    }


    static async Task AlreadyConnected()
    {
        var js = CreateJs("""[{"index":2,"id":"DualSense Wireless Controller (Vendor: 054c Product: 0ce6)","mapping":"standard","connected":true,"canVibrate":false}]""");
        var manager = new BlazorGamepadManager(js, NullLogger<BlazorGamepadManager>.Instance);

        var pads = await manager.GetGamepads();
        Assert.Equal(1, pads.Count, "controllers at start");
        Assert.Equal(GamepadKind.PlayStation, pads[0].Kind, "kind");

        await manager.DisposeAsync();
    }
}
