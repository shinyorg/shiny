using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shiny.Locations;
using Xunit;

namespace Shiny.Notifications.Tests;


public class IntervalTriggerRuleTests
{
    static FakeTimeProvider Clock(int year, int month, int day, int hour = 10)
        => new(new DateTimeOffset(year, month, day, hour, 0, 0, TimeSpan.Zero));


    [Fact]
    public void Monthly_NextIsThisMonth_WhenDayIsAhead()
    {
        var t = new IntervalTrigger { DayOfMonth = 15, TimeOfDay = TimeSpan.FromHours(9), TimeProvider = Clock(2024, 6, 1) };
        Assert.Equal(new DateTimeOffset(2024, 6, 15, 9, 0, 0, TimeSpan.Zero), t.GetNextOccurrence());
    }


    [Fact]
    public void Monthly_Day31_SkipsShortMonths()
    {
        var t = new IntervalTrigger { DayOfMonth = 31, TimeOfDay = TimeSpan.FromHours(9), TimeProvider = Clock(2024, 4, 1) };
        // April has 30 days - the next 31st is in May
        Assert.Equal(new DateTimeOffset(2024, 5, 31, 9, 0, 0, TimeSpan.Zero), t.GetNextOccurrence());
    }


    [Fact]
    public void Yearly_Feb29_FindsNextLeapYear()
    {
        var t = new IntervalTrigger { Month = 2, DayOfMonth = 29, TimeOfDay = TimeSpan.FromHours(8), TimeProvider = Clock(2025, 1, 1) };
        Assert.Equal(new DateTimeOffset(2028, 2, 29, 8, 0, 0, TimeSpan.Zero), t.GetNextOccurrence());
    }


    [Fact]
    public void Interval_StartAt_InFuture_IsFirstFire()
    {
        var clock = Clock(2024, 6, 1);
        var start = new DateTimeOffset(2024, 6, 3, 7, 0, 0, TimeSpan.Zero);
        var t = new IntervalTrigger { Interval = TimeSpan.FromHours(6), StartAt = start, TimeProvider = clock };
        Assert.Equal(start, t.GetNextOccurrence());
    }


    [Fact]
    public void Interval_StartAt_InPast_StaysOnTheAnchorGrid()
    {
        // anchored 07:00, every 6 hours: 07, 13, 19 ... - at 10:00 the next is 13:00, not 16:00
        var t = new IntervalTrigger
        {
            Interval = TimeSpan.FromHours(6),
            StartAt = new DateTimeOffset(2024, 6, 1, 7, 0, 0, TimeSpan.Zero),
            TimeProvider = Clock(2024, 6, 1, 10)
        };
        Assert.Equal(new DateTimeOffset(2024, 6, 1, 13, 0, 0, TimeSpan.Zero), t.GetNextOccurrence());
    }


    [Fact]
    public void CalendarRule_StartAt_NothingBeforeIt()
    {
        var t = new IntervalTrigger
        {
            TimeOfDay = TimeSpan.FromHours(9),
            StartAt = new DateTimeOffset(2024, 6, 10, 0, 0, 0, TimeSpan.Zero),
            TimeProvider = Clock(2024, 6, 1)
        };
        Assert.Equal(new DateTimeOffset(2024, 6, 10, 9, 0, 0, TimeSpan.Zero), t.GetNextOccurrence());
    }


    [Fact]
    public void EndAt_NoOccurrenceAfterIt()
    {
        var clock = Clock(2024, 6, 1);
        var t = new IntervalTrigger
        {
            TimeOfDay = TimeSpan.FromHours(9),
            EndAt = new DateTimeOffset(2024, 6, 3, 12, 0, 0, TimeSpan.Zero),
            TimeProvider = clock
        };

        var all = t.GetOccurrences(clock.GetUtcNow(), 10);
        Assert.Equal(2, all.Count);
        Assert.Equal(new DateTimeOffset(2024, 6, 3, 9, 0, 0, TimeSpan.Zero), all[^1]);

        clock.SetUtcNow(new DateTimeOffset(2024, 6, 3, 10, 0, 0, TimeSpan.Zero));
        Assert.Null(t.GetNextOccurrence());
        Assert.Throws<InvalidOperationException>(() => t.CalculateNextAlarm());
    }


