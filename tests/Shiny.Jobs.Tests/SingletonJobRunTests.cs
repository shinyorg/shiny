using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Shiny.Jobs.Tests;


/// <summary>
/// Jobs are singletons, and the foreground timer, the OS scheduler and RunJob can start one at the same time -
/// a second start joins the run in progress instead of running the job concurrently.
/// </summary>
public class SingletonJobRunTests
{
    sealed class GatedJob : IJob
    {
        public int Runs;
        public int Concurrent;
        public int MaxConcurrent;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task Run(CancellationToken cancelToken)
        {
            Interlocked.Increment(ref this.Runs);
            var now = Interlocked.Increment(ref this.Concurrent);
            this.MaxConcurrent = Math.Max(this.MaxConcurrent, now);
            this.Started.TrySetResult();
            try
            {
                await this.Release.Task.WaitAsync(cancelToken);
            }
            finally
            {
                Interlocked.Decrement(ref this.Concurrent);
            }
        }
    }


    sealed class Manager(IServiceProvider services, JobRegistrar registrar) : AbstractJobManager(services, NullLogger.Instance, registrar)
    {
        public bool ThrowOnErrorLog { get; set; }

        public override Task<AccessState> RequestAccess() => Task.FromResult(AccessState.Available);

        protected override void LogJob(JobState state, Type jobType, JobRegistration reg, Exception? exception = null)
        {
            if (this.ThrowOnErrorLog && state == JobState.Error)
                throw new InvalidOperationException("logger failed");
        }
    }


    // starts itself from its own Run, the way a job calling jobManager.RunAll() does
    sealed class SelfStartingJob : IJob
    {
        public IJobManager? Manager { get; set; }
        public int Runs;
        public JobRunResult? Nested;

        public async Task Run(CancellationToken cancelToken)
        {
            Interlocked.Increment(ref this.Runs);
            this.Nested = await this.Manager!.RunJob(typeof(SelfStartingJob), cancelToken);
        }
    }


    static (Manager Manager, GatedJob Job) Create()
    {
        var services = new ServiceCollection();
        var registrar = new JobRegistrar(services);
        registrar.Register<GatedJob>();
        var provider = services.BuildServiceProvider();
        return (new Manager(provider, registrar), provider.GetRequiredService<GatedJob>());
    }


    [Fact]
    public async Task SecondStart_JoinsTheRunInProgress()
    {
        var (manager, job) = Create();

        var first = manager.RunJob(typeof(GatedJob));
        await job.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = manager.RunJob(typeof(GatedJob));

        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        job.Release.TrySetResult();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(results, x => Assert.True(x.Success));
        Assert.Equal(1, job.Runs);
        Assert.Equal(1, job.MaxConcurrent);
    }


    [Fact]
    public async Task NextStart_AfterTheRunEnds_RunsAgain()
    {
        var (manager, job) = Create();
        job.Release.TrySetResult();

        Assert.True((await manager.RunJob(typeof(GatedJob))).Success);
        Assert.True((await manager.RunJob(typeof(GatedJob))).Success);
        Assert.Equal(2, job.Runs);
    }


    [Fact]
    public async Task JoinerCancelled_GetsACancelledResult_WithoutStoppingTheRun()
    {
        var (manager, job) = Create();

        var first = manager.RunJob(typeof(GatedJob));
        await job.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cancel = new CancellationTokenSource();
        var joiner = manager.RunJob(typeof(GatedJob), cancel.Token);
        cancel.Cancel();

        var joined = await joiner.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(joined.Success);
        Assert.IsAssignableFrom<OperationCanceledException>(joined.Exception);
        Assert.False(first.IsCompleted);

        job.Release.TrySetResult();
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(5))).Success);
    }


    [Fact]
    public async Task JobStartingItself_DoesNotWaitForItself()
    {
        var services = new ServiceCollection();
        var registrar = new JobRegistrar(services);
        registrar.Register<SelfStartingJob>();
        var provider = services.BuildServiceProvider();
        var manager = new Manager(provider, registrar);
        var job = provider.GetRequiredService<SelfStartingJob>();
        job.Manager = manager;

        var result = await manager.RunJob(typeof(SelfStartingJob)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Success);
        Assert.Equal(1, job.Runs);
        Assert.False(job.Nested!.Success);
        Assert.IsType<InvalidOperationException>(job.Nested.Exception);

        // the guard is for the job's own flow only - the next run starts normally
        Assert.True((await manager.RunJob(typeof(SelfStartingJob)).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.Equal(2, job.Runs);
    }


    [Fact]
    public async Task OwnerThrows_JoinerStillCompletes()
    {
        var (manager, job) = Create();
        manager.ThrowOnErrorLog = true;

        var first = manager.RunJob(typeof(GatedJob));
        await job.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var joiner = manager.RunJob(typeof(GatedJob));

        // the job fails, and logging that failure throws as well
        job.Release.TrySetException(new InvalidOperationException("job failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        var joined = await joiner.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(joined.Success);
    }
}
