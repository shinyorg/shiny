using System.Collections.Concurrent;
using Shiny.Jobs;

namespace Shiny.DeviceTests.Tests;


// User-initiated jobs against the real OS scheduler. 7.4.0 shipped an iOS identifier BGTaskScheduler refuses
// ("com.shiny.userjob.*", registered as a wildcard): IsUserInitiatedSupported was always false and every job fell
// back to ~30s of BeginBackgroundTask, and the unit tests (fake platform) could not see it. These cover the
// platform path itself.
public class UserInitiatedJobTests(IJobManager jobs, UserInitiatedRunLog log) : DeviceTestSuite
{
    public override string Name => "UserInitiatedJobs";


    protected override void Define()
    {
        this.Test("IsUserInitiatedSupported_OnSupportedOs", ctx =>
        {
            RequireSupportedOs(ctx);
            Assert.True(
                jobs.IsUserInitiatedSupported,
                ctx.IsAndroid
                    ? "Android 14+ should run user-initiated jobs - is RUN_USER_INITIATED_JOBS in the merged manifest?"
                    : "iOS 26+ should support continued processing - is <bundle id>.userjob.* in BGTaskSchedulerPermittedIdentifiers? (see the Shiny.Jobs startup log)"
            );
            return Task.CompletedTask;
        });

        this.Test("RunUserInitiated_Runs", async ctx =>
        {
            var result = await this.Run("devicetest-run", ctx).ConfigureAwait(false);
            Assert.True(result.Success, result.Exception?.ToString());

            var run = log.RunFor("devicetest-run");
            Assert.NotNull(run);
            ctx.Log($"Ran with {run.ContextType}, IsSystemSupervised={run.IsSystemSupervised}");

            var iosContinued = ctx.Platform == "ios" && OperatingSystem.IsIOSVersionAtLeast(26) && !OperatingSystem.IsMacCatalyst();
            if (iosContinued && !ctx.IsSimulator)
                Assert.True(run.IsSystemSupervised, "a real iPhone on iOS 26+ should run it as a BGContinuedProcessingTask");
            else if (iosContinued)
                Assert.False(run.IsSystemSupervised, "the simulator reports continued processing unavailable - it should run in process");
            else if (ctx.IsAndroid && jobs.IsUserInitiatedSupported)
                Assert.True(run.IsSystemSupervised, "Android 14+ should run it as a JobScheduler user-initiated job");
            else
                Assert.False(run.IsSystemSupervised);
        });

        // iOS crashes the app (NSInternalInconsistencyException) when a launch handler is registered twice for one
        // identifier - the same identifier run again must reuse its handler
        this.Test("RunUserInitiated_SameIdentifierTwice", async ctx =>
        {
            for (var i = 0; i < 2; i++)
            {
                var result = await this.Run("devicetest-repeat", ctx).ConfigureAwait(false);
                Assert.True(result.Success, $"Run {i + 1}: {result.Exception}");
            }
            Assert.Equal(2, log.CountFor("devicetest-repeat"));
        });
    }


    async Task<JobRunResult> Run(string identifier, TestContext ctx)
    {
        // a refused submission (e.g. BGTaskScheduler NotPermitted) throws from RunUserInitiated and fails the test
        var before = log.CountFor(identifier);
        var result = await jobs
            .RunUserInitiated<DeviceTestUserInitiatedJob>(new UserInitiatedJobRequest(identifier, "Shiny device test", "Running"), ctx.CancellationToken)
            .ConfigureAwait(false);

        Assert.Equal(before + 1, log.CountFor(identifier));
        return result;
    }


    static void RequireSupportedOs(TestContext ctx)
    {
        var supported = ctx.Platform switch
        {
            "ios" => OperatingSystem.IsIOSVersionAtLeast(26) && !OperatingSystem.IsMacCatalyst(),
            "android" => OperatingSystem.IsAndroidVersionAtLeast(34),
            _ => false
        };
        ctx.SkipUnless(supported, "User-initiated jobs are OS-supervised on iOS 26+ and Android 14+ only");
    }
}


public class UserInitiatedRunLog
{
    readonly ConcurrentDictionary<string, int> counts = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, UserInitiatedRunInfo> runs = new(StringComparer.Ordinal);

    public void Record(IUserInitiatedJobContext context)
    {
        var identifier = context.Request.Identifier;
        this.counts.AddOrUpdate(identifier, 1, (_, c) => c + 1);
        this.runs[identifier] = new UserInitiatedRunInfo(context.GetType().Name, context.IsSystemSupervised);
    }

    public int CountFor(string identifier) => this.counts.TryGetValue(identifier, out var c) ? c : 0;
    public UserInitiatedRunInfo? RunFor(string identifier) => this.runs.TryGetValue(identifier, out var r) ? r : null;
}


public record UserInitiatedRunInfo(string ContextType, bool IsSystemSupervised);


public class DeviceTestUserInitiatedJob(UserInitiatedRunLog log) : IUserInitiatedJob
{
    public async Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken)
    {
        for (var i = 1; i <= 3; i++)
        {
            context.ReportProgress(i, 3);
            await Task.Delay(100, cancelToken).ConfigureAwait(false);
        }
        log.Record(context);
    }
}
