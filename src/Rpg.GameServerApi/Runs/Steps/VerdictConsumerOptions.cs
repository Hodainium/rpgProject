using System.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;

namespace Rpg.GameServerApi.Runs.Steps;

/// <summary>Configuration section <c>Verdicts</c>: Runs' consumer of the workers' results (spec economy-split E5).</summary>
public sealed class VerdictConsumerOptions
{
    public const string Section = "Verdicts";

    /// <summary>The consumer span's source (upload → job → worker → verdict apply in one trace, spec economy-split 5).</summary>
    public static readonly ActivitySource Source = new("Rpg.GameServerApi.Verdicts");

    /// <summary>Off: no result is applied (tests that drive the applier themselves).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Results gathered per poll; each is applied in its own transaction.</summary>
    public int MaxBatch { get; set; } = 50;

    public TimeSpan BatchWait { get; set; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Attempts before a result failing for its content is parked.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>The shared host's settings, from these options.</summary>
    public static FactConsumerSettings<VerdictConsumer> Settings(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<VerdictConsumerOptions>>().Value;
        return new FactConsumerSettings<VerdictConsumer>
        {
            Name = "runs",
            ConsumerGroup = VerifyTopics.VerdictsGroup,
            Topics = [VerifyTopics.Verdicts],
            ClientId = "rpg-runs-verdicts",
            DataSource = services.GetRequiredService<NpgsqlDataSource>(),
            Migrations = services.GetRequiredService<MigrationRunner>(),
            Metrics = services.GetRequiredService<RpgMetrics>(),
            ParkedTable = "parked_verdicts",
            DeadLetterTopic = VerifyTopics.VerdictsDeadLetter,
            DeadLetterClientId = "rpg-runs-verdicts-dlq",
            Source = Source,
            SpanName = "verdict.apply",
            Enabled = options.Enabled,
            MaxBatch = options.MaxBatch,
            BatchWait = options.BatchWait,
            MaxAttempts = options.MaxAttempts,
        };
    }
}

/// <summary>Registration of Runs' side of verification (spec economy-split E4, E5); Program and the worker's tests call it.</summary>
public static class StepVerificationServices
{
    /// <summary>
    /// The step inputs, the verdict applier and its consumer on <c>verify.verdicts</c>. Needs what the API registers anyway: the
    /// data source, <c>MigrationRunner</c>, <c>RedisConnection</c>, <c>RpgMetrics</c>, <c>KafkaOptions</c> and a TimeProvider. The
    /// verdict consumer's own Redis connection (<see cref="VerdictRedisConnection"/>) is registered here as a hosted service.
    /// </summary>
    public static IServiceCollection AddStepVerification(this IServiceCollection services)
    {
        services.AddSingleton<StepStore>();
        services.AddSingleton<StepInputs>();
        services.AddSingleton<VerdictRedisConnection>();
        services.AddHostedService(sp => sp.GetRequiredService<VerdictRedisConnection>());
        services.AddSingleton<VerdictCache>();
        services.AddOptions<RunVerifyOptions>().BindConfiguration(RunVerifyOptions.Section);
        services.AddOptions<SettlementOptions>().BindConfiguration(SettlementOptions.Section);
        // Spec economy-challenges 1.2: the clock offset is a Development tool, ignored (loudly) anywhere else.
        services.AddOptions<SettlementOptions>().PostConfigure<IHostEnvironment, ILoggerFactory>((options, environment, logs) =>
        {
            if (options.CycleClockOffset != TimeSpan.Zero && !environment.IsDevelopment())
            {
                logs.CreateLogger("Settlement").LogWarning(
                    "Settlement:CycleClockOffset ({Offset}) is ignored outside Development (environment: {Environment})",
                    options.CycleClockOffset, environment.EnvironmentName);
                options.CycleClockOffset = TimeSpan.Zero;
            }
        });
        services.AddSingleton<VerdictApplier>();
        services.AddSingleton<VerdictConsumer>();
        services.AddOptions<VerdictConsumerOptions>().BindConfiguration(VerdictConsumerOptions.Section);
        services.AddFactConsumer(VerdictConsumerOptions.Settings);
        return services;
    }
}
