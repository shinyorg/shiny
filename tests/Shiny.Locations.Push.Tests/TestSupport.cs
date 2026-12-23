using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Locations.Infrastructure;

namespace Shiny.Locations.Push.Tests;


/// <summary>The Swift harness needs swiftc, so the contract tests run on macOS only.</summary>
public sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            this.Skip = "Needs macOS (swiftc compiles the extension's ShinyLocationPushCore.swift)";
    }
}


/// <summary>Builds the harness once: the extension's real ShinyLocationPushCore.swift plus a command-line driver.</summary>
public sealed class SwiftHarnessFixture
{
    public string? Executable { get; }

    public SwiftHarnessFixture()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var src = Path.Combine(AppContext.BaseDirectory, "SwiftHarness");
        this.Executable = Path.Combine(Directory.CreateTempSubdirectory("shinylp-harness").FullName, "harness");
        var result = Run("xcrun", $"swiftc -O -module-name Harness \"{Path.Combine(src, "ShinyLocationPushCore.swift")}\" \"{Path.Combine(src, "main.swift")}\" -o \"{this.Executable}\"");
        if (result.ExitCode != 0)
            throw new InvalidOperationException("swiftc failed: " + result.Output);
    }


    public string Invoke(params string[] args)
    {
        var result = Run(this.Executable!, String.Join(" ", args.Select(x => "\"" + x + "\"")));
        Assert.True(result.ExitCode == 0, "harness failed: " + result.Output);
        return result.Output.Trim();
    }


    public static (int ExitCode, string Output) Run(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, stdout.Result + stderr.Result);
    }
}


public record PayloadVector(string Name, JsonObject Payload, string? DefaultReplyUri, JsonObject Expected)
{
    public override string ToString() => this.Name;
}


public static class Vectors
{
    public static IReadOnlyList<PayloadVector> Payloads()
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestVectors", "payloads.json")))!.AsArray();
        return json
            .Select(x => x!.AsObject())
            .Select(x => new PayloadVector(
                x["name"]!.GetValue<string>(),
                x["payload"]!.AsObject(),
                x["defaultReplyUri"]?.GetValue<string>(),
                x["expected"]!.AsObject()
            ))
            .ToList();
    }

    public static TheoryData<string> PayloadNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in Payloads().Select(x => x.Name))
            data.Add(name);
        return data;
    }

    public static PayloadVector Payload(string name) => Payloads().Single(x => x.Name == name);

    /// <summary>
    /// The push as C# sees it: FCM data is all strings, and APNs non-string values never become query data - only the
    /// top-level string values are passed on.
    /// </summary>
    public static Dictionary<string, string> StringValues(JsonObject payload) => payload
        .Where(x => x.Value?.GetValueKind() == JsonValueKind.String)
        .ToDictionary(x => x.Key, x => x.Value!.GetValue<string>());
}


public static class Json
{
    /// <summary>Same keys, same values - numbers compared as doubles, so formatting differences (1 vs 1.0) don't count.</summary>
    public static void AssertEquivalent(JsonNode? expected, JsonNode? actual, string path = "$")
    {
        if (expected == null || actual == null)
        {
            Assert.True(expected == null && actual == null, $"{path}: expected {expected?.ToJsonString() ?? "null"} but was {actual?.ToJsonString() ?? "null"}");
            return;
        }

        switch (expected)
        {
            case JsonObject eo:
                var ao = Assert.IsType<JsonObject>(actual);
                Assert.True(
                    eo.Select(x => x.Key).Order().SequenceEqual(ao.Select(x => x.Key).Order()),
                    $"{path}: keys [{String.Join(",", eo.Select(x => x.Key).Order())}] vs [{String.Join(",", ao.Select(x => x.Key).Order())}]"
                );
                foreach (var item in eo)
                    AssertEquivalent(item.Value, ao[item.Key], $"{path}.{item.Key}");
                break;

            case JsonArray ea:
                var aa = Assert.IsType<JsonArray>(actual);
                Assert.Equal(ea.Count, aa.Count);
                for (var i = 0; i < ea.Count; i++)
                    AssertEquivalent(ea[i], aa[i], $"{path}[{i}]");
                break;

            default:
                var kind = expected.GetValueKind();
                Assert.True(kind == actual.GetValueKind(), $"{path}: {kind} vs {actual.GetValueKind()} ({actual.ToJsonString()})");
                if (kind == JsonValueKind.Number)
                    Assert.Equal(expected.GetValue<double>(), actual.GetValue<double>());
                else
                    Assert.Equal(expected.ToJsonString(), actual.ToJsonString());
                break;
        }
    }
}


public static class Fixes
{
    public static readonly DateTimeOffset Timestamp = DateTimeOffset.Parse("2026-12-23T10:15:30.123Z", CultureInfo.InvariantCulture);

    public static LocationFix Full => new(43.6532, -79.3832, 4.5, Timestamp, 76.2, 3, 1.25, 270.5);
    public static LocationFix Partial => new(51.5072, -0.1276, 35, Timestamp);

    public static string WriteFixFile(LocationFix fix, string dir)
    {
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".fix.json");
        var node = new JsonObject
        {
            ["latitude"] = fix.Latitude,
            ["longitude"] = fix.Longitude,
            ["horizontalAccuracy"] = fix.HorizontalAccuracy,
            ["altitude"] = fix.Altitude,
            ["verticalAccuracy"] = fix.VerticalAccuracy,
            ["speed"] = fix.Speed,
            ["course"] = fix.Course,
            ["timestamp"] = LocationPushWire.FormatTimestamp(fix.Timestamp)
        };
        File.WriteAllText(path, node.ToJsonString());
        return path;
    }
}


/// <summary>Captures what the responder sends and answers with a fixed status.</summary>
public sealed class CapturingHandler(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        this.Requests.Add((request, body));
        return new HttpResponseMessage(status);
    }
}


static class Responders
{
    public static LocationQueryResponder Create(LocationPushConfig config, LocationQueryStore store, HttpMessageHandler handler)
        => new(config, LocationPushPlatform.Android, store, new HttpClient(handler), NullLogger.Instance);
}
