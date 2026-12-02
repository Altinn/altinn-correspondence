using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Altinn.Correspondence.Integrations.Hangfire
{

    /// <summary>
    /// Periodically reads the unfetched jobqueue count and keeps a cheap in-memory estimate
    /// (last DB count + enqueues this replica let through since then).
    /// Fails open: if the query fails, the last known count is kept.
    /// </summary>
    public sealed class QueueDepthMonitor : BackgroundService
    {
        private const string CountSql =
            "SELECT count(*) FROM hangfire.jobqueue WHERE fetchedat IS NULL";

        private readonly NpgsqlDataSource _dataSource;
        private readonly EnqueueBackpressureOptions _options;
        private readonly ILogger<QueueDepthMonitor> _logger;

        private long _lastDbCount;
        private long _enqueuedSinceRefresh;

        public QueueDepthMonitor(
            NpgsqlDataSource dataSource,
            EnqueueBackpressureOptions options,
            ILogger<QueueDepthMonitor> logger)
        {
            _dataSource = dataSource;
            _options = options;
            _logger = logger;
        }

        public long EstimatedDepth =>
            Interlocked.Read(ref _lastDbCount) + Interlocked.Read(ref _enqueuedSinceRefresh);

        public void RecordEnqueue() => Interlocked.Increment(ref _enqueuedSinceRefresh);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(_options.RefreshInterval);
            do
            {
                try
                {
                    await using var cmd = _dataSource.CreateCommand(CountSql);
                    cmd.CommandTimeout = 10;
                    var count = (long)(await cmd.ExecuteScalarAsync(stoppingToken))!;

                    Interlocked.Exchange(ref _lastDbCount, count);
                    Interlocked.Exchange(ref _enqueuedSinceRefresh, 0);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to read hangfire.jobqueue depth; keeping last value");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
