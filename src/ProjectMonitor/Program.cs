using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using ProjectMonitor.Api;
using ProjectMonitor.Core;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Notifications.Chat;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Demo;
using ProjectMonitor.Features.PageMonitoring;
using ProjectMonitor.Web;

var builder = WebApplication.CreateBuilder(args);

// One process: Razor Pages, /api/v1 and /mcp for AI clients, the single MonitoringWorker and the chat listeners.
builder.Services.AddProjectMonitorCore(builder.Configuration);
builder.Services.AddAiAccess(builder.Configuration);

// Behind a reverse proxy, client IPs (used by the lockouts and the audit log) come from X-Forwarded-For, but only
// when the request arrives from a proxy listed in ReverseProxy:KnownProxies.
var knownProxies = (builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
    .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray();
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownProxies.Clear();
    o.KnownIPNetworks.Clear();
    foreach (var proxy in knownProxies) o.KnownProxies.Add(IPAddress.Parse(proxy));
});
builder.Services.AddPageMonitoring();
builder.Services.AddHostedService<MonitoringWorker>();
builder.Services.AddHostedService<TelegramListener>();
builder.Services.AddHostedService<SlackListener>();

builder.Services.AddScoped<DatabaseMigrator>();
builder.Services.AddScoped<DemoSeeder>();
builder.Services.AddScoped<ProjectContext>();
builder.Services.AddDataProtection()
    .SetApplicationName("ProjectMonitor")
    .PersistKeysToFileSystem(new DirectoryInfo(builder.Configuration["DataProtection:KeysPath"] ?? "keys"));

builder.Services.AddAuthorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddRazorPages(o =>
{
    o.Conventions.AllowAnonymousToFolder("/Account");
    o.Conventions.AllowAnonymousToPage("/Setup");
});
builder.Services.AddAntiforgery(o => o.HeaderName = "X-CSRF-TOKEN");

var app = builder.Build();

// CLI: `ProjectMonitor unlock <user>` clears an account lockout when no administrator can sign in.
if (args.Length >= 1 && args[0] == "unlock")
{
    if (args.Length < 2) { Console.Error.WriteLine("usage: ProjectMonitor unlock <user>"); return 2; }
    using var scope = app.Services.CreateScope();
    var ok = await SignInService.UnlockAccountAsync(scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>(), args[1]);
    var audit = scope.ServiceProvider.GetRequiredService<AuditLog>();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    audit.Add(db, "signin.unlock", ok ? "ok" : "unknown-user", "cli", detail: args[1]);
    await db.SaveChangesAsync();
    Console.WriteLine(ok ? $"Unlocked {args[1]}." : $"No user named {args[1]}.");
    return ok ? 0 : 1;
}

using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(CancellationToken.None);
    await scope.ServiceProvider.GetRequiredService<ChannelConfig>().EnsureVapidAsync(CancellationToken.None);
    if (app.Configuration.GetValue<bool>("Demo:Seed"))
        await scope.ServiceProvider.GetRequiredService<DemoSeeder>().SeedAsync(CancellationToken.None);
}

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error");

if (knownProxies.Length > 0) app.UseForwardedHeaders();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseMiddleware<SetupRedirectMiddleware>();
app.UseAuthorization();
app.UseRateLimiter();   // after authorization, so AI requests are limited per token
app.MapRazorPages();
app.MapAiAccess();
app.MapProjectMonitorEndpoints();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

await app.RunAsync();
return 0;

public partial class Program;
