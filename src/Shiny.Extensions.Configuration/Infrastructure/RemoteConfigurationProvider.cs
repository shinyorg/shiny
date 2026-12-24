using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration.Json;

namespace Shiny.Extensions.Configuration.Infrastructure;


public class RemoteConfigurationProvider(
    RemoteConfig config, 
    Func<RemoteConfig, CancellationToken, Task<JsonNode>>? getData
) : ConfigurationProvider, IRemoteConfigurationProvider
{
    const string LAST_LOAD_KEY = "__LastLoaded";
    
    // the provider serves the payload itself (from the cache file, then from every remote load) rather than through a
    // JSON file provider watching the cache file: that reload happens on a file watcher some time later, so values
    // loaded with WaitForLoadOnStartup weren't visible when Build() returned
    public override void Load()
    {
        if (File.Exists(config.ConfigurationFilePath))
        {
            try
            {
                using var stream = File.OpenRead(config.ConfigurationFilePath);
                this.Data = Parse(stream);
            }
            catch (Exception ex)
            {
                // a corrupt cache file must not fail the configuration build - the remote load replaces it
                Console.WriteLine(ex);
            }
            this.LastLoaded = File.GetLastWriteTime(config.ConfigurationFilePath);
        }
        
        if (config.WaitForLoadOnStartup)
        {
            // Task.Run so a getData callback that captures the caller's (UI) synchronization context can't deadlock
            // the blocking wait. A failed remote load must not fail the whole configuration build (no network on
            // first launch, a server outage) - the cached file, when there is one, keeps serving.
            try
            {
                Task.Run(() => this.LoadAsync()).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
            }
        }
        else
        {
            this.LoadAsync().ContinueWith(x =>
            {
                if (x.IsFaulted)
                    Console.WriteLine(x.Exception);
            });
        }
    }


    public DateTimeOffset? LastLoaded 
    {
        get
        {
            if (!this.Data.ContainsKey(LAST_LOAD_KEY))
                return null;

            return DateTimeOffset.Parse(this.Data[LAST_LOAD_KEY]);
        }
        private set => this.Data[LAST_LOAD_KEY] = value.ToString();
    }


    HttpClient? httpClient;
    readonly SemaphoreSlim semaphore = new(1);
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        // there can only be one! - acquired outside the try so a cancelled wait never releases a slot it didn't take
        await this.semaphore
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            if (this.LastLoaded != null)
            {
                var ts = DateTimeOffset.UtcNow.Subtract(this.LastLoaded.Value);
                if (ts.TotalSeconds < 30)
                    return;
            }
            // // if I was waiting, just return, the config will have been called and loaded
            // if (wasWaiting)
            //     return;

            if (getData == null)
            {
                this.httpClient ??= new();
                var json = await this.httpClient
                    .GetStringAsync(config.Uri, cancellationToken)
                    .ConfigureAwait(false);

                await this.WriteJson(json, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // getData sees the earlier sources with the last payload (the cache file or the previous load) on
                // top, so it can send values from it (an ETag, a token) - built only if getData reads it
                using var current = this.CreateCurrentConfiguration();
                var node = await getData
                    .Invoke(config with { CurrentConfiguration = current }, cancellationToken)
                    .ConfigureAwait(false);

                var json = node.ToJsonString();
                await this.WriteJson(json, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            this.semaphore.Release();
        }
    }


    DeferredConfiguration CreateCurrentConfiguration()
    {
        var earlier = config.CurrentConfiguration;
        var payload = this.Data
            .Where(x => x.Key != LAST_LOAD_KEY)
            .ToArray();

        return new DeferredConfiguration(() => new ConfigurationBuilder()
            .AddConfiguration(earlier, false)
            .AddInMemoryCollection(payload)
            .Build()
        );
    }


    async Task WriteJson(string json, CancellationToken cancellationToken)
    {
        // parsed first: a payload that isn't a JSON object throws here, before it replaces the cache file
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var data = Parse(stream);

        await File
            .WriteAllTextAsync(config.ConfigurationFilePath, json, cancellationToken)
            .ConfigureAwait(false);

        data[LAST_LOAD_KEY] = DateTimeOffset.UtcNow.ToString();
        this.Data = data;
        this.OnReload();
    }


    static IDictionary<string, string?> Parse(Stream stream)
    {
        var parser = new JsonParser();
        parser.Load(stream);
        return parser.Values;
    }


    // the same flattening (section:key, array indexes) AddJsonFile uses
    sealed class JsonParser() : JsonStreamConfigurationProvider(new JsonStreamConfigurationSource())
    {
        public IDictionary<string, string?> Values => this.Data;
    }
}