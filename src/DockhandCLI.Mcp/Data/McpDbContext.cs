using Microsoft.EntityFrameworkCore;

namespace DockhandCLI.Mcp.Data;

/// <summary>
/// The server's own small database (SQLite): OpenIddict's clients, authorizations and tokens, and the Dockhand
/// credential behind each connection. Dockhand's users are never copied here.
/// </summary>
public sealed class McpDbContext(DbContextOptions<McpDbContext> options) : DbContext(options)
{
    public DbSet<DockhandCredential> Credentials => Set<DockhandCredential>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<DockhandCredential>(entity =>
        {
            entity.ToTable("DockhandCredentials");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).HasMaxLength(32);
            entity.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
            entity.Property(c => c.Username).HasMaxLength(200);
            entity.Property(c => c.DisplayName).HasMaxLength(200);
            entity.Property(c => c.Email).HasMaxLength(320);
            entity.Property(c => c.TokenHint).HasMaxLength(32);
            entity.Property(c => c.DockhandTokenName).HasMaxLength(100);
            entity.Property(c => c.ClientId).HasMaxLength(400);
            entity.Property(c => c.ClientName).HasMaxLength(200);
            entity.Property(c => c.AuthorizationId).HasMaxLength(100);
            entity.Property(c => c.RevokedReason).HasMaxLength(200);
            entity.HasIndex(c => c.AuthorizationId);
            entity.HasIndex(c => c.DockhandUserId);
            entity.HasIndex(c => c.RevokedAt);
        });
    }
}

public enum CredentialKind
{
    /// <summary>Signed in with username and password: this server created the Dockhand API token.</summary>
    Password,

    /// <summary>The user pasted an existing Dockhand API token, which stays theirs to manage.</summary>
    ApiToken,
}

/// <summary>
/// The Dockhand API token one MCP connection (one OAuth authorization) acts with. The token is stored encrypted
/// with ASP.NET Core Data Protection; tools call Dockhand with it, so they have exactly that user's access.
/// </summary>
/// <remarks>Times are UTC <see cref="DateTime"/>s: SQLite can't compare <see cref="DateTimeOffset"/> in queries.</remarks>
public sealed class DockhandCredential
{
    public required string Id { get; set; }

    public required CredentialKind Kind { get; set; }

    /// <summary>Dockhand's user id. Unknown for pasted tokens: Dockhand doesn't say who a Bearer token belongs to.</summary>
    public int? DockhandUserId { get; set; }

    public string? Username { get; set; }

    public required string DisplayName { get; set; }

    public string? Email { get; set; }

    public bool? IsAdmin { get; set; }

    /// <summary>The token, protected with Data Protection. Never logged.</summary>
    public required string ProtectedToken { get; set; }

    /// <summary>The token's prefix and last characters, for display.</summary>
    public required string TokenHint { get; set; }

    /// <summary>Id of the token in Dockhand, for tokens this server created.</summary>
    public int? DockhandTokenId { get; set; }

    public string? DockhandTokenName { get; set; }

    public DateTime? TokenExpiresAt { get; set; }

    /// <summary>When this server deleted the token in Dockhand (it can only do so while it has a password session).</summary>
    public DateTime? TokenDeletedAt { get; set; }

    public required string ClientId { get; set; }

    public required string ClientName { get; set; }

    /// <summary>The OpenIddict authorization the connection's tokens are issued under.</summary>
    public string? AuthorizationId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? LastUsedAt { get; set; }

    /// <summary>Set when the connection ends: disconnected, idle, rejected by Dockhand, or its token expired.</summary>
    public DateTime? RevokedAt { get; set; }

    public string? RevokedReason { get; set; }
}