    [Fact]
    public void IsOpenEnded_OnlyForUnanchoredRules()
    {
        Assert.True(new IntervalTrigger { Interval = TimeSpan.FromHours(1) }.IsOpenEnded);
        Assert.True(new IntervalTrigger { TimeOfDay = TimeSpan.FromHours(1), StartAt = DateTimeOffset.UtcNow.AddDays(1) }.IsOpenEnded);
        Assert.False(new IntervalTrigger { Interval = TimeSpan.FromHours(1), StartAt = DateTimeOffset.UtcNow }.IsOpenEnded);
        Assert.False(new IntervalTrigger { TimeOfDay = TimeSpan.FromHours(1), EndAt = DateTimeOffset.UtcNow.AddDays(1) }.IsOpenEnded);
    }


    [Theory]
    [InlineData(31, null, true, null)]        // DayOfMonth needs TimeOfDay
    [InlineData(0, null, false, null)]        // out of range
    [InlineData(32, null, false, null)]
    [InlineData(15, 13, false, null)]         // bad month
    [InlineData(30, 2, false, null)]          // February never has 30
    [InlineData(10, null, false, DayOfWeek.Monday)] // with DayOfWeek
    public void Assert_InvalidCalendarRules_Throw(int day, int? month, bool noTime, DayOfWeek? dow)
    {
        var t = new IntervalTrigger
        {
            DayOfMonth = day,
            Month = month,
            DayOfWeek = dow,
            TimeOfDay = noTime ? null : TimeSpan.FromHours(9)
        };
        Assert.Throws<InvalidOperationException>(() => t.AssertValid());
    }


    [Fact]
    public void Assert_MonthWithoutDay_Throws()
        => Assert.Throws<InvalidOperationException>(() => new IntervalTrigger { Month = 3, TimeOfDay = TimeSpan.FromHours(9) }.AssertValid());


    [Fact]
    public void Assert_Feb29Yearly_IsValid()
        => new IntervalTrigger { Month = 2, DayOfMonth = 29, TimeOfDay = TimeSpan.FromHours(9) }.AssertValid();


    [Fact]
    public void Assert_EndAtBeforeStartAt_Throws()
    {
        var t = new IntervalTrigger
        {
            Interval = TimeSpan.FromHours(1),
            StartAt = DateTimeOffset.UtcNow.AddDays(2),
            EndAt = DateTimeOffset.UtcNow.AddDays(1)
        };
        Assert.Throws<InvalidOperationException>(() => t.AssertValid());
    }


    [Fact]
    public void Assert_EndAtInPast_Throws()
        => Assert.Throws<InvalidOperationException>(() => new IntervalTrigger { Interval = TimeSpan.FromHours(1), EndAt = DateTimeOffset.UtcNow.AddMinutes(-1) }.AssertValid());
}


public class GeofenceTriggerRuleTests
{
    static GeofenceTrigger Valid() => new()
    {
        Center = new Position(43.6, -79.4),
        Radius = Distance.FromMeters(200)
    };


    [Fact]
    public void Defaults_EntryOnly()
    {
        var t = Valid();
        Assert.True(t.NotifyOnEntry);
        Assert.False(t.NotifyOnExit);
        t.AssertValid();
    }


    [Fact]
    public void NeitherEntryNorExit_Throws()
    {
        var t = Valid();
        t.NotifyOnEntry = false;
        Assert.Throws<InvalidOperationException>(() => t.AssertValid());
    }


    [Fact]
    public void ExitOnly_IsValid()
    {
        var t = Valid();
        t.NotifyOnEntry = false;
        t.NotifyOnExit = true;
        t.AssertValid();
    }


    [Fact]
    public void ExpiresAt_InPast_Throws()
    {
        var t = Valid();
        t.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        Assert.Throws<InvalidOperationException>(() => t.AssertValid());
    }


