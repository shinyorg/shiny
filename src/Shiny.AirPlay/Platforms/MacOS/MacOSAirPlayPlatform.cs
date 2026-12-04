using AppKit;
using AVKit;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// macOS (AppKit): sends and receives, captures system audio through ScreenCaptureKit on macOS 13+, and shows the
/// system AirPlay route picker by hosting an invisible <see cref="AVRoutePickerView"/> and clicking its button.
/// </summary>
internal sealed class MacOSAirPlayPlatform : IAirPlayPlatform
{
    static readonly TimeSpan PresentTimeout = TimeSpan.FromSeconds(2);
    static readonly TimeSpan FallbackRemoveDelay = TimeSpan.FromMinutes(2);

    readonly ILogger<MacOSAirPlayPlatform> logger;
    readonly RefCountedWork backgroundWork;
    NSObject? activity;


    public MacOSAirPlayPlatform(ILogger<MacOSAirPlayPlatform> logger)
    {
        this.logger = logger;
        this.backgroundWork = new RefCountedWork(this.BeginActivity, this.EndActivity, logger);
    }


    public AirPlaySenderCapabilities SenderCapabilities
    {
        get
        {
            var caps = AirPlaySenderCapabilities.AudioStreaming |
                       AirPlaySenderCapabilities.SystemRoutePicker |
                       AirPlaySenderCapabilities.RemoteCommands |
                       AirPlaySenderCapabilities.Pairing;

            if (OperatingSystem.IsMacOSVersionAtLeast(13))
                caps |= AirPlaySenderCapabilities.SystemAudioCapture;

            return caps;
        }
    }


    public AirPlayReceiverCapabilities ReceiverCapabilities =>
        AirPlayReceiverCapabilities.AudioReceiving |
        AirPlayReceiverCapabilities.AutomaticPlayback |
        AirPlayReceiverCapabilities.BackgroundReceiving |
        AirPlayReceiverCapabilities.RemoteCommands;


    public string DeviceName => SystemConfigurationNames.GetComputerName() ?? Environment.MachineName;


    public Task<AccessState> RequestSenderAccess(bool systemAudio, CancellationToken ct)
    {
        if (!systemAudio)
            return Task.FromResult(AccessState.Available);

        if (!OperatingSystem.IsMacOSVersionAtLeast(13))
            return Task.FromResult(AccessState.NotSupported);

        if (CoreGraphicsScreenCapture.Preflight())
            return Task.FromResult(AccessState.Available);

        // shows the prompt the first time and returns at once; false covers "declined before" and "asked just now",
        // and a fresh grant only applies after a relaunch - so false is Denied either way for this process
        var granted = CoreGraphicsScreenCapture.Request();
        this.logger.ScreenCapturePermissionRequested(granted);
        return Task.FromResult(granted ? AccessState.Available : AccessState.Denied);
    }


    public Task<AccessState> RequestReceiverAccess(CancellationToken ct) => Task.FromResult(AccessState.Available);


    public IAudioOutput? CreateAudioOutput() => new AvAudioEngineOutput(this.logger);


    public ISystemAudioCapture? CreateSystemAudioCapture()
    {
        if (OperatingSystem.IsMacOSVersionAtLeast(13))
            return new ScreenCaptureAudioSource(this.logger);

        return null;
    }


    public async Task ShowSystemRoutePicker(CancellationToken ct)
    {
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var picker = await AppleMainThread.Run(() => this.PresentPicker(presented)).ConfigureAwait(false);

        var finished = await Task.WhenAny(presented.Task, Task.Delay(PresentTimeout, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (finished == presented.Task)
        {
            this.logger.RoutePickerPresented();
            return;
        }

        this.logger.RoutePickerNotPresented(PresentTimeout);
        await AppleMainThread.Run(() => picker.RemoveFromSuperview()).ConfigureAwait(false);
    }


    AVRoutePickerView PresentPicker(TaskCompletionSource presented)
    {
        var app = NSApplication.SharedApplication;
        var window = app.KeyWindow ?? app.MainWindow;
        var content = window?.ContentView
            ?? throw new AirPlayException("There is no key or main window to present the AirPlay route picker from");

        // invisible (alpha 0 still presents - hidden would not), top-right so the popover hangs off the corner
        var bounds = content.Bounds;
        var y = content.IsFlipped ? 0 : bounds.Height - 30;
        var picker = new AVRoutePickerView(new CGRect(bounds.Width - 30, y, 30, 30))
        {
            AlphaValue = 0
        };
        picker.Delegate = new PickerDelegate(this.logger, presented);
        content.AddSubview(picker);
        picker.LayoutSubtreeIfNeeded();

        var button = FindButton(picker);
        if (button == null)
        {
            picker.RemoveFromSuperview();
            throw new AirPlayNotSupportedException("AVRoutePickerView has no button to trigger on this macOS version");
        }

        // the picker has to stay in the window while its popover is up; it removes itself on dismissal
        button.PerformClick(button);

        _ = Task.Delay(FallbackRemoveDelay).ContinueWith(
            _ => AppleMainThread.Run(() => picker.RemoveFromSuperview()),
            TaskScheduler.Default
        );
        return picker;
    }


    static NSButton? FindButton(NSView view)
    {
        if (view is NSButton button)
            return button;

        return view.Subviews
            .Select(FindButton)
            .FirstOrDefault(x => x != null);
    }


    public bool IsSystemRouteAirPlay
    {
        get
        {
            var result = CoreAudioRoute.IsDefaultOutputAirPlay(out var status);
            if (status != 0)
                this.logger.CoreAudioQueryFailed(status);

            return result;
        }
    }


    public IDisposable BeginBackgroundWork(AirPlayBackgroundWork work) => this.backgroundWork.Acquire(work);


    // keeps App Nap and idle sleep away while streaming / receiving; the display may still sleep
    void BeginActivity() => this.activity = NSProcessInfo.ProcessInfo.BeginActivity(
        NSActivityOptions.UserInitiated | NSActivityOptions.IdleSystemSleepDisabled,
        "AirPlay"
    );


    void EndActivity()
    {
        if (this.activity == null)
            return;

        NSProcessInfo.ProcessInfo.EndActivity(this.activity);
        this.activity = null;
    }


    sealed class PickerDelegate(ILogger logger, TaskCompletionSource presented) : AVRoutePickerViewDelegate
    {
        public override void WillBeginPresentingRoutes(AVRoutePickerView routePickerView)
            => presented.TrySetResult();


        public override void DidEndPresentingRoutes(AVRoutePickerView routePickerView)
        {
            logger.RoutePickerDismissed();
            routePickerView.RemoveFromSuperview();
        }
    }
}
