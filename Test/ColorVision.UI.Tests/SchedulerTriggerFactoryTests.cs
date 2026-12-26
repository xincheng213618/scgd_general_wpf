using ColorVision.Scheduler;
using Quartz;

namespace ColorVision.UI.Tests
{
    public sealed class SchedulerTriggerFactoryTests
    {
        private static readonly DateTimeOffset ScheduleBaseUtc =
            new(2026, 7, 26, 8, 0, 0, TimeSpan.Zero);

        [Fact]
        public void SimpleMultiple_PreservesLegacyAdditionalRepeatCount()
        {
            SchedulerInfo info = CreateInfo();
            info.Mode = JobExecutionMode.Simple;
            info.RepeatMode = JobRepeatMode.Multiple;
            info.RepeatCount = 3;
            info.Interval = TimeSpan.FromMinutes(2);

            SchedulerTriggerBuildResult result = SchedulerTriggerFactory.Build(info, ScheduleBaseUtc);

            Assert.True(result.Success, result.ErrorMessage);
            ISimpleTrigger trigger = Assert.IsAssignableFrom<ISimpleTrigger>(result.Trigger);
            Assert.Equal(3, trigger.RepeatCount);
            Assert.Equal(TimeSpan.FromMinutes(2), trigger.RepeatInterval);
        }

        private static SchedulerInfo CreateInfo()
        {
            return new SchedulerInfo
            {
                JobName = "test-job",
                GroupName = "test-group",
                JobType = typeof(TestJob),
                Mode = JobExecutionMode.Simple,
                RepeatMode = JobRepeatMode.Once,
                Priority = 5,
            };
        }

        private sealed class TestJob : IJob
        {
            public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
            {
                return ValueTask.CompletedTask;
            }
        }
    }
}