    [Fact]
    public void IsExpired_ComparesToNow()
    {
        var t = Valid();
        Assert.False(t.IsExpired(DateTimeOffset.UtcNow));

        t.ExpiresAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.True(t.IsExpired(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.False(t.IsExpired(new DateTimeOffset(2023, 12, 31, 0, 0, 0, TimeSpan.Zero)));
    }
}


public class PresentationTests
{
    [Fact]
    public void Proposed_DefaultsToPlatform()
        => Assert.Equal(NotificationPresentation.Default, new Notification().GetProposedPresentation(NotificationPresentation.Default));


    [Fact]
    public void Proposed_Silent_IsListAndBadge()
        => Assert.Equal(
            NotificationPresentation.List | NotificationPresentation.Badge,
            new Notification { Silent = true }.GetProposedPresentation(NotificationPresentation.Default)
        );


    [Fact]
    public void Proposed_PresentationWinsOverSilent()
        => Assert.Equal(
            NotificationPresentation.Banner,
            new Notification { Silent = true, Presentation = NotificationPresentation.Banner }.GetProposedPresentation(NotificationPresentation.Default)
        );


    [Fact]
    public async Task Resolve_ChainsDelegates_AndSurvivesAThrow()
    {
        var delegates = new INotificationDelegate[]
        {
            new PresentingDelegate(p => p & ~NotificationPresentation.Sound),
            new PresentingDelegate(_ => throw new InvalidOperationException("boom")),
            new PresentingDelegate(p => p & ~NotificationPresentation.Banner)
        };

        var result = await delegates.ResolvePresentation(new Notification(), NotificationPresentation.Default, NullLogger.Instance);
        Assert.Equal(NotificationPresentation.List | NotificationPresentation.Badge, result);
    }


    [Fact]
    public async Task DefaultInterfaceMembers_AreNoOps()
    {
        INotificationDelegate d = new PresentingDelegate(p => p);
        var n = new Notification();
        await d.OnReceived(n);
        await d.OnDismissed(n);
        await d.OnAccessChanged(AccessState.Denied);
    }


    class PresentingDelegate(Func<NotificationPresentation, NotificationPresentation> map) : INotificationDelegate
    {
        public Task OnEntry(NotificationResponse response) => Task.CompletedTask;

        public ValueTask<NotificationPresentation> OnPresenting(Notification notification, NotificationPresentation proposed)
            => ValueTask.FromResult(map(proposed));
    }
}


public class CancelHelperTests
{
    [Fact]
    public async Task CancelPredicate_MatchesPendingAndDelivered_Distinct()
    {
        var manager = new FakeManager();
        manager.Pending.AddRange([new Notification { Id = 1, Channel = "a" }, new Notification { Id = 2, Channel = "b" }]);
        manager.Delivered.AddRange([new Notification { Id = 1, Channel = "a" }, new Notification { Id = 3, Channel = "a" }]);

        var count = await manager.Cancel(x => x.Channel == "a");

        Assert.Equal(2, count);
        Assert.Equal([(1, CancelScope.All), (3, CancelScope.All)], manager.Cancelled);
    }


    [Fact]
    public async Task CancelPredicate_DisplayedOnly_IgnoresPending()
    {
        var manager = new FakeManager();
        manager.Pending.Add(new Notification { Id = 1 });
        manager.Delivered.Add(new Notification { Id = 2 });

        var count = await manager.Cancel(_ => true, CancelScope.DisplayedOnly);

        Assert.Equal(1, count);
        Assert.Equal([(2, CancelScope.DisplayedOnly)], manager.Cancelled);
    }


    [Fact]
    public async Task CancelIds_Deduplicates()
    {
        var manager = new FakeManager();
        await manager.Cancel([5, 5, 6], CancelScope.Pending);
        Assert.Equal([(5, CancelScope.Pending), (6, CancelScope.Pending)], manager.Cancelled);
    }


    [Fact]
    public async Task DefaultAccessStatus_UsesCurrentAccess()
    {
        INotificationManager manager = new FakeManager();
        var status = await manager.GetAccessStatus();
        Assert.Equal(AccessState.Restricted, status.State);
        Assert.Null(status.ExactAlarms);
    }


    class FakeManager : INotificationManager
    {
        public List<Notification> Pending { get; } = new();
        public List<Notification> Delivered { get; } = new();
        public List<(int, CancelScope)> Cancelled { get; } = new();

        public void AddChannel(Channel channel) { }
        public void RemoveChannel(string channelId) { }
        public void ClearChannels() { }
        public Channel? GetChannel(string channelId) => null;
        public IList<Channel> GetChannels() => [];
        public Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification) => Task.FromResult(AccessState.Restricted);
        public Task<AccessState> RequestAccess(AccessRequestFlags flags = AccessRequestFlags.Notification) => Task.FromResult(AccessState.Restricted);
        public Task<Notification>? GetNotification(int notificationId) => null;
        public Task Cancel(int id) => this.Cancel(id, CancelScope.All);
        public Task Cancel(CancelScope cancelScope = CancelScope.All) => Task.CompletedTask;
        public Task<IList<Notification>> GetPendingNotifications() => Task.FromResult((IList<Notification>)this.Pending);
        public Task Send(Notification notification) => Task.CompletedTask;
        public Task<IList<DeliveredNotification>> GetDeliveredNotifications()
            => Task.FromResult((IList<DeliveredNotification>)this.Delivered.Select(x => new DeliveredNotification(x, DateTimeOffset.UtcNow)).ToList());

        public Task Cancel(int id, CancelScope scope)
        {
            this.Cancelled.Add((id, scope));
            return Task.CompletedTask;
        }

        public NotificationResponse? LaunchResponse => null;
        public Task<bool> OpenSettings(string? channelId = null) => Task.FromResult(false);
    }
}


public class ImageDataTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "shiny-notification-imagedata-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.root))
            Directory.Delete(this.root, true);
    }


    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
    static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0];


    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ".jpg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, ".png")]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }, ".gif")]
    [InlineData(new byte[] { 0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c' }, ".heic")]
    [InlineData(new byte[] { 1, 2, 3, 4 }, null)]
    public void Sniff(byte[] bytes, string? ext) => Assert.Equal(ext, NotificationImages.SniffExtension(bytes));


    [Fact]
    public async Task ImageData_IsWrittenWithSniffedExtension()
    {
        var path = await NotificationImages.TryStore(new Notification { ImageData = Png }, this.root, "1", NullLogger.Instance);
        Assert.Equal(Path.Combine(this.root, "1.png"), path);
        Assert.Equal(Png, File.ReadAllBytes(path!));
    }


    [Fact]
    public async Task ImageUri_WinsOverImageData()
    {
        Directory.CreateDirectory(this.root);
        var source = Path.Combine(this.root, "src.gif");
        File.WriteAllBytes(source, [1, 2, 3]);

        var path = await NotificationImages.TryStore(new Notification { ImageUri = source, ImageData = Png }, Path.Combine(this.root, "store"), "2", NullLogger.Instance);
        Assert.EndsWith("2.gif", path);
    }


    [Fact]
    public async Task Resource_UsesTheLoader()
    {
        string? asked = null;
        var path = await NotificationImages.TryStore(
            new Notification { ImageUri = "resource://logo" },
            this.root,
            "3",
            NullLogger.Instance,
            name => { asked = name; return Jpeg; }
        );
        Assert.Equal("logo", asked);
        Assert.EndsWith("3.jpg", path);
    }


    [Fact]
    public async Task Resource_Missing_ReturnsNull_AndDeletesOldImage()
    {
        Directory.CreateDirectory(this.root);
        File.WriteAllBytes(Path.Combine(this.root, "4.png"), Png);

        var path = await NotificationImages.TryStore(new Notification { ImageUri = "resource://nope" }, this.root, "4", NullLogger.Instance, _ => null);
        Assert.Null(path);
        Assert.Null(NotificationImages.Find(this.root, "4"));
    }


    [Fact]
    public async Task NoImage_DeletesOldImage()
    {
        Directory.CreateDirectory(this.root);
        File.WriteAllBytes(Path.Combine(this.root, "5.png"), Png);

        Assert.Null(await NotificationImages.TryStore(new Notification(), this.root, "5", NullLogger.Instance));
        Assert.Null(NotificationImages.Find(this.root, "5"));
    }


    [Fact]
    public void HasImage()
    {
        Assert.False(new Notification().HasImage());
        Assert.True(new Notification { ImageData = Png }.HasImage());
        Assert.True(new Notification { ImageUri = "https://x/y.png" }.HasImage());
    }
}
