using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.OAuth;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DockhandCLI.Mcp.Tests;

public sealed class ConnectFlowTests : IDisposable
{
    private readonly McpServerFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Mcp_without_a_token_is_challenged_with_the_resource_metadata()
    {
        using var client = _factory.CreateClient();
        using var response = await client.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Contains("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"", challenge.Parameter, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discovery_documents_point_at_this_server()
    {
        using var client = _factory.CreateClient();

        using var resource = JsonDocument.Parse(await client.GetStringAsync("/.well-known/oauth-protected-resource/mcp"));
        Assert.Equal("http://localhost/mcp", resource.RootElement.GetProperty("resource").GetString());

        using var server = JsonDocument.Parse(await client.GetStringAsync("/.well-known/oauth-authorization-server"));
        Assert.Equal("http://localhost/connect/authorize", server.RootElement.GetProperty("authorization_endpoint").GetString());
        Assert.Contains("S256", server.RootElement.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Connect_page_shows_the_app_and_both_sign_in_forms()
    {
        var flow = await _factory.StartAsync();

        Assert.Contains("Test App", flow.Page, StringComparison.Ordinal);
        Assert.Contains("name=\"password\"", flow.Page, StringComparison.Ordinal);
        Assert.Contains("name=\"api_token\"", flow.Page, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1", flow.Page, StringComparison.Ordinal); // the loopback warning
    }

    [Fact]
    public async Task Password_sign_in_creates_a_token_logs_out_and_never_stores_the_password()
    {
        var tokens = await _factory.ConnectWithPasswordAsync();
        Assert.False(string.IsNullOrEmpty(tokens.AccessToken));

        var create = Assert.Single(_factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/tokens"));
        using (var body = JsonDocument.Parse(create.Body!))
        {
            Assert.StartsWith("MCP: Test App", body.RootElement.GetProperty("name").GetString(), StringComparison.Ordinal);
            Assert.True(body.RootElement.TryGetProperty("expiresAt", out _));
        }

        Assert.Single(_factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/logout"));

        var credential = _factory.Service(sp => sp.GetRequiredService<McpDbContext>().Credentials.AsNoTracking().Single());
        Assert.Equal(CredentialKind.Password, credential.Kind);
        Assert.Equal(42, credential.DockhandUserId);
        Assert.Equal(7, credential.DockhandTokenId);
        Assert.NotNull(credential.AuthorizationId);
        Assert.DoesNotContain(McpServerFactory.MintedToken, credential.ProtectedToken, StringComparison.Ordinal);
        Assert.DoesNotContain(McpServerFactory.Password, credential.ProtectedToken, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_password_shows_the_page_again_without_echoing_it()
    {
        var flow = await _factory.StartAsync();
        using var response = await flow.SubmitAsync(new()
        {
            [ConnectPage.UsernameField] = McpServerFactory.Username,
            [ConnectPage.PasswordField] = "wrong password",
            [ConnectPage.DecisionField] = ConnectPage.DecisionPassword,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("class=\"error\"", flow.Page, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong password", flow.Page, StringComparison.Ordinal);
        Assert.Contains($"value=\"{McpServerFactory.Username}\"", flow.Page, StringComparison.Ordinal);
        Assert.Empty(_factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/tokens"));
    }

    [Fact]
    public async Task Mfa_asks_for_the_code_then_connects()
    {
        _factory.MfaCode = "123456";
        var flow = await _factory.StartAsync();

        using var first = await flow.SubmitAsync(new()
        {
            [ConnectPage.UsernameField] = McpServerFactory.Username,
            [ConnectPage.PasswordField] = McpServerFactory.Password,
            [ConnectPage.DecisionField] = ConnectPage.DecisionPassword,
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains("name=\"mfa_code\"", flow.Page, StringComparison.Ordinal);
        Assert.DoesNotContain(McpServerFactory.Password, flow.Page, StringComparison.Ordinal);

        using var second = await flow.SubmitAsync(new()
        {
            [ConnectPage.MfaCodeField] = "123456",
            [ConnectPage.DecisionField] = ConnectPage.DecisionPassword,
        });
        var tokens = await flow.FinishAsync(second);
        Assert.False(string.IsNullOrEmpty(tokens.AccessToken));

        var logins = _factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/login").ToList();
        Assert.Equal(2, logins.Count);
        Assert.Contains("\"mfaToken\":\"123456\"", logins[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Token_sign_in_validates_the_token_and_connects()
    {
        var flow = await _factory.StartAsync();
        using var response = await flow.SubmitAsync(new()
        {
            [ConnectPage.TokenField] = McpServerFactory.PastedToken,
            [ConnectPage.DecisionField] = ConnectPage.DecisionToken,
        });
        var tokens = await flow.FinishAsync(response);
        Assert.False(string.IsNullOrEmpty(tokens.AccessToken));

        Assert.Empty(_factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/login"));
        var credential = _factory.Service(sp => sp.GetRequiredService<McpDbContext>().Credentials.AsNoTracking().Single());
        Assert.Equal(CredentialKind.ApiToken, credential.Kind);
        Assert.Null(credential.DockhandTokenId);
    }

    [Fact]
    public async Task Malformed_token_is_refused_without_asking_Dockhand()
    {
        var flow = await _factory.StartAsync();
        using var response = await flow.SubmitAsync(new()
        {
            [ConnectPage.TokenField] = "not-a-token",
            [ConnectPage.DecisionField] = ConnectPage.DecisionToken,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("class=\"error\"", flow.Page, StringComparison.Ordinal);
        Assert.Empty(_factory.Dockhand.Matching(HttpMethod.Get, "/api/environments"));
    }

    [Fact]
    public async Task Deny_sends_access_denied_back_to_the_app()
    {
        var flow = await _factory.StartAsync("deny-state");
        using var response = await flow.SubmitAsync(new() { [ConnectPage.DecisionField] = ConnectPage.DecisionDeny });

        var callback = await flow.CallbackAsync(response);
        var query = QueryHelpers.ParseQuery(callback.Query);
        Assert.Equal("access_denied", query["error"].ToString());
        Assert.Equal("deny-state", query["state"].ToString());
        Assert.Empty(_factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/login"));
    }

    [Fact]
    public async Task Sign_in_without_the_antiforgery_token_is_refused()
    {
        var flow = await _factory.StartAsync();
        using var response = await flow.Browser.PostAsync("/connect/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = McpServerFactory.ClientId,
            ["redirect_uri"] = McpServerFactory.RedirectUri,
            [ConnectPage.UsernameField] = McpServerFactory.Username,
            [ConnectPage.PasswordField] = McpServerFactory.Password,
            [ConnectPage.DecisionField] = ConnectPage.DecisionPassword,
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/login"));
    }

    [Fact]
    public async Task Disabled_Dockhand_authentication_refuses_sign_in()
    {
        _factory.AuthEnabled = false;
        var flow = await _factory.StartAsync();
        using var response = await flow.SubmitAsync(new()
        {
            [ConnectPage.UsernameField] = McpServerFactory.Username,
            [ConnectPage.PasswordField] = McpServerFactory.Password,
            [ConnectPage.DecisionField] = ConnectPage.DecisionPassword,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("authentication", flow.Page, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_factory.Dockhand.Matching(HttpMethod.Post, "/api/auth/login"));
    }

    [Fact]
    public async Task Refresh_token_works_until_the_connection_is_revoked()
    {
        var tokens = await _factory.ConnectWithPasswordAsync();

        using (var refreshed = await _factory.RefreshAsync(tokens.RefreshToken))
        {
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        }

        await _factory.ServiceAsync(async sp =>
        {
            var db = sp.GetRequiredService<McpDbContext>();
            var id = await db.Credentials.Select(c => c.Id).SingleAsync();
            await sp.GetRequiredService<CredentialStore>().RevokeAsync(id, "test", CancellationToken.None);
        });

        using var refused = await _factory.RefreshAsync(tokens.RefreshToken);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task Revoked_connection_access_token_is_rejected_at_mcp()
    {
        var tokens = await _factory.ConnectWithPasswordAsync();
        await _factory.ServiceAsync(async sp =>
        {
            var id = await sp.GetRequiredService<McpDbContext>().Credentials.Select(c => c.Id).SingleAsync();
            await sp.GetRequiredService<CredentialStore>().RevokeAsync(id, "test", CancellationToken.None);
        });

        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Ended_connections_tokens_are_deleted_at_the_next_password_sign_in()
    {
        await _factory.ConnectWithPasswordAsync("first");
        await _factory.ServiceAsync(async sp =>
        {
            var id = await sp.GetRequiredService<McpDbContext>().Credentials.Select(c => c.Id).SingleAsync();
            await sp.GetRequiredService<CredentialStore>().RevokeAsync(id, "test", CancellationToken.None);
        });

        await _factory.ConnectWithPasswordAsync("second");

        Assert.Single(_factory.Dockhand.Matching(HttpMethod.Delete, "/api/auth/tokens/7"));
        var ended = _factory.Service(sp => sp.GetRequiredService<McpDbContext>().Credentials.AsNoTracking().Single(c => c.RevokedAt != null));
        Assert.NotNull(ended.TokenDeletedAt);
    }
}
