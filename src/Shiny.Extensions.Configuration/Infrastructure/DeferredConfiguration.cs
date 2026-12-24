using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Primitives;

namespace Shiny.Extensions.Configuration.Infrastructure;


/// <summary>
/// A configuration root built only the first time something reads it.
/// </summary>
sealed class DeferredConfiguration : IConfiguration, IDisposable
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


    public DeferredConfiguration(Func<IConfigurationRoot> factory)
        => this.root = new(factory);


    IConfigurationRoot Root => this.root.Value;

    public string? this[string key]
    {
        get => this.Root[key];
        set => this.Root[key] = value;
    }

    public IEnumerable<IConfigurationSection> GetChildren() => this.Root.GetChildren();
    public IChangeToken GetReloadToken() => this.Root.GetReloadToken();
    public IConfigurationSection GetSection(string key) => this.Root.GetSection(key);

    public void Dispose()
    {
        if (this.root.IsValueCreated)
            (this.root.Value as IDisposable)?.Dispose();
    }
}
