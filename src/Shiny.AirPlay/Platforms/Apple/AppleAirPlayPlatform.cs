using AVFoundation;
using AVKit;
using CoreGraphics;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;
using UIKit;

namespace Shiny.AirPlay;


/// <summary>
/// iOS and Mac Catalyst. iOS sends only (it cannot run a receiver - apps get no listening sockets in the
/// background and no way to play another app's stream); Mac Catalyst sends and receives.
/// </summary>
/// <remarks>
/// Neither captures system audio. ScreenCaptureKit is bound for Mac Catalyst 18.2+, but iOS apps cannot
/// capture other apps' audio at all, and the Catalyst path is not offered here.
/// </remarks>
internal sealed class AppleAirPlayPlatform : IAirPlayPlatform
{
    static readonly TimeSpan PresentTimeout = TimeSpan.FromSeconds(2);
    static readonly TimeSpan FallbackRemoveDelay = TimeSpan.FromMinutes(2);

    readonly ILogger<AppleAirPlayPlatform> logger;
    readonly RefCountedWork backgroundWork;
    readonly Lazy<string> deviceName;
    IDisposable? audioSession;


    public AppleAirPlayPlatform(ILogger<AppleAirPlayPlatform> logger)
    {
        this.logger = logger;
        this.backgroundWork = new RefCountedWork(this.BeginAudioSession, this.EndAudioSession, logger);

        // UIDevice is main-thread only. From iOS 16 it returns the model ("iPhone") unless the app has the
        // com.apple.developer.device-information.user-assigned-device-name entitlement.
        this.deviceName = new Lazy<string>(() => AppleMainThread.Get(() => UIDevice.CurrentDevice.Name));
    }


    public AirPlaySenderCapabilities SenderCapabilities =>
        AirPlaySenderCapabilities.AudioStreaming |
        AirPlaySenderCapabilities.SystemRoutePicker |
        AirPlaySenderCapabilities.RemoteCommands |
        AirPlaySenderCapabilities.Pairing;


    public AirPlayReceiverCapabilities ReceiverCapabilities =>
#if MACCATALYST
        AirPlayReceiverCapabilities.AudioReceiving |
        AirPlayReceiverCapabilities.AutomaticPlayback |
        AirPlayReceiverCapabilities.BackgroundReceiving |
        AirPlayReceiverCapabilities.RemoteCommands;
#else
        AirPlayReceiverCapabilities.None;
#endif


    public string DeviceName => this.deviceName.Value;


    public Task<AccessState> RequestSenderAccess(bool systemAudio, CancellationToken ct)
    {
        if (systemAudio)
            return Task.FromResult(AccessState.NotSupported);

        return LocalNetworkProbe.Run(this.logger, ct);
    }


    public Task<AccessState> RequestReceiverAccess(CancellationToken ct)
    {
#if MACCATALYST
        return LocalNetworkProbe.Run(this.logger, ct);
#else
        return Task.FromResult(AccessState.NotSupported);
#endif
    }


    public IAudioOutput? CreateAudioOutput()
    {
#if MACCATALYST
        return new AvAudioEngineOutput(this.logger);
#else
        return null;
#endif
    }


    public ISystemAudioCapture? CreateSystemAudioCapture() => null;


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

        // the picker never said it presented - take the invisible view out again rather than leave it behind
        this.logger.RoutePickerNotPresented(PresentTimeout);
        await AppleMainThread.Run(() => picker.RemoveFromSuperview()).ConfigureAwait(false);
    }


    AVRoutePickerView PresentPicker(TaskCompletionSource presented)
    {
        var window = FindWindow() ?? throw new AirPlayException("There is no foreground window to present the AirPlay route picker from");

        // invisible, but laid out where an iPad / Catalyst popover can anchor to it (top centre)
        var bounds = window.Bounds;
        var top = window.SafeAreaInsets.Top;
        var picker = new AVRoutePickerView(new CGRect(bounds.Width / 2 - 22, top, 44, 44))
        {
            Alpha = 0
        };
        var pickerDelegate = new PickerDelegate(this.logger, presented);
        picker.Delegate = pickerDelegate;
        window.AddSubview(picker);
        picker.LayoutIfNeeded();

        var button = FindButton(picker);
        if (button == null)
        {
            picker.RemoveFromSuperview();
            throw new AirPlayException("AVRoutePickerView has no button to trigger on this OS version");
        }

        button.SendActionForControlEvents(UIControlEvent.TouchUpInside);

        // removed when the picker dismisses; this is only the backstop if that callback never comes
        _ = Task.Delay(FallbackRemoveDelay).ContinueWith(
            _ => AppleMainThread.Run(() => picker.RemoveFromSuperview()),
            TaskScheduler.Default
        );
        return picker;
    }


    static UIWindow? FindWindow()
    {
        var scenes = UIApplication.SharedApplication.ConnectedScenes
            .ToArray()
            .OfType<UIWindowScene>()
            .OrderBy(x => x.ActivationState == UISceneActivationState.ForegroundActive ? 0 : 1)
            .Where(x => x.ActivationState is UISceneActivationState.ForegroundActive or UISceneActivationState.ForegroundInactive)
            .ToList();

        return scenes
            .Select(x => x.KeyWindow ?? x.Windows.FirstOrDefault(w => w.IsKeyWindow) ?? x.Windows.FirstOrDefault())
            .FirstOrDefault(x => x != null);
    }


    static UIButton? FindButton(UIView view)
    {
        if (view is UIButton button)
            return button;

        return view.Subviews
            .Select(FindButton)
            .FirstOrDefault(x => x != null);
    }


    public bool IsSystemRouteAirPlay
    {
        get
        {
            var airPlay = AVAudioSession.PortAirPlay.ToString();
            return AVAudioSession
                .SharedInstance()
                .CurrentRoute
                .Outputs
                .Any(x => x.PortType?.ToString() == airPlay);
        }
    }


    /// <remarks>
    /// Holds the Playback audio session active. That makes AirPlay routing and the lock screen behave, but it
    /// does not by itself keep a silent app running in the background on iOS - the app has to be playing audio
    /// (and declare the <c>audio</c> background mode) for that.
    /// </remarks>
    public IDisposable BeginBackgroundWork(AirPlayBackgroundWork work) => this.backgroundWork.Acquire(work);


    void BeginAudioSession() => this.audioSession = AppleAudioSession.Acquire(this.logger);


    void EndAudioSession()
    {
        this.audioSession?.Dispose();
        this.audioSession = null;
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
