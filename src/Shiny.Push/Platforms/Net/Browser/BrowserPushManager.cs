using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Shiny.Extensions.Stores;

namespace Shiny.Push;


/// <summary>
/// Blazor WebAssembly <see cref="IPushManager"/> backed by the Web Push API and a service worker.
/// </summary>
public class BrowserPushManager(
    IJSRuntime jsRuntime,
    WebPushOptions options,
    IServiceProvider services,
    [FromKeyedServices(StoreKeys.Default)] IKeyValueStore store,
    ILogger<BrowserPushManager> logger
) : IPushManager, IShinyStartupTask, IAsyncDisposable
{
    IJSObjectReference? module;
    DotNetObjectReference<BrowserPushManager>? selfRef;

    // keeps the key from when this lived in Shiny.Push.Blazor so existing subscriptions survive the move
    static string Key(string prop) => $"Shiny.Push.Blazor.PushManager.{prop}";

    public IPushTagSupport? Tags => null;


    string? registrationToken = store.Get<string>(Key(nameof(RegistrationToken)));
    public string? RegistrationToken
    {
        get => this.registrationToken;
        set
        {
            if (this.registrationToken != value)
            {
                this.registrationToken = value;
                store.SetOrRemove(Key(nameof(RegistrationToken)), value);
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
                store.SetOrRemove(Key(nameof(NativeRegistrationToken)), value);
            }
        }
    }


    async Task<IJSObjectReference> GetModule()
    {
        this.module ??= await jsRuntime
            .InvokeAsync<IJSObjectReference>("import", "./_content/Shiny.Push/push.js")
            .ConfigureAwait(false);

        return this.module;
    }


    /// <summary>
    /// A device subscribed in an earlier session listens for the service worker from startup (call <c>UseShiny()</c>),
    /// so pushes and notification clicks reach the delegates without RequestAccess being called again - including the
    /// click that opened the app. A subscription the browser renewed while no page was open is reported to OnNewToken.
    /// </summary>
    public void Start()
    {
        if (this.RegistrationToken.IsEmpty())
            return;

        _ = this.AttachAsync();
    }


    async Task AttachAsync()
    {
        try
        {
            var mod = await this.GetModule().ConfigureAwait(false);
            this.selfRef ??= DotNetObjectReference.Create(this);

            var json = await mod
                .InvokeAsync<JsonElement>(
                    "attach",
                    options.VapidPublicKey,
                    options.ServiceWorkerPath,
                    this.selfRef
                )
                .ConfigureAwait(false);
            var result = ReadResult(json);

            if (result?.Subscription != null && result.Endpoint != null && result.Subscription != this.RegistrationToken)
                await this.OnSubscriptionChanged(result.Subscription, result.Endpoint).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to attach to the push service worker");
        }
    }


    public async Task<AccessState> GetCurrentAccess()
    {
        var mod = await this.GetModule().ConfigureAwait(false);
        var state = await mod.InvokeAsync<string>("getPermission").ConfigureAwait(false);
        return MapPermission(state);
    }


    public async Task<PushAccessState> RequestAccess(CancellationToken cancelToken = default)
    {
        var mod = await this.GetModule().ConfigureAwait(false);
        this.selfRef ??= DotNetObjectReference.Create(this);

        var json = await mod
            .InvokeAsync<JsonElement>(
                "subscribe",
                cancelToken,
                options.VapidPublicKey,
                options.ServiceWorkerPath,
                this.selfRef
            )
            .ConfigureAwait(false);
        var result = ReadResult(json);

        if (result == null)
            return new PushAccessState(AccessState.NotSupported, null);

        var access = MapPermission(result.Permission);
        if (access != AccessState.Available || result.Subscription == null)
            return new PushAccessState(access, null);

        if (this.RegistrationToken != result.Subscription)
        {
            this.NativeRegistrationToken = result.Endpoint;
            this.RegistrationToken = result.Subscription;

            await services
                .RunDelegates<IPushDelegate>(
                    x => x.OnNewToken(result.Subscription),
                    logger
                )
                .ConfigureAwait(false);
        }

        return new PushAccessState(AccessState.Available, this.RegistrationToken);
    }


    public async Task UnRegister()
    {
        if (this.RegistrationToken == null)
            return;

        var oldToken = this.RegistrationToken;
        var mod = await this.GetModule().ConfigureAwait(false);
        await mod.InvokeVoidAsync("unsubscribe").ConfigureAwait(false);

        this.RegistrationToken = null;
        this.NativeRegistrationToken = null;

        await services
            .RunDelegates<IPushDelegate>(
                x => x.OnUnRegistered(oldToken),
                logger
            )
            .ConfigureAwait(false);
    }


    // the data payload crosses as a JsonElement: a Web Push sender's data object can hold numbers, booleans and nested
    // objects, which a Dictionary<string, string> parameter refused (and JSInterop would bind it by reflection)
    [JSInvokable]
    public Task OnPushReceived(JsonElement data, string? title, string? body, string? image)
    {
        var notification = (title != null || body != null) ? new Notification(title, body, image) : null;
        var push = new PushNotification(ToData(data), notification);
        return services.RunDelegates<IPushDelegate>(x => x.OnReceived(push), logger);
    }


    [JSInvokable]
    public Task OnNotificationClicked(JsonElement data, string? title, string? body, string? image)
    {
        var notification = (title != null || body != null) ? new Notification(title, body, image) : null;
        var push = new PushNotification(ToData(data), notification);
        return services.RunDelegates<IPushDelegate>(x => x.OnEntry(push), logger);
    }


    // strings as they are; numbers, booleans, objects and arrays as their JSON text; nulls left out
    internal static Dictionary<string, string> ToData(JsonElement data)
    {
        var dict = new Dictionary<string, string>();
        if (data.ValueKind != JsonValueKind.Object)
            return dict;

        foreach (var property in data.EnumerateObject())
        {
            var value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => property.Value.GetRawText()
            };
            if (value != null)
                dict[property.Name] = value;
        }
        return dict;
    }


    [JSInvokable]
    public async Task OnSubscriptionChanged(string newSubscription, string newEndpoint)
    {
        this.NativeRegistrationToken = newEndpoint;
        this.RegistrationToken = newSubscription;

        await services
            .RunDelegates<IPushDelegate>(
                x => x.OnNewToken(newSubscription),
                logger
            )
            .ConfigureAwait(false);
    }


    // a JsonElement read through BrowserPushJsonContext: as InvokeAsync<SubscribeResult?> it needs reflection-based
    // JSON, which a trimmed WebAssembly app outside Blazor has turned off. push.js returns null when unsupported.
    static SubscribeResult? ReadResult(JsonElement json) => json.ValueKind == JsonValueKind.Object
        ? json.Deserialize(BrowserPushJsonContext.Default.SubscribeResult)
        : null;


    static AccessState MapPermission(string state) => state switch
    {
        "granted" => AccessState.Available,
        "denied" => AccessState.Denied,
        "default" => AccessState.Unknown,
        "unsupported" => AccessState.NotSupported,
        _ => AccessState.Unknown
    };


    public async ValueTask DisposeAsync()
    {
        this.selfRef?.Dispose();
        this.selfRef = null;

        if (this.module != null)
        {
            await this.module.DisposeAsync().ConfigureAwait(false);
            this.module = null;
        }
    }


    internal record SubscribeResult(string Permission, string? Subscription, string? Endpoint);
}


// JSInterop's own options: camelCase names, read case-insensitively
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(BrowserPushManager.SubscribeResult))]
partial class BrowserPushJsonContext : JsonSerializerContext;
