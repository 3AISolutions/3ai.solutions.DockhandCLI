using System.Security.Cryptography;
using DockhandCLI.Core.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenIddict.Abstractions;

namespace DockhandCLI.Mcp.Data;

/// <summary>A connection's credential as tools use it: who it is, and the decrypted Dockhand token.</summary>
public sealed record ActiveCredential(
    string Id,
    CredentialKind Kind,
    string DisplayName,
    string? Username,
    string? Email,
    bool? IsAdmin,
    string Token,
    string TokenHint,
    DateTime? TokenExpiresAt,
    string ClientId,
    string ClientName,
    DateTime CreatedAt);

/// <summary>What is known about a new connection's user and Dockhand token.</summary>
public sealed record NewCredential
{
    public required CredentialKind Kind { get; init; }

    public required string Token { get; init; }

    public required string DisplayName { get; init; }

    public int? DockhandUserId { get; init; }

    public string? Username { get; init; }

    public string? Email { get; init; }

    public bool? IsAdmin { get; init; }

    public int? DockhandTokenId { get; init; }

    public string? DockhandTokenName { get; init; }

    public DateTime? TokenExpiresAt { get; init; }

    public required string ClientId { get; init; }

    public required string ClientName { get; init; }
}

/// <summary>Stores, loads and ends the Dockhand credentials behind MCP connections.</summary>
public sealed class CredentialStore(
    McpDbContext db,
    IDataProtectionProvider dataProtection,
    IMemoryCache cache,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens,
    TimeProvider time,
    ILogger<CredentialStore> logger)
{
    /// <summary>How long a loaded credential is reused before the database is read again. Revocation evicts it at once.</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(5);

    private readonly IDataProtector _protector = dataProtection.CreateProtector("DockhandCLI.Mcp.DockhandToken.v1");

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public async Task<DockhandCredential> CreateAsync(NewCredential data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        var credential = new DockhandCredential
        {
            Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            Kind = data.Kind,
            DockhandUserId = data.DockhandUserId,
            Username = data.Username,
            DisplayName = Truncate(data.DisplayName, 200),
            Email = data.Email,
            IsAdmin = data.IsAdmin,
            ProtectedToken = _protector.Protect(data.Token),
            TokenHint = SecretRedactor.Mask(data.Token),
            DockhandTokenId = data.DockhandTokenId,
            DockhandTokenName = data.DockhandTokenName,
            TokenExpiresAt = data.TokenExpiresAt,
            ClientId = Truncate(data.ClientId, 400),
            ClientName = Truncate(data.ClientName, 200),
            CreatedAt = UtcNow,
        };

        db.Credentials.Add(credential);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return credential;
    }

    public async Task AttachAuthorizationAsync(string id, string authorizationId, CancellationToken cancellationToken)
    {
        var credential = await db.Credentials.FindAsync([id], cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Credential {id} was not found.");
        credential.AuthorizationId = authorizationId;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The credential if it is still usable: not revoked, and its Dockhand token not expired.</summary>
    public async Task<ActiveCredential?> GetActiveAsync(string id, CancellationToken cancellationToken)
    {
        var key = CacheKey(id);
        if (cache.TryGetValue(key, out ActiveCredential? cached))
        {
            return cached is not null && !IsExpired(cached.TokenExpiresAt) ? cached : null;
        }

        var credential = await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        ActiveCredential? active = null;
        if (credential is { RevokedAt: null } && !IsExpired(credential.TokenExpiresAt))
        {
            string token;
            try
            {
                token = _protector.Unprotect(credential.ProtectedToken);
            }
            catch (CryptographicException ex)
            {
                // The Data Protection key ring was lost or replaced: the token can't be read back.
                logger.LogWarning(ex, "The Dockhand token of credential {CredentialId} can't be decrypted; ending the connection", id);
                await RevokeAsync(id, "Its stored token can no longer be decrypted.", cancellationToken).ConfigureAwait(false);
                return null;
            }

            active = new ActiveCredential(
                credential.Id, credential.Kind, credential.DisplayName, credential.Username, credential.Email, credential.IsAdmin,
                token, credential.TokenHint, credential.TokenExpiresAt, credential.ClientId, credential.ClientName, credential.CreatedAt);
        }

        cache.Set(key, active, CacheDuration);
        return active;
    }

    /// <summary>Records use, at most every few minutes per connection.</summary>
    public async Task TouchAsync(string id, CancellationToken cancellationToken)
    {
        var key = $"credential-touch:{id}";
        if (cache.TryGetValue(key, out _))
        {
            return;
        }

        cache.Set(key, true, TouchInterval);
        await db.Credentials.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, UtcNow), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a connection: the credential is no longer used, and its OAuth authorization and tokens are revoked, so
    /// the AI app's next request gets a 401 and it signs in again. Revoking twice keeps the first reason.
    /// </summary>
    public async Task RevokeAsync(string id, string reason, CancellationToken cancellationToken)
    {
        cache.Remove(CacheKey(id));

        var credential = await db.Credentials.FindAsync([id], cancellationToken).ConfigureAwait(false);
        if (credential is null)
        {
            return;
        }

        if (credential.RevokedAt is null)
        {
            credential.RevokedAt = UtcNow;
            credential.RevokedReason = Truncate(reason, 200);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Ended the connection {CredentialId} of {DisplayName} via {ClientName}: {Reason}",
                id, credential.DisplayName, credential.ClientName, reason);
        }

        if (credential.AuthorizationId is { } authorizationId
            && await authorizations.FindByIdAsync(authorizationId, cancellationToken).ConfigureAwait(false) is { } authorization)
        {
            await authorizations.TryRevokeAsync(authorization, cancellationToken).ConfigureAwait(false);
            await tokens.RevokeByAuthorizationIdAsync(authorizationId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Ended connections of a Dockhand user whose tokens this server created and hasn't deleted in Dockhand yet.</summary>
    public Task<List<DockhandCredential>> TokensToDeleteAsync(int dockhandUserId, CancellationToken cancellationToken) =>
        db.Credentials
            .Where(c => c.DockhandUserId == dockhandUserId
                && c.Kind == CredentialKind.Password
                && c.RevokedAt != null
                && c.TokenDeletedAt == null
                && c.DockhandTokenId != null)
            .ToListAsync(cancellationToken);

    public async Task MarkTokenDeletedAsync(string id, CancellationToken cancellationToken) =>
        await db.Credentials.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.TokenDeletedAt, UtcNow), cancellationToken).ConfigureAwait(false);

    private bool IsExpired(DateTime? expiresAt) => expiresAt is { } expires && expires <= UtcNow;

    private static string CacheKey(string id) => $"credential:{id}";

    private static string Truncate(string value, int length) => value.Length > length ? value[..length] : value;
}
