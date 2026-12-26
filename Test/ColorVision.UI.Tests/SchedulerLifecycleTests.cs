using ColorVision.Scheduler;
using ColorVision.Scheduler.Data;
using Quartz;
using System.IO;
using System.Threading.Channels;
using SchedulerStatus = ColorVision.Scheduler.SchedulerStatus;

namespace ColorVision.UI.Tests;

// These tests protect schedule exhaustion/restart boundaries using real Quartz
// and the production listener, with no host startup, device jobs or real database.
public sealed class SchedulerLifecycleTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), nameof(SchedulerLifecycleTests), Guid.NewGuid().ToString("N"));
    private readonly Channel<JobExecutionRecord> _executions = Channel.CreateUnbounded<JobExecutionRecord>();
    private StandaloneSchedulerFactory _factory = null!;
    private IScheduler _scheduler = null!;
    private QuartzSchedulerManager _manager = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _factory = QuartzSchedulerBuilder.Create(builder =>
        {
            builder.ConfigureScheduler(options => options.InstanceName = $"lifecycle-{Guid.NewGuid():N}");
            builder.UseDefaultThreadPool(1);
            builder.UseInMemoryStore(_ => { });
        }).Build();
        _scheduler = await _factory.GetScheduler();
        _manager = new QuartzSchedulerManager(_scheduler, Path.Combine(_directory, "tasks.json"));
        _manager.Listener = new TaskExecutionListener(_manager, record => _executions.Writer.TryWrite(record));
        _manager.Listener.AttachTo(_scheduler.ListenerManager);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_RegistersNoAutomaticTriggerAndKeepsManualRunAvailable(bool completed)
    {
        SchedulerInfo info = CreateInfo();
        info.HasScheduleCheckpoint = true;
        info.ScheduleCompleted = completed;
        info.ScheduledFireCount = completed ? 1 : 0;
        info.Status = SchedulerStatus.Running;
        info.PreviousFireTime = "2026/10/10 08:00:00";
        _manager.TaskInfos.Add(info);
        await _manager.RestoreJob(info);
        await _scheduler.Start();

        var key = new JobKey(info.JobName, info.GroupName);
        Assert.Empty(await _scheduler.GetTriggersOfJob(key));
        Assert.Equal(completed ? SchedulerStatus.Completed : SchedulerStatus.Paused, info.Status);
        Assert.Equal("2026/10/10 08:00:00", info.PreviousFireTime);
        await _scheduler.TriggerJob(key);
        await NextExecution();
        Assert.Equal(completed ? 1 : 0, info.ScheduledFireCount);
        Assert.Equal(completed, info.ScheduleCompleted);
        // Quartz can still expose the completed manual trigger when the listener returns.
        Assert.DoesNotContain(await _scheduler.GetTriggersOfJob(key), trigger => trigger.NextFireTimeUtc.HasValue);
    }

    [Fact]
    public async Task MissingPrimary_RecoversTheBackupWithoutArmingIt()
    {
        string path = Path.Combine(_directory, "tasks.json");
        SchedulerInfo saved = CreateInfo();
        saved.HasScheduleCheckpoint = true;
        saved.Status = SchedulerStatus.Running;
        SchedulerTaskSerializer.SaveToFile(path + ".bak", [saved]);
        byte[] backup = File.ReadAllBytes(path + ".bak");

        Assert.NotNull(_manager.LoadTaskDefinitions());

        SchedulerInfo recovered = Assert.Single(_manager.TaskInfos);
        Assert.Equal(saved.JobName, recovered.JobName);
        Assert.Equal(SchedulerStatus.Paused, recovered.Status);
        Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
        Assert.Equal(saved.JobName, Assert.Single(SchedulerTaskSerializer.LoadFromFile(path)).JobName);
        await _manager.RestoreJob(recovered);
        Assert.Empty(await _scheduler.GetTriggersOfJob(new JobKey(recovered.JobName, recovered.GroupName)));
    }

    [Theory]
    [InlineData("{\"$values\":[")]
    [InlineData("null")]
    [InlineData("{\"$type\":\"Missing.TaskList, Missing.SchedulerJobs\",\"$values\":[]}")]
    public async Task UnreadablePrimary_PreservesItAndItsBackupUntilValidReload(string invalidJson)
    {
        string path = Path.Combine(_directory, "tasks.json");
        SchedulerInfo previous = CreateInfo();
        SchedulerTaskSerializer.SaveToFile(path + ".bak", [previous]);
        File.WriteAllText(path, invalidJson);
        byte[] backup = File.ReadAllBytes(path + ".bak");

        Assert.NotNull(_manager.LoadTaskDefinitions());
        Assert.Empty(_manager.TaskInfos);
        var replacement = CreateInfo();
        replacement.JobName = "replacement";
        SchedulerOperationResult rejected = await _manager.CreateJob(replacement);
        Assert.False(rejected.Success);
        Assert.Empty(_manager.TaskInfos);
        Assert.False(await _scheduler.Exists(new JobKey(replacement.JobName, replacement.GroupName)));
        Assert.Equal(invalidJson, File.ReadAllText(path));
        Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));

        File.Copy(path + ".bak", path, overwrite: true);
        Assert.Null(_manager.LoadTaskDefinitions());
        Assert.Equal(previous.JobName, Assert.Single(_manager.TaskInfos).JobName);
        Assert.True((await _manager.CreateJob(replacement)).Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPauseSave_LeavesRequestedSchedulesPaused(bool pauseAll)
    {
        SchedulerInfo first = CreateInfo();
        first.IsDelayed = true;
        first.Delay = TimeSpan.FromHours(1);
        SchedulerInfo second = CreateInfo();
        second.JobName = "second-job";
        second.IsDelayed = true;
        second.Delay = TimeSpan.FromHours(1);
        Assert.True((await _manager.CreateJob(first)).Success);
        Assert.True((await _manager.CreateJob(second)).Success);
        await _scheduler.Start();
        var firstTrigger = new TriggerKey($"{first.JobName}-trigger", first.GroupName);
        var secondTrigger = new TriggerKey($"{second.JobName}-trigger", second.GroupName);
        Assert.Equal(TriggerState.Normal, await _scheduler.GetTriggerState(firstTrigger));
        Assert.Equal(TriggerState.Normal, await _scheduler.GetTriggerState(secondTrigger));
        string path = Path.Combine(_directory, "tasks.json");
        Task Pause() => pauseAll ? _manager.PauseAll() : _manager.StopJob(first.JobName, first.GroupName);

        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Pause);
            Assert.Equal(TriggerState.Paused, await _scheduler.GetTriggerState(firstTrigger));
            Assert.Equal(pauseAll ? TriggerState.Paused : TriggerState.Normal, await _scheduler.GetTriggerState(secondTrigger));
            Assert.Equal(SchedulerStatus.Paused, first.Status);
            Assert.Equal(pauseAll ? SchedulerStatus.Paused : SchedulerStatus.Ready, second.Status);
        }

        Assert.All(SchedulerTaskSerializer.LoadFromFile(path), task => Assert.Equal(SchedulerStatus.Ready, task.Status));
        await Pause();
        var saved = SchedulerTaskSerializer.LoadFromFile(path);
        Assert.Equal(SchedulerStatus.Paused, saved.Single(task => task.JobName == first.JobName).Status);
        Assert.Equal(pauseAll ? SchedulerStatus.Paused : SchedulerStatus.Ready, saved.Single(task => task.JobName == second.JobName).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRemovalSave_RestoresNextFireAndRemainingRepetitions(bool paused)
    {
        SchedulerInfo info = CreateInfo();
        info.RepeatMode = JobRepeatMode.Multiple;
        info.RepeatCount = 2;
        info.Interval = TimeSpan.FromHours(1);
        Assert.True((await _manager.CreateJob(info)).Success);
        await _scheduler.Start();
        await NextExecution();
        await _scheduler.Standby();
        if (paused) await _manager.StopJob(info.JobName, info.GroupName);

        var key = new JobKey(info.JobName, info.GroupName);
        ISimpleTrigger original = Assert.IsAssignableFrom<ISimpleTrigger>(Assert.Single(await _scheduler.GetTriggersOfJob(key)));
        DateTimeOffset next = Assert.IsType<DateTimeOffset>(original.NextFireTimeUtc);
        Assert.Equal(info.NextScheduledFireTimeUtc, next);
        Assert.Equal(1, info.ScheduledFireCount);
        Assert.Equal(1, original.TimesTriggered);

        string path = Path.Combine(_directory, "tasks.json");
        byte[] saved = File.ReadAllBytes(path);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.RemoveJob(info.JobName, info.GroupName));

        Assert.Same(info, Assert.Single(_manager.TaskInfos));
        Assert.Equal(saved, File.ReadAllBytes(path));
        ISimpleTrigger restored = Assert.IsAssignableFrom<ISimpleTrigger>(Assert.Single(await _scheduler.GetTriggersOfJob(key)));
        Assert.Equal(next, restored.NextFireTimeUtc);
        Assert.Equal(2, restored.RepeatCount + 1 - restored.TimesTriggered);
        Assert.Equal(paused ? TriggerState.Paused : TriggerState.Normal, await _scheduler.GetTriggerState(restored.Key));
    }

    private async Task NextExecution()
    {
        // A timeout fails a hung test; correctness assertions use completed
        // callbacks and trigger state rather than sleeps or timing tolerances.
        JobExecutionRecord record = await _executions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(record.Success, record.Message);
    }

    private static SchedulerInfo CreateInfo() => new()
    {
        JobName = "test-job",
        GroupName = "test-group",
        JobType = typeof(NoOpJob),
        Mode = JobExecutionMode.Simple,
        RepeatMode = JobRepeatMode.Once,
    };

    public sealed class NoOpJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _scheduler.Shutdown(waitForJobsToComplete: true);
        await _factory.DisposeAsync();
        // The fixture creates this unique absolute directory under Temp only.
        Directory.Delete(_directory, recursive: true);
    }
}
