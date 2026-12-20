using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Notifications.Chat;
using ProjectMonitor.Core.Notifications.WebPush;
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
        services.AddScoped<SignInService>();
        services.AddNotifications(config);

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

    /// <summary>
    /// Outbox delivery and the four channels. The HTTP clients for Telegram, Slack and Web Push have their
    /// request logging removed: Telegram puts the bot token in the URL path and push endpoints are capability URLs.
    /// </summary>
    private static void AddNotifications(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<AppOptions>(config.GetSection("App"));
        services.Configure<ChannelOptions>(config.GetSection("Channels"));
        services.AddSingleton<NotificationRouting>();
        services.AddSingleton<OutboxDispatcher>();
        services.AddScoped<ChannelConfig>();
        services.AddScoped<ChatActions>();
        services.AddScoped<TelegramConnector>();
        services.AddScoped<SlackConnector>();
        services.AddScoped<INotificationChannel, InboxChannel>();
        services.AddScoped<INotificationChannel, WebPushChannel>();
        services.AddScoped<INotificationChannel, TelegramChannel>();
        services.AddScoped<INotificationChannel, SlackChannel>();

        services.AddHttpClient(TelegramApi.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers();
        services.AddHttpClient(SlackApi.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers();
        services.AddHttpClient(WebPushChannel.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var insecure = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ChannelOptions>>().Value.AllowInsecurePushEndpoints;
                var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
                if (!insecure) handler.ConnectCallback = NetworkGuard.ConnectPublicOnlyAsync;
                return handler;
            })
            .RemoveAllLoggers();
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
