using ColorVision.Engine.Services.Devices;
using ColorVision.Scheduler;
using Quartz;
using System.Reflection;

namespace ColorVision.UI.Tests;

public partial class ScheduledDeviceJobHelperTests
{
    [Fact]
    public void GetTimeout_ZeroMeansNoTimeout()
    {
        var schedulerInfo = new SchedulerInfo { TimeoutSeconds = 0 };

        Assert.Equal(Timeout.InfiniteTimeSpan, ScheduledDeviceJobHelper.GetTimeout(schedulerInfo));
    }

    private static IJobExecutionContext CreateJobContext(IJob job, string key, IJobConfig config, int timeoutSeconds = 0)
    {
        IJobDetail detail = JobBuilder.Create().OfType(job.GetType()).WithIdentity(key).Build();
        detail.JobDataMap["SchedulerInfo"] = new SchedulerInfo { Config = config, TimeoutSeconds = timeoutSeconds };
        var context = DispatchProxy.Create<IJobExecutionContext, JobContextProxy>();
        ((JobContextProxy)(object)context).Detail = detail;
        return context;
    }

    public class JobContextProxy : DispatchProxy
    {
        public IJobDetail Detail { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name == "get_JobDetail"
            ? Detail
            : throw new NotSupportedException(targetMethod?.Name);
    }
}
