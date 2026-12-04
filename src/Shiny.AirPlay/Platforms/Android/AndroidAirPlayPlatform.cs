using Android;
using Android.Content;
using Android.Net.Wifi;
using Android.OS;
using Android.Provider;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// Android: AudioTrack output, AudioPlaybackCapture (Android 10+) for system audio, and a reference counted
/// foreground service plus Wi-Fi and wake locks while anything is streaming or receiving.
/// </summary>
internal sealed class AndroidAirPlayPlatform : IAirPlayPlatform
{
    // string constants rather than Manifest.Permission members, which are annotated with the API level they arrived in
    const string PostNotifications = "android.permission.POST_NOTIFICATIONS";
    const string ForegroundService = "android.permission.FOREGROUND_SERVICE";
    const string ForegroundServiceMediaPlayback = "android.permission.FOREGROUND_SERVICE_MEDIA_PLAYBACK";
    const string ForegroundServiceMediaProjection = "android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION";
    const string LockTag = "shiny:airplay";
    static readonly TimeSpan ForegroundTimeout = TimeSpan.FromSeconds(10);

    readonly ILogger logger;
    readonly object sync = new();
    int sending;
    int capturing;
    int receiving;
    WifiManager.WifiLock? wifiLock;
    PowerManager.WakeLock? wakeLock;


    public AndroidAirPlayPlatform(AndroidPlatform platform, ILogger<AndroidAirPlayPlatform> logger)
    {
        this.Platform = platform;
        this.logger = logger;
    }


    internal AndroidPlatform Platform { get; }
    internal ILogger Logger => this.logger;


    public AirPlaySenderCapabilities SenderCapabilities
    {
        get
        {
            var caps = AirPlaySenderCapabilities.AudioStreaming
                | AirPlaySenderCapabilities.RemoteCommands
                | AirPlaySenderCapabilities.Pairing;

            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                caps |= AirPlaySenderCapabilities.SystemAudioCapture;

            return caps;
        }
    }


    public AirPlayReceiverCapabilities ReceiverCapabilities =>
        AirPlayReceiverCapabilities.AudioReceiving
        | AirPlayReceiverCapabilities.AutomaticPlayback
        | AirPlayReceiverCapabilities.BackgroundReceiving
        | AirPlayReceiverCapabilities.RemoteCommands;


    public string DeviceName
    {
        get
        {
            string? name = null;
            try
            {
                // the name the user gave the device in Settings > About phone (API 25+)
                name = Settings.Global.GetString(this.Platform.AppContext.ContentResolver, Settings.Global.DeviceName);
            }
            catch (Exception ex)
            {
                this.logger.DeviceNameUnavailable(ex);
            }

            if (String.IsNullOrWhiteSpace(name))
                name = FallbackDeviceName();

            return name.Trim();
        }
    }


    static string FallbackDeviceName()
    {
        var manufacturer = Build.Manufacturer ?? String.Empty;
        var model = Build.Model ?? String.Empty;

        // many models already carry the brand ("Google Pixel 8" would read "Google Google Pixel 8")
        if (model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase))
            return model.Length > 0 ? model : "Android";

