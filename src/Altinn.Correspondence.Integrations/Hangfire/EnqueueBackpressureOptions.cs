using System;
using System.Collections.Generic;
using System.Text;

namespace Altinn.Correspondence.Integrations.Hangfire
{
    public sealed class EnqueueBackpressureOptions
    {
        /// <summary>Unfetched jobqueue rows above which scheduled jobs are deferred.</summary>
        public long Threshold { get; init; } = 25_000;

        /// <summary>Minimum deferral when the gate is closed.</summary>
        public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMinutes(5);

        /// <summary>Random extra deferral, so deferred jobs don't all come back at once.</summary>
        public TimeSpan Jitter { get; init; } = TimeSpan.FromMinutes(10);

        /// <summary>How often the real queue depth is read from the database.</summary>
        public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(15);

        /// <summary>
        /// How old the last successful DB read may be before the estimate is treated as unusable
        /// and gating is bypassed.
        /// </summary>
        public TimeSpan MaxStaleness { get; init; } = TimeSpan.FromMinutes(1);
    }
}
