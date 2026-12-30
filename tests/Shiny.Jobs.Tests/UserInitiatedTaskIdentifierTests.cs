using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shiny.Jobs.Infrastructure;
using Xunit;

namespace Shiny.Jobs.Tests;


// BGTaskScheduler's rules for iOS 26 BGContinuedProcessingTask identifiers (BGTaskRequest.h / BGTaskScheduler.h).
// 7.4.0 shipped with "com.shiny.userjob.*", which iOS refuses outright, and registered a launch handler for the
// wildcard, which iOS also refuses - these pin the rules so neither comes back. The device suite
// (tests/Shiny.DeviceTests, UserInitiatedJobs) checks the same thing against the real BGTaskScheduler.
public class UserInitiatedTaskIdentifierTests
{
    const string BundleId = "com.example.myapp";


    [Fact]
    public void Wildcard_StartsWithBundleId_AndEndsWithDotStar()
    {
        var wildcard = UserInitiatedTaskIdentifiers.GetWildcard(BundleId);
        Assert.Equal("com.example.myapp.userjob.*", wildcard);
        Assert.StartsWith(BundleId + ".", wildcard);
        Assert.EndsWith(".*", wildcard);
    }


    [Theory]
    [InlineData("export")]
    [InlineData("transfer.abc-123")]
    public void TaskIdentifier_IsConcrete_AndCoveredByTheWildcard(string jobId)
    {
        var identifier = UserInitiatedTaskIdentifiers.GetTaskIdentifier(BundleId, jobId);
        var wildcard = UserInitiatedTaskIdentifiers.GetWildcard(BundleId);

        // a launch handler can only be registered for a concrete identifier
        Assert.DoesNotContain("*", identifier);
        Assert.StartsWith(wildcard[..^1], identifier);
        Assert.Equal("com.example.myapp.userjob." + jobId, identifier);
    }


    [Fact]
    public void TaskIdentifier_NeverUsesTheLegacyPrefix()
        => Assert.DoesNotContain("com.shiny.userjob", UserInitiatedTaskIdentifiers.GetTaskIdentifier(BundleId, "export"));


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoBundleId_Throws(string? bundleId)
        => Assert.Throws<InvalidOperationException>(() => UserInitiatedTaskIdentifiers.GetPrefix(bundleId!));


    [Fact]
    public void Permission_Permitted()
        => Assert.Equal(
            UserInitiatedPermission.Permitted,
            UserInitiatedTaskIdentifiers.GetPermission(BundleId, ["com.shiny.job", "com.example.myapp.userjob.*"])
        );


    [Fact]
    public void Permission_LegacyEntryOnly_IsReported()
        => Assert.Equal(
            UserInitiatedPermission.LegacyOnly,
            UserInitiatedTaskIdentifiers.GetPermission(BundleId, ["com.shiny.job", "com.shiny.userjob.*"])
        );


    [Fact]
    public void Permission_BothEntries_IsPermitted()
        => Assert.Equal(
            UserInitiatedPermission.Permitted,
            UserInitiatedTaskIdentifiers.GetPermission(BundleId, ["com.shiny.userjob.*", "com.example.myapp.userjob.*"])
        );


    [Theory]
    [InlineData("com.example.otherapp.userjob.*")] // another app's bundle id
    [InlineData("com.example.myapp.userjob")]      // not a wildcard
    [InlineData("com.example.myapp.*")]            // missing the context
    public void Permission_Missing(string entry)
        => Assert.Equal(UserInitiatedPermission.Missing, UserInitiatedTaskIdentifiers.GetPermission(BundleId, [entry]));


    [Fact]
    public void Permission_IsCaseSensitive()
        => Assert.Equal(
            UserInitiatedPermission.Missing,
            UserInitiatedTaskIdentifiers.GetPermission(BundleId, ["COM.EXAMPLE.MYAPP.userjob.*"])
        );


    // the simulator (and Background App Refresh off) answers Unavailable - the job still runs, in process
    [Fact]
    public void SubmitError_Unavailable_RunsInProcess()
        => Assert.Equal(
            UserInitiatedSubmitFailure.RunInProcess,
            UserInitiatedTaskIdentifiers.GetSubmitFailure("BGTaskSchedulerErrorDomain", UserInitiatedTaskIdentifiers.ErrorUnavailable)
        );


    // NotPermitted is what the 7.4.0 identifiers got - a setup bug must surface, never be swallowed
    [Theory]
    [InlineData("BGTaskSchedulerErrorDomain", UserInitiatedTaskIdentifiers.ErrorNotPermitted)]
    [InlineData("BGTaskSchedulerErrorDomain", UserInitiatedTaskIdentifiers.ErrorTooManyPendingTaskRequests)]
    [InlineData("BGTaskSchedulerErrorDomain", 0)]
    [InlineData("NSCocoaErrorDomain", UserInitiatedTaskIdentifiers.ErrorUnavailable)]
    public void SubmitError_Other_Throws(string domain, long code)
        => Assert.Equal(UserInitiatedSubmitFailure.Throw, UserInitiatedTaskIdentifiers.GetSubmitFailure(domain, code));


    // every Info.plist in this repo (samples, device tests) is what users copy - each must permit its own
    // <ApplicationId>.userjob.* and none may carry the identifier iOS refuses
    [Fact]
    public void RepoInfoPlists_UseTheBundleIdWildcard()
    {
        var root = FindRepoRoot();
        var plists = new[] { "samples", "tests" }
            .Select(x => Path.Combine(root, x))
            .Where(Directory.Exists)
            .SelectMany(x => Directory.EnumerateFiles(x, "Info.plist", SearchOption.AllDirectories))
            .Where(x => !x.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();

        Assert.NotEmpty(plists);
        var checkedCount = 0;
        foreach (var plist in plists)
        {
            var entries = ReadPermittedIdentifiers(plist);
            Assert.DoesNotContain(UserInitiatedTaskIdentifiers.LegacyWildcard, entries);

            var userJobEntries = entries.Where(x => x.Contains(".userjob.")).ToList();
            if (userJobEntries.Count > 0)
            {
                var appId = FindApplicationId(plist);
                Assert.True(appId != null, $"{plist} lists a userjob entry but no <ApplicationId> was found for it");
                Assert.Contains(UserInitiatedTaskIdentifiers.GetWildcard(appId!), userJobEntries);
                checkedCount++;
            }
        }

        // the sample and the device tests both permit user-initiated jobs - if this drops, one of them lost it
        Assert.True(checkedCount >= 2, $"Expected at least 2 Info.plists permitting user-initiated jobs, found {checkedCount}");
    }


    static List<string> ReadPermittedIdentifiers(string plist)
    {
        var dict = XDocument.Load(plist).Root?.Element("dict");
        if (dict == null)
            return [];

        var key = dict.Elements("key").FirstOrDefault(x => x.Value == "BGTaskSchedulerPermittedIdentifiers");
        if (key?.NextNode is not XElement array)
            return [];

        return array.Elements("string").Select(x => x.Value).ToList();
    }


    // Platforms/iOS/Info.plist -> the csproj two levels up
    static string? FindApplicationId(string plist)
    {
        var dir = Path.GetDirectoryName(plist);
        while (dir != null)
        {
            var csproj = Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault();
            if (csproj != null)
            {
                var match = Regex.Match(File.ReadAllText(csproj), "<ApplicationId>([^<]+)</ApplicationId>");
                return match.Success ? match.Groups[1].Value.Trim() : null;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }


    static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Build.slnf")))
            dir = Path.GetDirectoryName(dir);

        return dir ?? throw new InvalidOperationException("Could not find the repo root (Build.slnf)");
    }
}
