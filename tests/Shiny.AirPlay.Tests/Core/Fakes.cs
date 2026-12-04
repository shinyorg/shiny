using System.Runtime.CompilerServices;
using Shiny.AirPlay.Infrastructure;
using Shiny.Net.Discovery;

namespace Shiny.AirPlay.Tests.Core;


sealed class FakeMdns : IMdnsManager
{
    public List<MdnsServiceRegistration> Published { get; } = new();

    public async IAsyncEnumerable<MdnsBrowseResult> Browse(MdnsBrowseConfig config, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
        yield break;
    }

    public Task<MdnsService?> Resolve(string instanceName, string serviceType, TimeSpan? timeout = null, CancellationToken ct = default)
        => Task.FromResult<MdnsService?>(null);

    public Task<IMdnsPublication> Publish(MdnsServiceRegistration registration, CancellationToken ct = default)
    {
        this.Published.Add(registration);
        return Task.FromResult<IMdnsPublication>(new Publication(registration));
    }

    sealed class Publication(MdnsServiceRegistration r) : IMdnsPublication
    {
        public string InstanceName => r.InstanceName;
        public string ServiceType => r.ServiceType;
        public string Domain => r.Domain;
        public int Port => r.Port;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}


sealed class FakePlatform : IAirPlayPlatform
{
    public AirPlaySenderCapabilities SenderCapabilities { get; set; } = AirPlaySenderCapabilities.AudioStreaming | AirPlaySenderCapabilities.Pairing | AirPlaySenderCapabilities.RemoteCommands;
    public AirPlayReceiverCapabilities ReceiverCapabilities { get; set; } = AirPlayReceiverCapabilities.AudioReceiving;
    public string DeviceName => "Test Host";
    public bool IsSystemRouteAirPlay => false;
    public int BackgroundWorkHeld;
    public Func<ISystemAudioCapture?> CaptureFactory { get; set; } = () => null;

    public Task<AccessState> RequestSenderAccess(bool systemAudio, CancellationToken ct) => Task.FromResult(AccessState.Available);
    public Task<AccessState> RequestReceiverAccess(CancellationToken ct) => Task.FromResult(AccessState.Available);
    public IAudioOutput? CreateAudioOutput() => null;
    public ISystemAudioCapture? CreateSystemAudioCapture() => this.CaptureFactory();
    public Task ShowSystemRoutePicker(CancellationToken ct) => throw new AirPlayNotSupportedException("no");

    public IDisposable BeginBackgroundWork(AirPlayBackgroundWork work)
    {
        Interlocked.Increment(ref this.BackgroundWorkHeld);
        return new Release(this);
    }

    sealed class Release(FakePlatform p) : IDisposable
    {
        int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.done, 1) == 0)
                Interlocked.Decrement(ref p.BackgroundWorkHeld);
        }
    }
}


sealed class MemoryCredentialStore : IAirPlayCredentialStore
{
    AirPlayControllerIdentity? identity;
    readonly Dictionary<string, AirPlayPairingCredentials> devices = new();

    public Task<AirPlayControllerIdentity> GetOrCreateIdentity(CancellationToken ct = default)
    {
        if (this.identity == null)
        {
            var seed = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            this.identity = new AirPlayControllerIdentity("TEST", Shiny.AirPlay.Protocol.Crypto.Ed25519.PublicKeyFromSeed(seed), seed);
        }
        return Task.FromResult(this.identity);
    }

    public Task<AirPlayPairingCredentials?> Get(string deviceId, CancellationToken ct = default)
        => Task.FromResult(this.devices.TryGetValue(deviceId, out var c) ? c : null);

    public Task Set(AirPlayPairingCredentials credentials, CancellationToken ct = default)
    {
        this.devices[credentials.DeviceId] = credentials;
        return Task.CompletedTask;
    }

    public Task Remove(string deviceId, CancellationToken ct = default)
    {
        this.devices.Remove(deviceId);
        return Task.CompletedTask;
    }
}
