using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Jobs;
#if PLATFORM
using Shiny.Jobs.Infrastructure;
#endif

namespace Shiny;


public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Register a singleton job with optional fluent configuration.
    /// </summary>
    /// <example>
    /// <code>services.AddJob&lt;MyJob&gt;(r =&gt; r.WithForeground().WithInternet(InternetAccess.Any));</code>
    /// </example>
    public static IServiceCollection AddJob<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces)] TJob>(this IServiceCollection services, Func<JobRegistration, JobRegistration>? configure = null)
        where TJob : class, IJob
    {
        services.AddUserInitiatedJobs();
        var registrar = (JobRegistrar)services.Single(x => x.ImplementationInstance is JobRegistrar).ImplementationInstance!;
        registrar.Register<TJob>(configure);

        return services;
    }


    /// <summary>
    /// Registers the job manager without scheduling any job, so <see cref="IJobManager.RunUserInitiated{TJob}"/>
    /// can be used on its own. <c>AddJob</c> already does this - calling both is fine.
    /// </summary>
    /// <remarks>
    /// User-initiated jobs need no registration of their own: they are created for each run. iOS 26+ also needs
    /// <c>&lt;bundle id&gt;.userjob.*</c> in <c>BGTaskSchedulerPermittedIdentifiers</c>, and Android 14+ uses the
    /// <c>RUN_USER_INITIATED_JOBS</c> permission this package adds to the manifest.
    /// </remarks>
    public static IServiceCollection AddUserInitiatedJobs(this IServiceCollection services)
    {
        services.AddConnectivity();
        services.AddBattery();
        if (!services.HasService<IJobManager>())
        {
            services.AddSingleton(new JobRegistrar(services));
#if PLATFORM
            services.AddSingletonAsImplementedInterfaces<JobLifecycleTask>();
#endif
            services.AddSingletonAsImplementedInterfaces<JobManager>();
        }
        return services;
    }
}
