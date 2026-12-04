using System.Buffers.Binary;
using Shiny.AirPlay;

namespace Sample.Shared.Maui.Pages.AirPlay;


[ShellMap<AirPlayPage>("airplay")]
public partial class AirPlayViewModel(
    IAirPlaySender sender,
    IAirPlayReceiver receiver,
    IDispatcher dispatcher
) : ObservableObject, IDisposable
{
    CancellationTokenSource? discoverCts;
    CancellationTokenSource? toneCts;
    IAirPlayAudioSession? session;
    IAirPlayReceiverHost? host;

    public ObservableCollection<AirPlayDeviceItem> Devices { get; } = new();

    [ObservableProperty] string senderCapabilities = String.Empty;
    [ObservableProperty] string receiverCapabilities = String.Empty;
    [ObservableProperty] string status = "Idle";
    [ObservableProperty] bool isDiscovering;
    [ObservableProperty] bool isBusy;
    [ObservableProperty] AirPlayDeviceItem? selectedDevice;
    [ObservableProperty] double volume = 0.4;
    [ObservableProperty] string receiverName = "Shiny Sample";
    [ObservableProperty] string receiverStatus = "Stopped";
    [ObservableProperty] string nowPlaying = String.Empty;

    // the page only offers what this platform actually supports - see the capability flags
    public bool CanSystemAudio => sender.Capabilities.HasFlag(AirPlaySenderCapabilities.SystemAudioCapture);
    public bool CanRoutePicker => sender.Capabilities.HasFlag(AirPlaySenderCapabilities.SystemRoutePicker);
    public bool CanReceive => receiver.Capabilities.HasFlag(AirPlayReceiverCapabilities.AudioReceiving);

    public bool IsConnected => this.session != null;
    public bool IsNotConnected => this.session == null;
    public bool IsStreaming => this.toneCts != null || (this.session?.IsStreamingSystemAudio ?? false);
    public bool IsReceiving => this.host != null;
    public bool IsNotReceiving => this.host == null;


    [RelayCommand]
    void Load()
    {
        this.SenderCapabilities = sender.Capabilities.ToString();
        this.ReceiverCapabilities = receiver.Capabilities == AirPlayReceiverCapabilities.None
            ? "None - this platform cannot act as an AirPlay receiver"
            : receiver.Capabilities.ToString();

        if (!this.IsDiscovering)
            _ = this.Discover();
    }


    async Task Discover()
    {
        this.discoverCts = new CancellationTokenSource();
        this.IsDiscovering = true;
        try
        {
            await sender.RequestAccess(ct: this.discoverCts.Token);
            await foreach (var change in sender.Discover(this.discoverCts.Token))
                dispatcher.Dispatch(() => this.Apply(change));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.Status = $"Discovery failed - {ex.Message}";
        }
        finally
        {
            this.IsDiscovering = false;
        }
    }


    void Apply(AirPlayDeviceChange change)
    {
        var existing = this.Devices.FirstOrDefault(x => x.Device.Id == change.Device.Id);
        if (existing != null)
            this.Devices.Remove(existing);

        if (change.Type != AirPlayDeviceChangeType.Disappeared)
            this.Devices.Add(new AirPlayDeviceItem(change.Device));
    }


    [RelayCommand]
    async Task Connect()
    {
        if (this.SelectedDevice == null)
        {
            this.Status = "Pick a device first";
            return;
        }

        var device = this.SelectedDevice.Device;
        this.IsBusy = true;
        try
        {
            this.Status = $"Connecting to {device.Name}...";
            try
            {
                this.session = await sender.Connect(device, new AirPlayConnectOptions { Volume = this.Volume });
            }
            catch (AirPlayPairingRequiredException)
            {
                // an Apple TV set to require a code - it is now showing the PIN
                await sender.Pair(device, _ => Shell.Current.DisplayPromptAsync("AirPlay", $"Enter the code shown on {device.Name}", keyboard: Keyboard.Numeric));
                this.session = await sender.Connect(device, new AirPlayConnectOptions { Volume = this.Volume });
            }

            this.session.StateChanged += (_, state) => dispatcher.Dispatch(() =>
            {
                this.Status = $"{device.Name}: {state}";
                if (state is AirPlaySessionState.Disconnected or AirPlaySessionState.Faulted)
                    this.ClearSession();
            });
            this.session.RemoteCommand += (_, command) => dispatcher.Dispatch(() => this.Status = $"{device.Name} remote: {command}");
            this.Status = $"Connected to {device.Name} over {this.session.Protocol} ({this.session.Latency.TotalSeconds:0.0}s latency)";
        }
        catch (AirPlayAccessDeniedException ex)
        {
            this.Status = ex.Message;
        }
        catch (Exception ex)
        {
            this.Status = $"Connect failed - {ex.Message}";
        }
        finally
        {
            this.IsBusy = false;
            this.RaiseSessionChanged();
        }
    }


    [RelayCommand]
    async Task PlayTone()
    {
        if (this.session == null || this.toneCts != null)
            return;

        var session = this.session;
        this.toneCts = new CancellationTokenSource();
        var ct = this.toneCts.Token;
        this.RaiseSessionChanged();

        await session.SetMetadata(new AirPlayMetadata { Title = "Test Tone (440 Hz)", Artist = "Shiny AirPlay Sample" });
        _ = Task.Run(async () =>
        {
            // PCM is always 44.1 kHz, 16-bit, stereo - Write paces itself in real time
            var frame = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await session.Write(Tone(frame, 4410), ct);
                    frame += 4410;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                dispatcher.Dispatch(() => this.Status = $"Streaming stopped - {ex.Message}");
            }
        });
    }


    [RelayCommand]
    async Task StartSystemAudio()
    {
        if (this.session == null)
            return;

        try
        {
            var access = await sender.RequestAccess(systemAudio: true);
            if (access == AccessState.Denied)
            {
                this.Status = "System audio permission was denied";
                return;
            }
            this.StopToneCore();
            await this.session.StartSystemAudio();
            this.Status = "Streaming this device's audio";
        }
        catch (Exception ex)
        {
            this.Status = $"System audio failed - {ex.Message}";
        }
        this.RaiseSessionChanged();
    }


    [RelayCommand]
    async Task StopStreaming()
    {
        this.StopToneCore();
        if (this.session?.IsStreamingSystemAudio ?? false)
            await this.session.StopSystemAudio();

        if (this.session != null)
            await this.session.Flush();

        this.RaiseSessionChanged();
    }


    partial void OnVolumeChanged(double value)
    {
        if (this.session != null)
            _ = this.session.SetVolume(value);
    }


    [RelayCommand]
    async Task Disconnect()
    {
        this.StopToneCore();
        var s = this.session;
        this.ClearSession();
        if (s != null)
            await s.DisposeAsync();

        this.Status = "Disconnected";
    }


    [RelayCommand]
    async Task ShowRoutePicker()
    {
        try
        {
            await sender.ShowSystemRoutePicker();
        }
        catch (Exception ex)
        {
            this.Status = ex.Message;
        }
    }


    [RelayCommand]
    async Task ToggleReceiver()
    {
        if (this.host != null)
        {
            await this.host.DisposeAsync();
            this.host = null;
            this.ReceiverStatus = "Stopped";
            this.NowPlaying = String.Empty;
            this.RaiseReceiverChanged();
            return;
        }

        try
        {
            await receiver.RequestAccess();
            var playback = receiver.Capabilities.HasFlag(AirPlayReceiverCapabilities.AutomaticPlayback)
                ? AirPlayPlaybackMode.Automatic
                : AirPlayPlaybackMode.Manual;

            this.host = await receiver.Start(new AirPlayReceiverOptions(this.ReceiverName) { Playback = playback });
            this.ReceiverStatus = $"Advertising as '{this.host.Name}' - pick it from AirPlay on an iPhone or Mac";
            this.host.SessionStarted += (_, s) =>
            {
                dispatcher.Dispatch(() => this.ReceiverStatus = $"Receiving from {s.SenderName ?? s.SenderAddress.ToString()}");
                s.MetadataChanged += (_, m) => dispatcher.Dispatch(() => this.NowPlaying = $"{m.Title} - {m.Artist}");
                s.VolumeChanged += (_, v) => dispatcher.Dispatch(() => this.ReceiverStatus = $"Receiving - volume {v:P0}");
            };
            this.host.SessionEnded += (_, _) => dispatcher.Dispatch(() =>
            {
                this.ReceiverStatus = $"Advertising as '{this.host?.Name}'";
                this.NowPlaying = String.Empty;
            });
        }
        catch (Exception ex)
        {
            this.ReceiverStatus = $"Could not start - {ex.Message}";
        }
        this.RaiseReceiverChanged();
    }


    void StopToneCore()
    {
        this.toneCts?.Cancel();
        this.toneCts?.Dispose();
        this.toneCts = null;
    }


    void ClearSession()
    {
        this.StopToneCore();
        this.session = null;
        this.RaiseSessionChanged();
    }


    void RaiseSessionChanged()
    {
        this.OnPropertyChanged(nameof(this.IsConnected));
        this.OnPropertyChanged(nameof(this.IsNotConnected));
        this.OnPropertyChanged(nameof(this.IsStreaming));
    }


    void RaiseReceiverChanged()
    {
        this.OnPropertyChanged(nameof(this.IsReceiving));
        this.OnPropertyChanged(nameof(this.IsNotReceiving));
    }


    static byte[] Tone(int start, int frames)
    {
        var pcm = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            var v = (short)(Math.Sin(2 * Math.PI * 440 * (start + i) / 44100.0) * 6000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), v);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2), v);
        }
        return pcm;
    }


    public void Dispose()
    {
        this.discoverCts?.Cancel();
        this.StopToneCore();
        _ = this.session?.DisposeAsync().AsTask();
        _ = this.host?.DisposeAsync().AsTask();
    }
}


public record AirPlayDeviceItem(AirPlayDevice Device)
{
    public string Display => $"{this.Device.Name}  ({this.Device.Model ?? "unknown"}{(this.Device.SupportsAudio ? "" : ", no audio")}{(this.Device.Pairing == AirPlayPairingRequirement.None ? "" : $", {this.Device.Pairing} pairing")})";
}
