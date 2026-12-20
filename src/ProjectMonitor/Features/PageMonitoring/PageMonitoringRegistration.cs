using ProjectMonitor.Core;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring.Discovery;
using ProjectMonitor.Features.PageMonitoring.Probing;
using ProjectMonitor.Features.PageMonitoring.Queries;

namespace ProjectMonitor.Features.PageMonitoring;

public static class PageMonitoringRegistration
{
    public static IServiceCollection AddPageMonitoring(this IServiceCollection services)
    {
        services.AddSingleton<SafeProbeClient>();
        services.AddScoped<PageService>();
        services.AddScoped<PageStatsQuery>();
        services.AddScoped<IModuleLifecycle, PageMonitoringLifecycle>();
        services.AddJobHandler<PageProbeHandler>(Modules.PageMonitoring, CheckTypes.PageProbe);
        services.AddJobHandler<DiscoveryHandler>(Modules.PageMonitoring, CheckTypes.Discovery);
        return services;
    }
}
