using System.Collections.Generic;
using System.Text.Json;
using Shiny.Extensions.Stores;

namespace Shiny.Locations.Infrastructure;


/// <summary>The static reply headers set with UpdateReplyHeaders, kept in the app's key/value store; config's ReplyHeaders until then.</summary>
static class ReplyHeaderStore
{
    const string Key = "Shiny.Locations.Push.ReplyHeaders";

    public static IReadOnlyDictionary<string, string>? Get(IKeyValueStore store, LocationPushConfig config)
    {
        var json = store.Get<string>(Key);
        if (json == null)
            return config.ReplyHeaders;

        return JsonSerializer.Deserialize(json, LocationPushJsonContext.Default.DictionaryStringString);
    }


    public static void Set(IKeyValueStore store, IReadOnlyDictionary<string, string>? headers)
    {
        var dict = new Dictionary<string, string>();
        foreach (var header in headers ?? new Dictionary<string, string>(0))
            dict[header.Key] = header.Value;

        // an empty dictionary (not a removed key) so an explicit "no headers" outlives config.ReplyHeaders
        store.Set(Key, JsonSerializer.Serialize(dict, LocationPushJsonContext.Default.DictionaryStringString));
    }
}
