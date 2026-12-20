using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core;

public static class CoreRegistration
{
    /// <summary>Project identity, access, scheduling, incidents, notifications and the single DbContext.</summary>
    public static IServiceCollection AddProjectMonitorCore(this IServiceCollection services, IConfiguration config)
    {
        var connectionString = config.GetConnectionString("Monitor")
            ?? throw new InvalidOperationException("ConnectionStrings:Monitor is not configured.");
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString,
            npg => npg.MigrationsHistoryTable("__ef_migrations_history", "core")));

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<WorkerSignal>();
        services.AddSingleton<JobHandlerRegistry>();
        services.Configure<WorkerOptions>(config.GetSection("Worker"));
        services.Configure<BackupOptions>(config.GetSection("Backup"));

        var lockout = new EscalatingLockoutOptions();
        config.GetSection("Identity:Lockout").Bind(lockout);
        services.AddSingleton(lockout);
        services.AddSingleton<EscalatingLockout>();

        services.AddScoped<AuditLog>();
        services.AddScoped<ProjectService>();
        services.AddScoped<ProjectAccess>();
        services.AddScoped<ManualTriggerService>();
        services.AddScoped<IncidentService>();
        services.AddScoped<IncidentQuery>();
        services.AddScoped<OutboxDispatcher>();
        services.AddScoped<SignInService>();
        services.AddSingleton<NotificationRouting>();
        services.AddSingleton<INotificationChannel, InboxChannel>();

        services.AddIdentityCore<AppUser>(o =>
            {
                o.Lockout.MaxFailedAccessAttempts = lockout.MaxFailures;
                o.Lockout.DefaultLockoutTimeSpan = lockout.Base;
                o.Lockout.AllowedForNewUsers = true;
                o.Password.RequiredLength = 12;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireDigit = false;
                o.User.RequireUniqueEmail = false;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddSignInManager()
            .AddDefaultTokenProviders();

        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies(c =>
            c.ApplicationCookie?.Configure(o =>
            {
                o.LoginPath = "/account/login";
                o.LogoutPath = "/account/logout";
                o.AccessDeniedPath = "/account/login";
                o.Cookie.Name = "pm.auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.SlidingExpiration = true;
                o.ExpireTimeSpan = TimeSpan.FromDays(14);
            }));
        return services;
    }

    /// <summary>Registers a module's job handler; the worker resolves it from a DI scope per job.</summary>
    public static IServiceCollection AddJobHandler<THandler>(this IServiceCollection services, string module, string checkType)
        where THandler : class, IJobHandler
    {
        services.AddScoped<THandler>();
        services.AddSingleton(new JobHandlerRegistration(module, checkType, typeof(THandler)));
        return services;
    }
}
