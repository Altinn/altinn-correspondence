using Altinn.Correspondence.Integrations.Hangfire;
using Hangfire.Common;
using Hangfire.MemoryStorage;
using Hangfire.States;
using Microsoft.Extensions.Logging.Abstractions;

namespace Altinn.Correspondence.Tests.TestingIntegrations.Hangfire;

public class FilterRespectingDelayedJobSchedulerTests
{
    [Fact]
    public void PromoteDueJobs_PassesQueueFromScheduleEntryToStateChanger()
    {
        var storage = new MemoryStorage();
        var changer = new RecordingStateChanger();
        var scheduler = new FilterRespectingDelayedJobScheduler(
            changer,
            TimeSpan.FromSeconds(5),
            NullLogger<FilterRespectingDelayedJobScheduler>.Instance);

        using (var connection = storage.GetConnection())
        using (var transaction = connection.CreateWriteTransaction())
        {
            transaction.AddToSet("schedule", "live-migration:42", JobHelper.ToTimestamp(DateTime.UtcNow.AddMinutes(-2)));
            transaction.AddToSet("schedule", "7", JobHelper.ToTimestamp(DateTime.UtcNow.AddMinutes(-1)));
            transaction.Commit();
        }

        var promoted = scheduler.PromoteDueJobs(storage, CancellationToken.None);

        Assert.Equal(2, promoted);
        var byJob = changer.JobIds.Zip(changer.States).ToDictionary(pair => pair.First, pair => pair.Second);
        Assert.Equal("live-migration", Assert.IsType<EnqueuedState>(byJob["42"]).Queue);
        Assert.Equal(EnqueuedState.DefaultQueue, Assert.IsType<EnqueuedState>(byJob["7"]).Queue);
    }

    [Theory]
    [InlineData("live-migration:42", "live-migration", "42")]
    [InlineData("7", null, "7")]
    public void SplitScheduleEntry_SeparatesQueueFromJobId(string entry, string? queue, string jobId)
    {
        var split = FilterRespectingDelayedJobScheduler.SplitScheduleEntry(entry);

        Assert.Equal(queue, split.Queue);
        Assert.Equal(jobId, split.JobId);
    }

    private sealed class RecordingStateChanger : IBackgroundJobStateChanger
    {
        public List<string> JobIds { get; } = [];
        public List<IState> States { get; } = [];

        public IState ChangeState(StateChangeContext context)
        {
            JobIds.Add(context.BackgroundJobId);
            States.Add(context.NewState);

            using var transaction = context.Connection.CreateWriteTransaction();
            transaction.RemoveFromSet("schedule", context.BackgroundJobId);
            if (context.NewState is EnqueuedState enqueued && enqueued.Queue != EnqueuedState.DefaultQueue)
            {
                transaction.RemoveFromSet("schedule", enqueued.Queue + ":" + context.BackgroundJobId);
            }

            transaction.Commit();
            return context.NewState;
        }
    }
}
