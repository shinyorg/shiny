using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Shiny.Extensions.Configuration;
using Xunit;

namespace Shiny.Tests;


public class RemoteConfigurationTests : IDisposable
{
    readonly string path = Path.Combine(Path.GetTempPath(), $"shiny-remote-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(this.path))
            File.Delete(this.path);
    }


    [Fact]
    public void WaitForRemoteLoad_ValuesVisibleWhenBuildReturns()
    {
        var config = new ConfigurationBuilder()
            .AddRemoteWithCacheFile(
                "https://unused.example",
                this.path,
                (_, _) => Task.FromResult<JsonNode>(JsonNode.Parse("""{"Feature":{"Enabled":"true"},"Items":["a","b"]}""")!),
                waitForRemoteLoad: true
            )
            .Build();

        Assert.Equal("true", config["Feature:Enabled"]);
        Assert.Equal("b", config["Items:1"]);
        Assert.True(File.Exists(this.path));
        Assert.NotNull(config.GetRemoteConfigurationProvider().LastLoaded);
    }


    [Fact]
    public void CachedFile_ServedOnStartup()
    {
        File.WriteAllText(this.path, """{"Cached":"yes"}""");
        File.SetLastWriteTime(this.path, DateTime.Now.AddHours(-1));

        var config = new ConfigurationBuilder()
            .AddRemoteWithCacheFile(
                "https://unused.example",
                this.path,
                (_, _) => throw new InvalidOperationException("offline"),
                waitForRemoteLoad: true
            )
            .Build();

        Assert.Equal("yes", config["Cached"]);
    }


    [Fact]
    public void RemoteLoad_RaisesReloadWithNewValues()
    {
        var value = "1";
        var config = new ConfigurationBuilder()
            .AddRemoteWithCacheFile(
                "https://unused.example",
                this.path,
                (_, _) => Task.FromResult<JsonNode>(new JsonObject { ["Value"] = value }),
                waitForRemoteLoad: true
            )
            .Build();
        Assert.Equal("1", config["Value"]);

        var reloaded = false;
        config.GetReloadToken().RegisterChangeCallback(_ => reloaded = true, null);

        // a remote load is skipped within 30 seconds of the last one - age the cache so the reload fetches again
        File.SetLastWriteTime(this.path, DateTime.Now.AddHours(-1));
        value = "2";
        config.Reload();

        Assert.Equal("2", config["Value"]);
        Assert.True(reloaded);
    }


    [Fact]
    public void NoIntermediateBuild_EarlierSourcesBuiltOnce()
    {
        var counting = new CountingSource();
        var config = new ConfigurationBuilder()
            .Add(counting)
            .AddRemoteWithCacheFile(
                "https://unused.example",
                this.path,
                (_, _) => Task.FromResult<JsonNode>(new JsonObject { ["A"] = "1" }),
                waitForRemoteLoad: true
            )
            .Build();

        Assert.Equal("1", config["A"]);
        Assert.Equal(1, counting.Builds);
    }


    [Fact]
    public void CurrentConfiguration_SeesEarlierSources()
    {
        string? seen = null;
        new ConfigurationBuilder()
            .AddInMemoryCollection([new("ApiKey", "secret")])
            .AddRemoteWithCacheFile(
                "https://unused.example",
                this.path,
                (cfg, _) =>
                {
                    seen = cfg.CurrentConfiguration["ApiKey"];
                    return Task.FromResult<JsonNode>(new JsonObject());
                },
                waitForRemoteLoad: true
            )
            .Build();

        Assert.Equal("secret", seen);
    }


    [Fact]
    public void CurrentConfiguration_SeesCachedPayload()
    {
        File.WriteAllText(this.path, """{"ETag":"v1"}""");
        File.SetLastWriteTime(this.path, DateTime.Now.AddHours(-1));

        string? seen = null;
        string? apiKey = null;
        new ConfigurationBuilder()
            .AddInMemoryCollection([new("ApiKey", "secret")])
            .AddRemoteWithCacheFile(
                "https://unused.example",
                this.path,
                (cfg, _) =>
                {
                    seen = cfg.CurrentConfiguration["ETag"];
                    apiKey = cfg.CurrentConfiguration["ApiKey"];
                    return Task.FromResult<JsonNode>(new JsonObject { ["ETag"] = "v2" });
                },
                waitForRemoteLoad: true
            )
            .Build();

        Assert.Equal("v1", seen);
        Assert.Equal("secret", apiKey);
    }


    [Fact]
    public void CurrentConfiguration_SeesCachedPayload_ConfigurationManager()
    {
        File.WriteAllText(this.path, """{"ETag":"v1"}""");
        File.SetLastWriteTime(this.path, DateTime.Now.AddHours(-1));

        string? seen = null;
        var manager = new ConfigurationManager();
        manager.AddRemoteWithCacheFile(
            "https://unused.example",
            this.path,
            (cfg, _) =>
            {
                seen = cfg.CurrentConfiguration["ETag"];
                return Task.FromResult<JsonNode>(new JsonObject { ["ETag"] = "v2" });
            },
            waitForRemoteLoad: true
        );

        Assert.Equal("v1", seen);
        Assert.Equal("v2", manager["ETag"]);
    }


    class CountingSource : IConfigurationSource
    {
        public int Builds { get; private set; }

        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            this.Builds++;
            return new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationProvider(new());
        }
    }
}
