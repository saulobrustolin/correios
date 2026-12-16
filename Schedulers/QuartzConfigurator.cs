using CorreiosTracker.Workers;
using Quartz;

namespace CorreiosTracker.Schedulers;

public static class QuartzConfigurator
{
    public static void Configure(IServiceCollection services, IConfiguration config)
    {
        services.AddQuartz(q =>
        {
            // Os jobs de validação rodam em loop contínuo e cada um ocupa uma thread o tempo todo
            // (validador, cidade, despacho-validador, despacho-cidade) + o gerador, que é rápido.
            q.UseDefaultThreadPool(tp => tp.MaxConcurrency = 6);

            AddJob<GeradorJob>(q,       config["Quartz:GeradorCron"]!);
            AddJob<ValidadorJob>(q,     config["Quartz:ValidadorCron"]!);
            AddJob<CidadeResolverJob>(q, config["Quartz:CidadeResolverCron"]!);
            AddJob<DespachoValidadorJob>(q, config["Quartz:DespachoValidadorCron"] ?? "15 * * * * ?");
            AddJob<DespachoCidadeJob>(q,    config["Quartz:DespachoCidadeCron"] ?? "40 * * * * ?");
        });

        services.AddQuartzHostedService(opt =>
        {
            opt.WaitForJobsToComplete = true;
        });
    }

    private static void AddJob<T>(IServiceCollectionQuartzConfigurator q, string cronExpression) where T : IJob
    {
        var jobKey = new JobKey(typeof(T).Name);

        q.AddJob<T>(opts => opts
            .WithIdentity(jobKey)
            .StoreDurably());

        q.AddTrigger(opts => opts
            .ForJob(jobKey)
            .WithIdentity($"{typeof(T).Name}-trigger")
            .WithCronSchedule(cronExpression, x => x.WithMisfireHandlingInstructionDoNothing()));
    }
}
