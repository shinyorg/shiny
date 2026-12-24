using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Primitives;

namespace Shiny.Extensions.Configuration.Infrastructure;


/// <summary>
/// The sources added before a remote source, built into a configuration root only the first time something reads it.
/// </summary>
sealed class DeferredConfiguration : IConfiguration
{
    readonly Lazy<IConfigurationRoot> root;

    public DeferredConfiguration(IEnumerable<IConfigurationSource> sources)
    {
        // a snapshot: sources added after the remote source (and the remote source itself) stay out
        var snapshot = sources.ToArray();
        this.root = new(() =>
        {
            var builder = new ConfigurationBuilder();
            foreach (var source in snapshot)
                builder.Add(source);

            return builder.Build();
        });
    }

    IConfigurationRoot Root => this.root.Value;

    public string? this[string key]
    {
        get => this.Root[key];
        set => this.Root[key] = value;
    }

    public IEnumerable<IConfigurationSection> GetChildren() => this.Root.GetChildren();
    public IChangeToken GetReloadToken() => this.Root.GetReloadToken();
    public IConfigurationSection GetSection(string key) => this.Root.GetSection(key);
}
