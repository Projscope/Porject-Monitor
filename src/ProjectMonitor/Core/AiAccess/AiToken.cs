using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ProjectMonitor.Core.AiAccess;

/// <summary>Read scopes an AI-access token can hold.</summary>
public static class AiScopes
{
    /// <summary>Projects, overview, page latency and incidents.</summary>
    public const string Monitoring = "monitoring:read";
    /// <summary>Search Console / Analytics metrics.</summary>
    public const string Search = "search:read";
    /// <summary>Redacted exposure counts. Separate opt-in.</summary>
    public const string Exposure = "exposure:read";

    public static readonly string[] All = [Monitoring, Search, Exposure];

    public static string Describe(string scope) => scope switch
    {
        Monitoring => "Projects, overview, page latency and incidents",
        Search => "Search metrics",
        Exposure => "Exposure summary (redacted counts)",
        _ => scope,
    };
}

/// <summary>
/// A named, expiring, revocable credential for one AI client, limited to selected projects and read scopes.
/// Only SHA-256 of the 256-bit secret is stored; the token itself is shown once.
/// </summary>
public sealed class AiToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    /// <summary>Public 12-character identifier embedded in the token. Not secret.</summary>
    public required string TokenId { get; set; }
    public required string Name { get; set; }
    /// <summary>The AI client this token is for, e.g. "Claude Code on laptop".</summary>
    public string? Client { get; set; }
    public required byte[] SecretHash { get; set; }
    public List<string> Scopes { get; set; } = [];
    public List<Guid> ProjectIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public required string CreatedBy { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RotatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public string? LastUsedIp { get; set; }
    public string? LastUsedTransport { get; set; }

    public bool IsActive(DateTimeOffset now) => RevokedAt is null && ExpiresAt > now;
}

internal sealed class AiTokenConfig : IEntityTypeConfiguration<AiToken>
{
    public void Configure(EntityTypeBuilder<AiToken> e)
    {
        e.ToTable("ai_tokens", "core");
        e.HasKey(t => t.Id);
        e.HasIndex(t => t.TokenId).IsUnique();
        e.Property(t => t.TokenId).HasMaxLength(12);
        e.Property(t => t.Name).HasMaxLength(100);
        e.Property(t => t.Client).HasMaxLength(100);
        e.Property(t => t.SecretHash).HasMaxLength(32);
        e.Property(t => t.CreatedBy).HasMaxLength(256);
        e.Property(t => t.RevokedBy).HasMaxLength(256);
        e.Property(t => t.LastUsedIp).HasMaxLength(64);
        e.Property(t => t.LastUsedTransport).HasMaxLength(8);
    }
}

/// <summary>
/// Token format <c>pm_&lt;tokenId&gt;_&lt;secret&gt;</c>: tokenId is 12 lowercase letters and digits, secret is 32 random
/// bytes Base64Url-encoded (43 characters).
/// </summary>
public static class AiTokenFormat
{
    public const string Prefix = "pm_";
    private const string IdAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    public const int IdLength = 12;
    public const int SecretBytes = 32;

    public static (string TokenId, string Secret, string Token) Create(string? tokenId = null)
    {
        tokenId ??= RandomNumberGenerator.GetString(IdAlphabet, IdLength);
        var secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SecretBytes));
        return (tokenId, secret, $"{Prefix}{tokenId}_{secret}");
    }

    public static byte[] Hash(string secret) => SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(secret));

    /// <summary>Splits a presented token. Returns false for anything not shaped like a token.</summary>
    public static bool TryParse(string? token, out string tokenId, out string secret)
    {
        tokenId = secret = "";
        if (token is null || token.Length != Prefix.Length + IdLength + 1 + 43 || !token.StartsWith(Prefix, StringComparison.Ordinal)
            || token[Prefix.Length + IdLength] != '_')
            return false;
        tokenId = token.Substring(Prefix.Length, IdLength);
        secret = token[(Prefix.Length + IdLength + 1)..];
        foreach (var c in tokenId) if (!IdAlphabet.Contains(c)) return false;
        foreach (var c in secret) if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        return true;
    }

    public static bool Verify(string secret, byte[] storedHash) => CryptographicOperations.FixedTimeEquals(Hash(secret), storedHash);
}
