using Microsoft.Extensions.Logging;
using Shiny.Jobs;

namespace Sample.Shared.Maui.Delegates;

/// <summary>
/// A fake "export" the user starts from the Jobs page - started with IJobManager.RunUserInitiated, it keeps
/// running after the app is backgrounded (iOS 26 BGContinuedProcessingTask, Android 14 user-initiated job) and
/// feeds the system progress UI.
/// </summary>
public class SampleExportJob(ILogger<SampleExportJob> logger) : IUserInitiatedJob
{
    const int Steps = 30;

    public async Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken)
    {
        logger.LogInformation("Sample export started");
        for (var i = 1; i <= Steps; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancelToken);
            context.ReportProgress(i, Steps);
            context.UpdateText("Exporting sample data", $"Step {i} of {Steps}");
        }
        context.UpdateText("Export complete", $"{Steps} steps");
        logger.LogInformation("Sample export completed");
    }
}
