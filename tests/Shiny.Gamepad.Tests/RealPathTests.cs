using Xunit;

namespace Shiny.Gamepad.Tests;


/// <summary>
/// The Linux backend pairs a controller with its motion-sensor node by resolving both through sysfs, which is
/// symlinks all the way down. A textual GetFullPath never made the two match.
/// </summary>
public class RealPathTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "shiny-realpath-" + Guid.NewGuid().ToString("N"));

    public RealPathTests() => Directory.CreateDirectory(this.root);
    public void Dispose() => Directory.Delete(this.root, true);


    [Fact]
    public void SiblingInputNodesResolveToTheSameHidDevice()
    {
        if (OperatingSystem.IsWindows())
            return;

        // a miniature sysfs:
        //   devices/hid/input1/event5, devices/hid/input2/event6, inputN/device -> ..  (the HID device)
        //   class/input/eventN -> ../../devices/hid/inputN/eventN, eventN/device -> ../inputN
        var hid = Path.Combine(this.root, "devices", "hid");
        var classInput = Path.Combine(this.root, "class", "input");
        Directory.CreateDirectory(classInput);

        foreach (var (input, evt) in new[] { ("input1", "event5"), ("input2", "event6") })
        {
            var eventDir = Path.Combine(hid, input, evt);
            Directory.CreateDirectory(eventDir);
            Directory.CreateSymbolicLink(Path.Combine(hid, input, "device"), "..");
            Directory.CreateSymbolicLink(Path.Combine(eventDir, "device"), "..");
            Directory.CreateSymbolicLink(Path.Combine(classInput, evt), $"../../devices/hid/{input}/{evt}");
        }

        var gamepad = LinuxGamepadManager.RealPath(Path.Combine(classInput, "event5", "device", "device"));
        var motion = LinuxGamepadManager.RealPath(Path.Combine(classInput, "event6", "device", "device"));

        Assert.Equal(gamepad, motion);
        Assert.Equal(LinuxGamepadManager.RealPath(hid), gamepad);
        Assert.True(Directory.Exists(gamepad));
        Assert.DoesNotContain("..", gamepad);
    }


    [Fact]
    public void AbsoluteLinkTargetsRestartFromRoot()
    {
        if (OperatingSystem.IsWindows())
            return;

        var target = Path.Combine(this.root, "target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(this.root, "link");
        Directory.CreateSymbolicLink(link, target);

        Assert.Equal(LinuxGamepadManager.RealPath(target), LinuxGamepadManager.RealPath(link));
    }


    [Fact]
    public void LinkLoopsThrowInsteadOfSpinning()
    {
        if (OperatingSystem.IsWindows())
            return;

        var a = Path.Combine(this.root, "a");
        var b = Path.Combine(this.root, "b");
        Directory.CreateSymbolicLink(a, b);
        Directory.CreateSymbolicLink(b, a);

        Assert.Throws<IOException>(() => LinuxGamepadManager.RealPath(a));
    }
}
