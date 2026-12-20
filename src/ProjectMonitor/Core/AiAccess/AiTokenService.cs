using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.AiAccess;

public sealed record NewAiToken(string Name, string? Client, IReadOnlyCollection<Guid> ProjectIds, IReadOnlyCollection<string> Scopes, int ValidDays);

/// <summary>Issues, rotates and revokes AI-access tokens. The plain token is returned once and never stored.</summary>
public sealed class AiTokenService(AppDbContext db, AuditLog audit, TimeProvider clock)
{
    public static readonly int[] ValidityChoices = [30, 90, 180, 365];

    public async Task<(AiToken? Token, string? Plain, string? Error)> CreateAsync(NewAiToken input, string actor, CancellationToken ct)
    {
        var name = input.Name.Trim();
        if (name.Length is 0 or > 100) return (null, null, "Give the token a name (up to 100 characters).");
        if (!ValidityChoices.Contains(input.ValidDays)) return (null, null, "Choose an expiry.");
        var scopes = input.Scopes.Where(AiScopes.All.Contains).Distinct().Order().ToList();
        if (scopes.Count == 0) return (null, null, "Choose at least one scope.");
        var known = await db.Projects.Where(p => input.ProjectIds.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct);
        if (known.Count == 0) return (null, null, "Choose at least one project.");
        if (await db.Set<AiToken>().AnyAsync(t => t.Name == name && t.RevokedAt == null, ct))
            return (null, null, "An active token already has that name.");

        var (tokenId, secret, plain) = AiTokenFormat.Create();
        var now = clock.GetUtcNow();
        var token = new AiToken
        {
            TokenId = tokenId, Name = name, Client = input.Client?.Trim() is { Length: > 0 } c ? c[..Math.Min(c.Length, 100)] : null,
            SecretHash = AiTokenFormat.Hash(secret), Scopes = scopes, ProjectIds = known, CreatedAt = now, CreatedBy = actor,
            ExpiresAt = now.AddDays(input.ValidDays),
        };
        db.Add(token);
        audit.Add(db, "ai.token.create", "ok", actor, detail: $"{tokenId} \"{name}\" scopes={string.Join(',', scopes)} projects={known.Count} days={input.ValidDays}");
        await db.SaveChangesAsync(ct);
        return (token, plain, null);
    }

    /// <summary>Replaces the secret. The old token stops working immediately; the ID, name and grants stay.</summary>
    public async Task<(AiToken? Token, string? Plain)> RotateAsync(Guid id, string actor, CancellationToken ct)
    {
        var token = await db.Set<AiToken>().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (token is null || !token.IsActive(clock.GetUtcNow())) return (null, null);
        var (_, secret, plain) = AiTokenFormat.Create(token.TokenId);
        token.SecretHash = AiTokenFormat.Hash(secret);
        token.RotatedAt = clock.GetUtcNow();
        audit.Add(db, "ai.token.rotate", "ok", actor, detail: token.TokenId);
        await db.SaveChangesAsync(ct);
        return (token, plain);
    }

    public async Task<bool> RevokeAsync(Guid id, string actor, CancellationToken ct)
    {
        var token = await db.Set<AiToken>().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (token is null || token.RevokedAt is not null) return false;
        token.RevokedAt = clock.GetUtcNow();
        token.RevokedBy = actor;
        audit.Add(db, "ai.token.revoke", "ok", actor, detail: token.TokenId);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