        var name = $"{manufacturer} {model}".Trim();
        return name.Length > 0 ? name : "Android";
    }


    public async Task<AccessState> RequestSenderAccess(bool systemAudio, CancellationToken ct)
    {
        if (systemAudio && !OperatingSystem.IsAndroidVersionAtLeast(29))
            return AccessState.NotSupported;

        if (!this.HasManifestEntries(systemAudio))
            return AccessState.NotSetup;

        var request = new List<string>();
        if (systemAudio)
            request.Add(Manifest.Permission.RecordAudio);   // AudioPlaybackCapture runs through AudioRecord

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            request.Add(PostNotifications);                 // the foreground service notification

        if (request.Count == 0)
            return AccessState.Available;

        var result = await this.Platform.RequestPermissions(ct, request.ToArray()).ConfigureAwait(false);
        if (systemAudio && !result.IsGranted(Manifest.Permission.RecordAudio))
            return AccessState.Denied;

        // streaming still works without the notification permission - the service's notification is just hidden
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !result.IsGranted(PostNotifications))
            return AccessState.Restricted;

        return AccessState.Available;
    }


    public async Task<AccessState> RequestReceiverAccess(CancellationToken ct)
    {
        if (!this.HasManifestEntries(false))
            return AccessState.NotSetup;

        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return AccessState.Available;

        var result = await this.Platform.RequestPermissions(ct, PostNotifications).ConfigureAwait(false);
        return result.IsGranted(PostNotifications) ? AccessState.Available : AccessState.Restricted;
    }


    bool HasManifestEntries(bool systemAudio)
    {
        var required = new List<string>
        {
            Manifest.Permission.Internet,
            ForegroundService
        };
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            required.Add(ForegroundServiceMediaPlayback);

        if (systemAudio)
        {
            required.Add(Manifest.Permission.RecordAudio);
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                required.Add(ForegroundServiceMediaProjection);
        }

        var missing = required.Where(x => !this.Platform.IsInManifest(x)).ToList();
        if (missing.Count > 0)
            this.logger.MissingManifestEntries(String.Join(", ", missing));

        return missing.Count == 0;
    }


    public IAudioOutput? CreateAudioOutput() => new AudioTrackOutput(this.Platform, this.logger);


    public ISystemAudioCapture? CreateSystemAudioCapture()
        => OperatingSystem.IsAndroidVersionAtLeast(29)
            ? new PlaybackCaptureSource(this, this.logger)
            : null;


    public Task ShowSystemRoutePicker(CancellationToken ct)
        => throw new AirPlayNotSupportedException("Android has no system AirPlay route picker - discover devices with IAirPlaySender instead");


    public bool IsSystemRouteAirPlay => false;


    public IDisposable BeginBackgroundWork(AirPlayBackgroundWork work)
    {
        var handle = this.Acquire(work);
        this.SyncForegroundService();
        return handle;
    }


    /// <summary>
    /// <see cref="BeginBackgroundWork"/>, but waits until the foreground service runs with the matching type -
    /// the system audio capture needs the mediaProjection type in place before <c>getMediaProjection</c>.
    /// </summary>
    internal async Task<IDisposable> BeginBackgroundWorkAsync(AirPlayBackgroundWork work, CancellationToken ct)
    {
        var handle = this.Acquire(work);
        try
        {
            await AirPlayForegroundService
                .Sync(this)
                .WaitAsync(ForegroundTimeout, ct)
                .ConfigureAwait(false);

            return handle;
        }
        catch (TimeoutException ex)
        {
            handle.Dispose();
            throw new AirPlayException("The AirPlay foreground service did not reach the foreground. Check FOREGROUND_SERVICE and its media type permissions in the manifest", ex);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }


    internal void SyncForegroundService()
        => AirPlayForegroundService
            .Sync(this)
            .ContinueWith(
                t => this.logger.ForegroundServiceStartFailed(t.Exception!.GetBaseException()),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );


    internal AirPlayForegroundState GetForegroundState()
    {
        lock (this.sync)
            return AirPlayForegroundState.Create(this.sending, this.capturing, this.receiving);
    }


    WorkHandle Acquire(AirPlayBackgroundWork work)
    {
        int held;
        lock (this.sync)
        {
            held = this.Change(work, 1);
            if (held == 1)
                this.AcquireLocks();
        }
        this.logger.BackgroundWorkStarted(work.ToString(), held);
        return new WorkHandle(this, work);
    }


    void Release(AirPlayBackgroundWork work)
    {
        int held;
        lock (this.sync)
        {
            held = this.Change(work, -1);
            if (held == 0)
                this.ReleaseLocks();
        }
        this.logger.BackgroundWorkEnded(work.ToString(), held);
        this.SyncForegroundService();
    }


    // returns the total number of handles held afterwards
    int Change(AirPlayBackgroundWork work, int delta)
    {
        switch (work)
        {
            case AirPlayBackgroundWork.Sending:
                this.sending += delta;
                break;

            case AirPlayBackgroundWork.SystemAudioCapture:
                this.capturing += delta;
                break;

            default:
                this.receiving += delta;
                break;
        }
        return this.sending + this.capturing + this.receiving;
    }


    void AcquireLocks()
    {
        try
        {
            this.wifiLock ??= this.CreateWifiLock();
            this.wifiLock?.Acquire();
        }
        catch (Exception ex)
        {
            this.logger.LockFailed("Wi-Fi", ex);
        }

        try
        {
            this.wakeLock ??= this.CreateWakeLock();
            this.wakeLock?.Acquire();
        }
        catch (Exception ex)
        {
            this.logger.LockFailed("wake", ex);
        }
    }


    void ReleaseLocks()
    {
        try
        {
            if (this.wifiLock?.IsHeld == true)
                this.wifiLock.Release();
        }
        catch (Exception ex)
        {
            this.logger.LockFailed("Wi-Fi", ex);
        }

        try
        {
            if (this.wakeLock?.IsHeld == true)
                this.wakeLock.Release();
        }
        catch (Exception ex)
        {
            this.logger.LockFailed("wake", ex);
        }
    }


    WifiManager.WifiLock? CreateWifiLock()
    {
        var wifi = this.Platform.AppContext.GetSystemService(Context.WifiService) as WifiManager;
        if (wifi == null)
            return null;

        // low latency keeps the radio out of power save between packets, which is what stops RTP audio stuttering
        WifiManager.WifiLock? created;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            created = wifi.CreateWifiLock(Android.Net.WifiMode.FullLowLatency, LockTag);
        }
        else
        {
            created = wifi.CreateWifiLock(Android.Net.WifiMode.FullHighPerf, LockTag);
        }
        created?.SetReferenceCounted(false);
        return created;
    }


    PowerManager.WakeLock? CreateWakeLock()
    {
        var power = this.Platform.AppContext.GetSystemService(Context.PowerService) as PowerManager;
        var created = power?.NewWakeLock(WakeLockFlags.Partial, LockTag);
        created?.SetReferenceCounted(false);
        return created;
    }


    sealed class WorkHandle(AndroidAirPlayPlatform owner, AirPlayBackgroundWork work) : IDisposable
    {
        int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0)
                owner.Release(work);
        }
    }
}
