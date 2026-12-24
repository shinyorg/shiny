using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Windows.Networking.PushNotifications;

namespace Shiny.Push;


public class PushManager(
    IServiceProvider services,
    [FromKeyedServices(StoreKeys.Default)] IKeyValueStore store,
    ILogger<PushManager> logger,
    IPushProvider? provider = null
) : IPushManager, IShinyStartupTask
{
    readonly IServiceProvider services = services;
    readonly IKeyValueStore store = store;
    readonly ILogger logger = logger;
    readonly IPushProvider? provider = provider;
    PushNotificationChannel? channel;

    static string Key(string prop) => $"Shiny.Push.PushManager.{prop}";

    public IPushTagSupport? Tags => this.provider as IPushTagSupport;


    string? regToken = store.Get<string>(Key(nameof(RegistrationToken)));
    public string? RegistrationToken
    {
        get => this.regToken;
        set
        {
            if (this.regToken != value)
            {
                this.regToken = value;
                this.store.SetOrRemove(Key(nameof(RegistrationToken)), value);
            }
        }
    }


    string? nativeToken = store.Get<string>(Key(nameof(NativeRegistrationToken)));
    public string? NativeRegistrationToken
    {
        get => this.nativeToken;
        set
        {
            if (this.nativeToken != value)
            {
                this.nativeToken = value;
                this.store.SetOrRemove(Key(nameof(NativeRegistrationToken)), value);
            }
        }
    }


    /// <summary>
    /// The push channel lives only as long as the process, and WNS channel URIs expire - so a device that was registered
    /// opens its channel again at startup, which also hands a changed URI to the provider and OnNewToken.
    /// </summary>
    public void Start()
    {
        if (this.RegistrationToken.IsEmpty())
            return;

        this.DoRequestAccess(true, default).ContinueWith(x =>
        {
            if (x.Exception != null)
                this.logger.LogWarning(x.Exception, "Failed to restart push");
            // Unknown: unregistered while the reopen waited its turn
            else if (x.Result.Status != AccessState.Available && x.Result.Status != AccessState.Unknown)
                this.logger.LogWarning("Push could not be restarted - " + x.Result.Status);
        });
    }


    public Task<AccessState> GetCurrentAccess()
        => Task.FromResult(this.channel == null ? AccessState.Unknown : AccessState.Available);


    // RequestAccess (including the startup reopen) and UnRegister run one at a time - an unregister that overtook the
    // startup reopen was undone when the reopen registered the device again
    readonly SemaphoreSlim semaphore = new(1, 1);

    public Task<PushAccessState> RequestAccess(CancellationToken cancelToken = default)
        => this.DoRequestAccess(false, cancelToken);


    async Task<PushAccessState> DoRequestAccess(bool restart, CancellationToken cancelToken)
    {
        await this.semaphore.WaitAsync(cancelToken).ConfigureAwait(false);
        try
        {
            // the startup reopen only re-registers a device that is still registered
            if (restart && this.RegistrationToken.IsEmpty())
                return new PushAccessState(AccessState.Unknown, null);

            PushNotificationChannel newChannel;
            try
            {
                newChannel = await PushNotificationChannelManager
                    .GetDefault()
                    .CreatePushNotificationChannelForApplicationAsync()
                    .AsTask(cancelToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to create push notification channel");
                return new PushAccessState(AccessState.Denied, null);
            }

            // each call hands back a new channel object - the previous one is unhooked (not closed: it is the same
            // channel, and Close would invalidate it) so a push isn't dispatched once per RequestAccess
            if (this.channel != null)
                this.channel.PushNotificationReceived -= this.OnPushReceived;

            this.channel = newChannel;
            this.channel.PushNotificationReceived += this.OnPushReceived;

            var nativeToken = this.channel.Uri;
            var regToken = nativeToken;

            if (this.provider != null)
                regToken = await this.provider.Register(nativeToken).ConfigureAwait(false);

            if (this.RegistrationToken != regToken)
            {
                this.NativeRegistrationToken = nativeToken;
                this.RegistrationToken = regToken;

                await this.services
                    .RunDelegates<IPushDelegate>(
                        x => x.OnNewToken(regToken),
                        this.logger
                    )
                    .ConfigureAwait(false);
            }

            return new PushAccessState(AccessState.Available, this.RegistrationToken);
        }
        finally
        {
            this.semaphore.Release();
        }
    }


    public async Task UnRegister()
    {
        await this.semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            // the channel only exists once this process opened it - a device registered in an earlier run (whose
            // startup reopen failed) still has a stored token and a provider registration to remove
            var oldToken = this.RegistrationToken;
            if (this.channel == null && oldToken == null && this.NativeRegistrationToken == null)
                return;

            if (this.channel != null)
            {
                this.channel.PushNotificationReceived -= this.OnPushReceived;
                this.channel.Close();
                this.channel = null;
            }

            if (this.provider != null)
                await this.provider.UnRegister().ConfigureAwait(false);

            this.RegistrationToken = null;
            this.NativeRegistrationToken = null;

            if (oldToken != null)
            {
                await this.services
                    .RunDelegates<IPushDelegate>(
                        x => x.OnUnRegistered(oldToken),
                        this.logger
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            this.semaphore.Release();
        }
    }


    void OnPushReceived(PushNotificationChannel sender, PushNotificationReceivedEventArgs args)
    {
        try
        {
            var data = new Dictionary<string, string>();
            Notification? notification = null;
            string? content = null;

            switch (args.NotificationType)
            {
                case PushNotificationType.Toast:
                    content = args.ToastNotification?.Content?.GetXml();
                    notification = new Notification(null, content);
                    break;

                case PushNotificationType.Tile:
                    content = args.TileNotification?.Content?.GetXml();
                    break;

                case PushNotificationType.Badge:
                    content = args.BadgeNotification?.Content?.GetXml();
                    break;

                case PushNotificationType.Raw:
                    content = args.RawNotification?.Content;
                    break;
            }

            if (content != null)
                data["content"] = content;

            data["type"] = args.NotificationType.ToString();

            var push = new PushNotification(data, notification);
            _ = this.Dispatch(push);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error handling push notification");
        }
    }


    // an IPushMessageHandler that claims the push keeps it from the push delegates
    async Task Dispatch(PushNotification push)
    {
        try
        {
            if (await this.services.TryClaim(push, this.logger).ConfigureAwait(false))
                return;

            await this.services
                .RunDelegates<IPushDelegate>(
                    x => x.OnReceived(push),
                    this.logger
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error handling push notification");
        }
    }
}
