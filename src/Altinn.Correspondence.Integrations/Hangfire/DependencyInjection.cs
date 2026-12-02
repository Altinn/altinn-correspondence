using Altinn.Correspondence.Core.Options;
using Altinn.Correspondence.Integrations.Slack;
using Hangfire;
using Hangfire.AspNetCore;
using Hangfire.Client;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.Server;
using Hangfire.States;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Altinn.Correspondence.Integrations.Hangfire;
public static class DependencyInjection
{
    public static void ConfigureHangfire(this IServiceCollection services, IConfiguration config)
    {
        var generalSettings = new GeneralSettings();
        config.GetSection(nameof(GeneralSettings)).Bind(generalSettings);
        services.AddSingleton<IConnectionFactory, HangfireConnectionFactory>();
        var backpressureOptions = new EnqueueBackpressureOptions { Threshold = 25_000 };
        services.AddSingleton(backpressureOptions);
        services.AddSingleton<QueueDepthMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<QueueDepthMonitor>());
        services.AddSingleton<EnqueueBackpressureFilter>();
        services.AddSingleton(sp => new FilterRespectingDelayedJobScheduler(
            new BackgroundJobStateChanger(JobFilterProviders.Providers),
            TimeSpan.FromSeconds(5),
            sp.GetRequiredService<ILogger<FilterRespectingDelayedJobScheduler>>()));
        services.AddHangfire((provider, config) =>
        {
            config.UsePostgreSqlStorage(
                c => c.UseConnectionFactory(provider.GetService<IConnectionFactory>()),
                new PostgreSqlStorageOptions
                {
                    // Default fixed timeout is 30 minutes; sliding heartbeats keep long-running
                    // jobs (e.g. daily summary report) from being requeued while the worker is alive.
                    UseSlidingInvisibilityTimeout = true
                });
            config.UseLogProvider(new AspNetCoreLogProvider(provider.GetRequiredService<ILoggerFactory>()));
            config.UseFilter(new HangfireAppRequestFilter());
            config.UseSerializerSettings(new JsonSerializerSettings { ReferenceLoopHandling = ReferenceLoopHandling.Ignore });
            config.UseFilter(provider.GetRequiredService<EnqueueBackpressureFilter>());
            config.UseFilter(new BackgroundJobClientFilter());
            config.UseFilter(new BackgroundJobServerFilter());
            config.UseFilter(
                new SlackExceptionHandler(
                    provider.GetRequiredService<SlackExceptionNotificationHandler>(),
                    provider.GetRequiredService<ILogger<SlackExceptionHandler>>())
                );
        });

        // Lightweight servers run workers only. Hangfire's own delayed-job scheduler
        // would move a queue-targeted schedule entry ("queue:jobId") straight onto the
        // queue and skip EnqueueBackpressureFilter. Promotion is done by the server below.
        services.AddHangfireServer(options =>
        {
            options.IsLightweightServer = true;
            options.WorkerCount = generalSettings.WorkerCountPerReplica;
            options.SchedulePollingInterval = TimeSpan.FromSeconds(5);
            options.Queues = [HangfireQueues.Default];
        });

        if (generalSettings.MigrationWorkerCountPerReplica > 0)
        {
            services.AddHangfireServer(options =>
            {
                options.IsLightweightServer = true;
                options.SchedulePollingInterval = TimeSpan.FromSeconds(5);
                options.WorkerCount = generalSettings.MigrationWorkerCountPerReplica;
                options.Queues = [HangfireQueues.LiveMigration, HangfireQueues.Migration];
            });
        }

        services.AddHangfireServer(CreateScheduleServer);
        services.AddHostedService<HangfireQueueMetricsService>();
    }

    private static IBackgroundProcessingServer CreateScheduleServer(IServiceProvider provider)
    {
        // Configuring Hangfire registers the backpressure filter before any job is promoted.
        provider.GetRequiredService<IGlobalConfiguration>();
        var storage = provider.GetRequiredService<JobStorage>();
        var polling = TimeSpan.FromSeconds(5);

        return new BackgroundProcessingServer(
            storage,
            [
                provider.GetRequiredService<FilterRespectingDelayedJobScheduler>(),
                new RecurringJobScheduler(new BackgroundJobFactory(JobFilterProviders.Providers), polling)
            ],
            new Dictionary<string, object>
            {
                ["Queues"] = Array.Empty<string>(),
                ["WorkerCount"] = 0
            },
            new BackgroundProcessingServerOptions
            {
                ServerName = "hangfire-scheduler"
            });
    }
}
