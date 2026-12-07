using Microsoft.Extensions.Options;

namespace Rpg.VerifierWorker;

public static class WorkerServices
{
    /// <summary>
    /// Registers the worker (spec battle-verify 2.3; stateless since spec economy-split E4: no Postgres, no Redis). Tests call this
    /// and then replace <see cref="IGodotProcess"/> (and the input source) with fakes; Program adds the host around it.
    /// </summary>
    public static IServiceCollection AddVerifierWorker(this IServiceCollection services)
    {
        services.AddOptions<VerifierOptions>().BindConfiguration(VerifierOptions.Section);
        services.AddSingleton(TimeProvider.System);
        // Spec economy-split E4, E11: the step's input comes from Runs, asked with a client-credentials token.
        services.AddOptions<RunsOptions>().BindConfiguration(RunsOptions.Section);
        services.AddHttpClient(ServiceTokens.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddHttpClient(HttpStepInputSource.HttpClientName, (sp, client) =>
        {
            var runs = sp.GetRequiredService<IOptions<RunsOptions>>().Value;
            client.BaseAddress = new Uri(runs.BaseUrl.TrimEnd('/') + "/");
            client.Timeout = runs.Timeout;
        });
        services.AddSingleton<ServiceTokens>();
        services.AddSingleton<IStepInputSource, HttpStepInputSource>();
        services.AddSingleton<WorkerMetrics>();
        services.AddSingleton<WorkerState>();
        services.AddSingleton<GodotProcess>();
        services.AddSingleton<IGodotProcess>(sp => sp.GetRequiredService<GodotProcess>());
        services.AddSingleton<IStepRunner, GodotStepRunner>();
        services.AddSingleton<StepProcessor>();
        // Spec kafka-jobs: the shared producer, the main consumer and the retry tiers.
        services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.Section);
        services.AddSingleton<WorkerKafka>();
        services.AddSingleton<StepConsumer>();
        services.AddHostedService(sp => sp.GetRequiredService<StepConsumer>());
        services.AddSingleton<RetryRelay>();
        services.AddHostedService(sp => sp.GetRequiredService<RetryRelay>());
        return services;
    }
}
