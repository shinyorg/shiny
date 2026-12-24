using System.Net;
using Foundation;

namespace Shiny.Net.Discovery;


static class AppleMdnsExtensions
{
    /// <summary>
    /// NSNetService hands back raw sockaddr structures rather than anything managed.
    /// </summary>
    public static IPAddress? ToIPAddress(this NSData data)
        => Shiny.Net.Discovery.Internals.SockaddrParser.Parse(data.ToArray());


    /// <summary>
    /// Bonjour wants the type and domain with a trailing dot, eg "_http._tcp." and "local.".
    /// </summary>
    public static string ToBonjour(this string value)
        => value.EndsWith('.') ? value : value + ".";


    public static IReadOnlyDictionary<string, string> ToTxtRecords(this NSData? data)
    {
        if (data == null || data.Length == 0)
            return MdnsConstants.EmptyTxt;

        NSDictionary raw;
        try
        {
            raw = NSNetService.DictionaryFromTxtRecord(data);
        }
        catch (Exception)
        {
            // a peer with a malformed TXT record should not sink the whole browse
            return MdnsConstants.EmptyTxt;
        }

        if (raw == null || raw.Count == 0)
            return MdnsConstants.EmptyTxt;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in raw)
        {
            var key = pair.Key?.ToString();
            if (!String.IsNullOrEmpty(key))
            {
                // values arrive as NSData because TXT values are arbitrary bytes
                var value = pair.Value is NSData bytes
                    ? NSString.FromData(bytes, NSStringEncoding.UTF8)?.ToString() ?? String.Empty
                    : pair.Value?.ToString() ?? String.Empty;

                result.TryAdd(key, value);
            }
        }
        return result;
    }


    public static NSData ToTxtRecordData(this IReadOnlyDictionary<string, string>? values)
    {
        if (values == null || values.Count == 0)
            return new NSData();

        var keys = new List<NSObject>(values.Count);
        var objects = new List<NSObject>(values.Count);

        foreach (var pair in values)
        {
            keys.Add(new NSString(pair.Key));
            objects.Add(NSData.FromString(pair.Value ?? String.Empty, NSStringEncoding.UTF8));
        }

        var dictionary = NSDictionary.FromObjectsAndKeys(objects.ToArray(), keys.ToArray());
        return NSNetService.DataFromTxtRecord(dictionary);
    }
}
