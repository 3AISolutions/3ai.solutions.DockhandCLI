using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.OAuth;

/// <summary>
/// Carries the sign-in page's result back to the authorization endpoint: the new connection's credential, or the
/// user's refusal. A short-lived, encrypted cookie bound to the one authorization request it was made for (client,
/// redirect URI, state and PKCE challenge), so it can't be replayed for another client or another request.
/// </summary>
public sealed class ConnectTickets(IDataProtectionProvider dataProtection, TimeProvider time)
{
    public const string CookieName = "dockhand_mcp_connect";

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ITimeLimitedDataProtector _protector =
        dataProtection.CreateProtector("DockhandCLI.Mcp.ConnectTicket.v1").ToTimeLimitedDataProtector();

    public void Issue(HttpContext context, IEnumerable<KeyValuePair<string, string>> requestParameters, string? credentialId, bool denied)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ticket = new Ticket(Binding(requestParameters), credentialId, denied);
        var value = _protector.Protect(JsonSerializer.Serialize(ticket), time.GetUtcNow().Add(Lifetime));
        context.Response.Cookies.Append(CookieName, value, CookieOptions(context));
    }

    /// <summary>Reads and removes the ticket for <paramref name="request"/>; null when there is none, or it is for another request.</summary>
    public (string? CredentialId, bool Denied)? Take(HttpContext context, OpenIddictRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        if (!context.Request.Cookies.TryGetValue(CookieName, out var value) || string.IsNullOrEmpty(value))
        {
            return null;
        }

        context.Response.Cookies.Delete(CookieName, CookieOptions(context));

        Ticket? ticket;
        try
        {
            ticket = JsonSerializer.Deserialize<Ticket>(_protector.Unprotect(value));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }

        var parameters = new List<KeyValuePair<string, string>>();
        foreach (var name in BoundParameters)
        {
            if (request.GetParameter(name) is { } parameter && (string?)parameter is { } text)
            {
                parameters.Add(new(name, text));
            }
        }

        return ticket is not null && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(ticket.Binding), Encoding.UTF8.GetBytes(Binding(parameters)))
            ? (ticket.CredentialId, ticket.Denied)
            : null;
    }

    private static readonly string[] BoundParameters =
        [Parameters.ClientId, Parameters.RedirectUri, Parameters.State, Parameters.CodeChallenge];

    private static string Binding(IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var values = parameters.Where(p => BoundParameters.Contains(p.Key)).ToLookup(p => p.Key, p => p.Value);
        var text = string.Join('\n', BoundParameters.Select(name => name + "=" + string.Join(',', values[name])));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static CookieOptions CookieOptions(HttpContext context) => new()
    {
        HttpOnly = true,
        Secure = context.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        Path = "/connect",
        IsEssential = true,
    };

    private sealed record Ticket(string Binding, string? CredentialId, bool Denied);
}
