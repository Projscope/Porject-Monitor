using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ProjectMonitor.Core.Data;

public sealed class BackupOptions
{
    /// <summary>Where pre-migration dumps are written (a mounted volume in Compose).</summary>
    public string Directory { get; set; } = "backups";
    public string PgDumpPath { get; set; } = "pg_dump";
    /// <summary>When true, startup fails if a pre-migration backup cannot be written. True in Compose.</summary>
    public bool RequirePreMigrationBackup { get; set; }
}

/// <summary>
/// The one migration runner. On startup: if migrations are pending on a database that already has data,
/// write a pg_dump backup first (the rollback artifact), then apply migrations. EF Core holds its
/// migration lock while applying. Never uses EnsureCreated and never recreates the database.
/// </summary>
public sealed class DatabaseMigrator(AppDbContext db, IOptions<BackupOptions> options, IConfiguration config, ILogger<DatabaseMigrator> log)
{
    public async Task MigrateAsync(CancellationToken ct)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count == 0)
        {
            log.LogInformation("Database schema is up to date");
            return;
        }

        var applied = (await db.Database.CanConnectAsync(ct)) ? (await db.Database.GetAppliedMigrationsAsync(ct)).ToList() : [];
        if (applied.Count > 0)
            await BackupAsync(applied[^1], ct);
        else
            log.LogInformation("Fresh database: no pre-migration backup needed");

        log.LogInformation("Applying {Count} migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
        await db.Database.MigrateAsync(ct);
    }

    private async Task BackupAsync(string fromMigration, CancellationToken ct)
    {
        var o = options.Value;
        var cs = new NpgsqlConnectionStringBuilder(config.GetConnectionString("Monitor"));
        Directory.CreateDirectory(o.Directory);
        var file = Path.Combine(o.Directory, $"pre-migrate-{DateTime.UtcNow:yyyyMMddTHHmmssZ}-{fromMigration}.dump");

        var psi = new ProcessStartInfo(o.PgDumpPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "--format=custom", "--no-owner", $"--file={file}", $"--host={cs.Host}", $"--port={cs.Port}",
                     $"--username={cs.Username}", $"--dbname={cs.Database}" })
            psi.ArgumentList.Add(a);
        psi.Environment["PGPASSWORD"] = cs.Password ?? ""; // never on the command line

        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("pg_dump did not start");
            var stderr = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0) throw new InvalidOperationException($"pg_dump exited with {p.ExitCode}: {stderr.Trim()}");
            log.LogInformation("Pre-migration backup written to {File} ({Bytes} bytes)", file, new FileInfo(file).Length);
        }
        catch (Exception ex) when (!o.RequirePreMigrationBackup && ex is not OperationCanceledException)
        {
            log.LogWarning("Pre-migration backup skipped: {Error}. Set Backup:RequirePreMigrationBackup=true to make this fatal.", ex.Message);
        }
    }
}
