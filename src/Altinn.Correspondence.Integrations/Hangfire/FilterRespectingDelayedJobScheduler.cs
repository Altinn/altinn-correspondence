using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.Logging;

namespace Altinn.Correspondence.Integrations.Hangfire;

/// <summary>
/// Promotes due scheduled jobs through <see cref="IBackgroundJobStateChanger"/>.
/// Hangfire 1.8's <see cref="DelayedJobScheduler"/> does not: when a job was scheduled
/// onto a queue, the schedule-set entry is "queue:jobId" and the scheduler inserts the
/// jobqueue row directly, so <see cref="IElectStateFilter"/> never runs.
/// </summary>
public sealed class FilterRespectingDelayedJobScheduler : IBackgroundProcess
{
    private const int BatchSize = 1000;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(1);

    private readonly IBackgroundJobStateChanger _stateChanger;
    private readonly TimeSpan _pollingDelay;
    private readonly ILogger<FilterRespectingDelayedJobScheduler> _logger;

    public FilterRespectingDelayedJobScheduler(
        IBackgroundJobStateChanger stateChanger,
        TimeSpan pollingDelay,
        ILogger<FilterRespectingDelayedJobScheduler> logger)
    {
        _stateChanger = stateChanger;
        _pollingDelay = pollingDelay;
        _logger = logger;
    }

    public void Execute(BackgroundProcessContext context)
    {
        int jobsProcessed;
        do
        {
            jobsProcessed = PromoteDueJobs(context.Storage, context.StoppingToken, context.ServerId);
        }
        while (jobsProcessed > 0 && !context.IsStopping);

        context.Wait(_pollingDelay);
    }

    internal int PromoteDueJobs(JobStorage storage, CancellationToken cancellationToken, string? serverId = null)
    {
        try
        {
            using var connection = storage.GetConnection();
            using var _ = connection.AcquireDistributedLock("locks:schedulepoller", LockTimeout);
            return PromoteDueJobs(storage, connection, cancellationToken, serverId);
        }
        catch (DistributedLockTimeoutException)
        {
            _logger.LogDebug("Schedule poller lock is held by another server");
            return 0;
        }
    }

    private int PromoteDueJobs(
        JobStorage storage,
        IStorageConnection connection,
        CancellationToken cancellationToken,
        string? serverId)
    {
        var now = connection is JobStorageConnection storageConnection
            && storage.HasFeature(JobStorageFeatures.Connection.GetUtcDateTime)
            ? storageConnection.GetUtcDateTime()
            : DateTime.UtcNow;
        var timestamp = JobHelper.ToTimestamp(now);
        var jobsProcessed = 0;

        for (var i = 0; i < BatchSize; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = connection.GetFirstByLowestScoreFromSet("schedule", 0, timestamp);
            if (entry == null)
            {
                break;
            }

            Promote(storage, connection, entry, cancellationToken, serverId);
            jobsProcessed++;
        }

        if (jobsProcessed > 0)
        {
            _logger.LogDebug("Promoted {Count} scheduled job(s) through the state changer", jobsProcessed);
        }

        return jobsProcessed;
    }

    private void Promote(
        JobStorage storage,
        IStorageConnection connection,
        string entry,
        CancellationToken cancellationToken,
        string? serverId)
    {
        var (queue, jobId) = SplitScheduleEntry(entry);
        var enqueued = queue == null
            ? new EnqueuedState { Reason = $"Triggered by {nameof(FilterRespectingDelayedJobScheduler)}" }
            : new EnqueuedState(queue) { Reason = $"Triggered by {nameof(FilterRespectingDelayedJobScheduler)}" };

        try
        {
            var applied = ChangeState(storage, connection, jobId, enqueued, cancellationToken, serverId);
            if (applied == null)
            {
                RemoveUnlessStillScheduled(connection, entry, jobId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to enqueue scheduled job {JobId}", jobId);
            try
            {
                ChangeState(
                    storage,
                    connection,
                    jobId,
                    new FailedState(ex) { Reason = "Failed to move the scheduled job onto the queue" },
                    cancellationToken,
                    serverId);
            }
            catch (Exception failEx) when (failEx is not OperationCanceledException)
            {
                _logger.LogError(failEx, "Removing schedule entry {Entry} after failing to mark job {JobId} as failed", entry, jobId);
                RemoveFromSchedule(connection, entry);
            }
        }
    }

    private IState? ChangeState(
        JobStorage storage,
        IStorageConnection connection,
        string jobId,
        IState state,
        CancellationToken cancellationToken,
        string? serverId)
    {
        var context = new StateChangeContext(
            storage,
            connection,
            jobId,
            state,
            [ScheduledState.StateName],
            cancellationToken);
        if (serverId != null)
        {
            context.ServerId = serverId;
        }

        return _stateChanger.ChangeState(context);
    }

    private void RemoveUnlessStillScheduled(IStorageConnection connection, string entry, string jobId)
    {
        var jobData = connection.GetJobData(jobId);
        if (jobData != null && ScheduledState.StateName.Equals(jobData.State, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RemoveFromSchedule(connection, entry);
        _logger.LogWarning("Removed schedule entry {Entry} because the job is missing or no longer scheduled", entry);
    }

    private static void RemoveFromSchedule(IStorageConnection connection, string entry)
    {
        using var transaction = connection.CreateWriteTransaction();
        transaction.RemoveFromSet("schedule", entry);
        transaction.Commit();
    }

    internal static (string? Queue, string JobId) SplitScheduleEntry(string entry)
    {
        var colonIndex = entry.IndexOf(':');
        if (colonIndex < 0)
        {
            return (null, entry);
        }

        return (entry[..colonIndex], entry[(colonIndex + 1)..]);
    }
}
