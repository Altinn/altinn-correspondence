using Hangfire.States;
using System;
using System.Collections.Generic;
using System.Text;

namespace Altinn.Correspondence.Integrations.Hangfire
{
    /// <summary>
    /// Backpressure for Hangfire: when hangfire.jobqueue holds more unfetched jobs than
    /// the threshold, scheduled jobs that come due are pushed back into Scheduled
    /// (with jitter) instead of being enqueued.
    /// Only the Scheduled -> Enqueued transition is touched; direct BackgroundJob.Enqueue
    /// calls pass through untouched.
    /// Queue-targeted schedules are promoted by <see cref="FilterRespectingDelayedJobScheduler"/>,
    /// because Hangfire 1.8 moves a "queue:jobId" schedule entry straight onto the queue
    /// and never elects this state.
    /// </summary>
    public sealed class EnqueueBackpressureFilter : IElectStateFilter
    {
        private readonly QueueDepthMonitor _depth;
        private readonly EnqueueBackpressureOptions _options;

        public EnqueueBackpressureFilter(QueueDepthMonitor depth, EnqueueBackpressureOptions options)
        {
            _depth = depth;
            _options = options;
        }

        public void OnStateElection(ElectStateContext context)
        {
            if (context.CandidateState is not EnqueuedState) return;
            if (context.CurrentState != ScheduledState.StateName) return;

            // No fresh observation (startup, or DB refresh failing): don't gate at all,
            // so a stale high count can't defer jobs indefinitely.
            if (!_depth.TryGetEstimatedDepth(out var depth))
            {
                return;
            }

            if (depth < _options.Threshold)
            {
                // Count it locally so the gate closes within one refresh window,
                // even though the DB count is only refreshed periodically.
                _depth.RecordEnqueue();
                return;
            }

            var jitterSeconds = Random.Shared.Next(0, (int)_options.Jitter.TotalSeconds + 1);
            var delay = _options.BaseDelay + TimeSpan.FromSeconds(jitterSeconds);

            context.CandidateState = new ScheduledState(delay)
            {
                Reason = $"Deferred by backpressure: jobqueue depth ~{depth} >= {_options.Threshold}"
            };
        }
    }
}
