using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shiny.Jobs.Infrastructure;
using Xunit;

namespace Shiny.Jobs.Tests;


public class UserInitiatedJobTests
{
    // -------- request validation --------

    [Theory]
    [InlineData("export")]
    [InlineData("export.video-1_final")]
    [InlineData("A1")]
    public void Validation_AcceptsIosSafeIdentifiers(string identifier)
        => new UserInitiatedJobRequest(identifier, "Exporting").AssertValid();


    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("has space")]
    [InlineData("star.*")]
    [InlineData(".leading")]
    [InlineData("trailing.")]
    [InlineData("slash/path")]
    public void Validation_RejectsInvalidIdentifiers(string identifier)
        => Assert.Throws<ArgumentException>(() => new UserInitiatedJobRequest(identifier, "Exporting").AssertValid());


    [Fact]
    public void Validation_RejectsEmptyTitle()
        => Assert.Throws<ArgumentException>(() => new UserInitiatedJobRequest("export", " ").AssertValid());


    [Fact]
    public void Validation_RejectsOverlongIdentifier()
        => Assert.Throws<ArgumentException>(() => new UserInitiatedJobRequest(new string('a', 201), "Exporting").AssertValid());


    // -------- context --------

    sealed class RecordingContext(UserInitiatedJobRequest request, TimeSpan interval, TimeProvider time)
        : UserInitiatedJobContext(request, interval, time)
    {
        public int Renders { get; private set; }
        protected override void Render() => this.Renders++;
    }

    static readonly UserInitiatedJobRequest Request = new("export", "Exporting", "Getting ready");


    [Fact]
    public void Context_StartsWithRequestTextAndIndeterminateProgress()
    {
        var ctx = new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider());
        Assert.Equal("Exporting", ctx.Title);
        Assert.Equal("Getting ready", ctx.Subtitle);
        Assert.True(ctx.IsIndeterminate);
        Assert.Same(Request, ctx.Request);
    }


    [Fact]
    public void Context_IsStoppedByUser_OnlyOnceMarked()
    {
        var ctx = new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider());
        Assert.False(ctx.IsStoppedByUser);

        ctx.MarkStoppedByUser();
        Assert.True(ctx.IsStoppedByUser);
    }


    [Fact]
    public void Context_HasProgressedWithin_OnlyAfterCompletedMovesForward()
    {
        var time = new FakeTimeProvider();
        var ctx = new RecordingContext(Request, TimeSpan.Zero, time);
        var window = UserInitiatedJobContext.UserStopProgressWindow;

        // nothing reported yet - an iOS expiry now is the system's, not the user's
        Assert.False(ctx.HasProgressedWithin(window));

        // indeterminate progress doesn't count
        ctx.ReportProgress(10, 0);
        Assert.False(ctx.HasProgressedWithin(window));

        ctx.ReportProgress(10, 100);
        Assert.True(ctx.HasProgressedWithin(window));

        // stalled (a paused transfer repeats the same value) - the window runs out
        time.Advance(window + TimeSpan.FromSeconds(1));
        ctx.ReportProgress(10, 100);
        Assert.False(ctx.HasProgressedWithin(window));

        ctx.ReportProgress(11, 100);
        Assert.True(ctx.HasProgressedWithin(window));
    }


    sealed class MinimalContext(UserInitiatedJobRequest request) : IUserInitiatedJobContext
    {
        public UserInitiatedJobRequest Request { get; } = request;
        public void ReportProgress(long completed, long total) { }
        public void UpdateText(string title, string? subtitle = null) { }
    }


    [Fact]
    public void Context_IsStoppedByUser_DefaultsToFalseForExistingImplementations()
        => Assert.False(((IUserInitiatedJobContext)new MinimalContext(Request)).IsStoppedByUser);


    [Fact]
    public void Context_IsSystemSupervised_DefaultsToFalseForExistingImplementations()
        => Assert.False(((IUserInitiatedJobContext)new MinimalContext(Request)).IsSystemSupervised);


    // an in-process run has no OS behind it - only the iOS continued processing and Android JobScheduler
    // contexts (tests/Shiny.DeviceTests, UserInitiatedJobs) report true
    [Fact]
    public void InProcessContext_IsNotSystemSupervised()
        => Assert.False(((IUserInitiatedJobContext)new InProcessUserInitiatedJobContext(Request)).IsSystemSupervised);


    // the platform-neutral base must not claim supervision for a platform context that doesn't override it
    [Fact]
    public void BaseContext_IsNotSystemSupervisedUnlessOverridden()
        => Assert.False(((IUserInitiatedJobContext)new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider())).IsSystemSupervised);


    [Fact]
    public void Context_ClampsCompletedToTotal()
    {
        var ctx = new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider());

        ctx.ReportProgress(150, 100);
        Assert.Equal(100, ctx.Completed);

        ctx.ReportProgress(-5, 100);
        Assert.Equal(0, ctx.Completed);
        Assert.False(ctx.IsIndeterminate);
    }


    [Fact]
    public void Context_ZeroTotalIsIndeterminate()
    {
        var ctx = new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider());
        ctx.ReportProgress(10, 0);
        Assert.True(ctx.IsIndeterminate);
        Assert.Equal(0, ctx.Completed);
    }


    [Fact]
    public void Context_NegativeTotalThrows()
    {
        var ctx = new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider());
        Assert.Throws<ArgumentOutOfRangeException>(() => ctx.ReportProgress(1, -1));
    }


    [Fact]
    public void Context_CoalescesRendersWithinInterval()
    {
        var time = new FakeTimeProvider();
        var ctx = new RecordingContext(Request, TimeSpan.FromMilliseconds(500), time);

        ctx.ReportProgress(1, 100);
        ctx.ReportProgress(2, 100);
        ctx.ReportProgress(3, 100);
        Assert.Equal(1, ctx.Renders);

        time.Advance(TimeSpan.FromMilliseconds(500));
        ctx.ReportProgress(4, 100);
        Assert.Equal(2, ctx.Renders);
        Assert.Equal(4, ctx.Completed); // state is always kept, even when not drawn
    }


    [Fact]
    public void Context_FinalProgressAlwaysRenders()
    {
        var ctx = new RecordingContext(Request, TimeSpan.FromHours(1), new FakeTimeProvider());
        ctx.ReportProgress(1, 100);
        ctx.ReportProgress(100, 100);
        Assert.Equal(2, ctx.Renders);
    }


    [Fact]
    public void Context_NewTitleAlwaysRendersButSubtitleIsCoalesced()
    {
        var ctx = new RecordingContext(Request, TimeSpan.FromHours(1), new FakeTimeProvider());
        ctx.ReportProgress(1, 100);

        ctx.UpdateText("Exporting", "1 of 10");
        Assert.Equal(1, ctx.Renders);
        Assert.Equal("1 of 10", ctx.Subtitle);

        ctx.UpdateText("Uploading", "1 of 10");
        Assert.Equal(2, ctx.Renders);
    }


    [Fact]
    public void Context_UnchangedTextDoesNotRender()
    {
        var ctx = new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider());
        ctx.UpdateText("Exporting", "Getting ready");
        Assert.Equal(0, ctx.Renders);
    }


    [Fact]
    public void Context_EmptyTitleThrows()
    {
        var ctx = new RecordingContext(Request, TimeSpan.Zero, new FakeTimeProvider());
        Assert.Throws<ArgumentException>(() => ctx.UpdateText(""));
    }


    // -------- job manager --------

    sealed class Dependency
    {
        public int Runs;
    }


    sealed class ProgressJob(Dependency dependency) : IUserInitiatedJob, IDisposable
    {
        public static bool Disposed;

        public Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken)
        {
            dependency.Runs++;
            context.UpdateText("Exporting", "Halfway");
            context.ReportProgress(50, 100);
            context.ReportProgress(100, 100);
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }


    sealed class FailingJob : IUserInitiatedJob
    {
        public Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken)
            => throw new InvalidDataException("boom");
    }


    sealed class BlockingJob : IUserInitiatedJob
    {
        public static TaskCompletionSource Started = new();

        public async Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancelToken);
        }
    }


    /// <summary>A fake platform: records what was handed over, or refuses the submission.</summary>
    sealed class FakeJobManager(IServiceProvider services) : AbstractJobManager(services, NullLogger.Instance, new JobRegistrar(new ServiceCollection()))
    {
        public Exception? RefuseWith { get; set; }
        public List<UserInitiatedJobRequest> Submitted { get; } = new();
        public InProcessUserInitiatedJobContext? LastContext { get; private set; }

        public override Task<AccessState> RequestAccess() => Task.FromResult(AccessState.Available);

        protected override Task RunUserInitiatedOnPlatform(
            UserInitiatedJobRequest request,
            Func<IUserInitiatedJobContext, CancellationToken, Task> run,
            CancellationToken cancelToken
        )
        {
            if (this.RefuseWith != null)
                throw this.RefuseWith;

            this.Submitted.Add(request);
            this.LastContext = new InProcessUserInitiatedJobContext(request);
            return run(this.LastContext, cancelToken);
        }
    }


    static (FakeJobManager Manager, Dependency Dependency) CreateManager()
    {
        var dependency = new Dependency();
        var services = new ServiceCollection();
        services.AddSingleton(dependency);
        return (new FakeJobManager(services.BuildServiceProvider()), dependency);
    }


    [Fact]
    public async Task Manager_RunsJobWithConstructorInjectionAndDisposesIt()
    {
        var (manager, dependency) = CreateManager();
        ProgressJob.Disposed = false;

        var result = await manager.RunUserInitiated<ProgressJob>(Request);

        Assert.True(result.Success);
        Assert.Equal(typeof(ProgressJob), result.Job!.JobType);
        Assert.Equal(1, dependency.Runs);
        Assert.True(ProgressJob.Disposed);
        Assert.Single(manager.Submitted);
        Assert.Equal(100, manager.LastContext!.Completed);
        Assert.Equal("Halfway", manager.LastContext.Subtitle);
    }


    [Fact]
    public async Task Manager_JobExceptionBecomesResult()
    {
        var (manager, _) = CreateManager();
        var result = await manager.RunUserInitiated<FailingJob>(Request);

        Assert.False(result.Success);
        Assert.IsType<InvalidDataException>(result.Exception);
    }


    [Fact]
    public async Task Manager_RefusedSubmissionThrows()
    {
        var (manager, _) = CreateManager();
        manager.RefuseWith = new InvalidOperationException("not in the foreground");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunUserInitiated<ProgressJob>(Request));
        Assert.Equal("not in the foreground", ex.Message);

        // the identifier is released, so a retry is accepted
        manager.RefuseWith = null;
        var result = await manager.RunUserInitiated<ProgressJob>(Request);
        Assert.True(result.Success);
    }


    [Fact]
    public async Task Manager_InvalidRequestThrowsBeforeSubmitting()
    {
        var (manager, _) = CreateManager();
        await Assert.ThrowsAsync<ArgumentException>(() => manager.RunUserInitiated<ProgressJob>(new("bad id", "Title")));
        Assert.Empty(manager.Submitted);
    }


    [Fact]
    public async Task Manager_SameIdentifierCannotRunTwice()
    {
        var (manager, _) = CreateManager();
        BlockingJob.Started = new();
        using var cancel = new CancellationTokenSource();

        var first = manager.RunUserInitiated<BlockingJob>(Request, cancel.Token);
        await BlockingJob.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunUserInitiated<ProgressJob>(Request));

        // a different identifier is fine
        var other = await manager.RunUserInitiated<ProgressJob>(Request with { Identifier = "other" });
        Assert.True(other.Success);

        cancel.Cancel();
        var result = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Success);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
    }


    [Fact]
    public async Task Manager_CancelledBeforeStartIsAResult()
    {
        var (manager, _) = CreateManager();
        manager.RefuseWith = new OperationCanceledException();

        var result = await manager.RunUserInitiated<ProgressJob>(Request);
        Assert.False(result.Success);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
    }


    [Fact]
    public async Task NetJobManager_RunsInProcessAndIsNotSupported()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Dependency());
        var provider = services.BuildServiceProvider();
        using var manager = new JobManager(provider, NullLogger<IJobManager>.Instance, new FakeConnectivity(), new JobRegistrar(services));

        Assert.False(manager.IsUserInitiatedSupported);
        var result = await manager.RunUserInitiated<ProgressJob>(Request);
        Assert.True(result.Success);
    }


    sealed class FakeConnectivity : Shiny.Net.IConnectivity
    {
        public event EventHandler? Changed { add { } remove { } }
        public Shiny.Net.ConnectionTypes ConnectionTypes => Shiny.Net.ConnectionTypes.Wifi;
        public Shiny.Net.NetworkAccess Access => Shiny.Net.NetworkAccess.Internet;
    }


    sealed class BareJobManager : IJobManager
    {
        public Task<JobRunResult> RunJob(Type jobType, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IEnumerable<JobRunResult>> RunAll(CancellationToken cancelToken = default, bool runSequentially = false) => throw new NotImplementedException();
        public IReadOnlyDictionary<Type, JobRegistration> GetJobs() => new Dictionary<Type, JobRegistration>();
    }


    [Fact]
    public async Task ExistingImplementers_StillCompileAndReportUnsupported()
    {
        IJobManager manager = new BareJobManager();
        Assert.False(manager.IsUserInitiatedSupported);
        await Assert.ThrowsAsync<NotSupportedException>(() => manager.RunUserInitiated<ProgressJob>(Request));
    }


    [Fact]
    public void AddUserInitiatedJobs_RegistersManagerWithoutJobs()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Shiny.Net.IConnectivity>(new FakeConnectivity());
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddUserInitiatedJobs();
        services.AddUserInitiatedJobs(); // idempotent

        Assert.Single(services, x => x.ImplementationInstance is JobRegistrar);
        using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<IJobManager>();
        Assert.Empty(manager.GetJobs());
    }
}
