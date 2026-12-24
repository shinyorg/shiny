using Foundation;
using Microsoft.Extensions.Configuration;

namespace Shiny.Extensions.Configuration;


public class NSUserDefaultsConfigurationProvider : ConfigurationProvider
{
    public override void Load()
    {
        // Load runs again on IConfigurationRoot.Reload()
        this.Data.Clear();
        this.DoLoad();
        base.Load();
    }


    public override void Set(string key, string value)
    {
        // never disposed: StandardUserDefaults is one shared peer
        var native = NSUserDefaults.StandardUserDefaults;
        native.SetString(value, key);
        native.Synchronize();
        
        base.Set(key, value);
        this.OnReload();
    }


    protected virtual void DoLoad()
    {
        var native = NSUserDefaults.StandardUserDefaults;
        using var dict = native.ToDictionary();

        foreach (var pair in dict)
        {
            var key = pair.Key.ToString();
            var value = pair.Value?.ToString();

            // the indexer, not Add - configuration keys are case-insensitive and defaults keys are not
            this.Data[key] = value;
        }
    }
}