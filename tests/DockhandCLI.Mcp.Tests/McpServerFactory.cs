using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DockhandCLI.IntegrationTests;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.Tests;

/// <summary>
/// The MCP server in memory, against a fake Dockhand: one per test (its own SQLite file), with a pre-registered
/// OAuth client so tests don't depend on fetching a client metadata document.
/// </summary>
public sealed partial class McpServerFactory : WebApplicationFactory<Program>
{
    public const string PublicBaseUrl = "http://localhost";
    public const string DockhandUrl = "https://dockhand.test";
    public const string ClientId = "test-client";
    public const string RedirectUri = "http://127.0.0.1:7777/callback";

    public const string Username = "andrea";
    public const string Password = "correct horse";
    public const string MintedToken = "dh_minted0123456789abcdefghijklmnopqrstuvwxyzAB";
    public const string PastedToken = "dh_pasted0123456789abcdefghijklmnopqrstuvwxyzAB";

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"dockhand-mcp-test-{Guid.NewGuid():N}.db");

    public McpServerFactory()
    {
        Dockhand = new FakeDockhandServer().WithDefaultData();
        ConfigureDockhandAuth(Dockhand);
    }

    internal FakeDockhandServer Dockhand { get; }

    /// <summary>Dockhand asks for a second factor on password login when set.</summary>
    public string? MfaCode { get; set; }

    /// <summary>Tokens Dockhand accepts for Bearer authentication.</summary>
    public HashSet<string> ValidTokens { get; } = [MintedToken, PastedToken];

    public bool AuthEnabled { get; set; } = true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Development);
        builder.UseSetting("App:PublicBaseUrl", PublicBaseUrl);
        builder.UseSetting("Dockhand:BaseUrl", DockhandUrl);
        builder.UseSetting("Dockhand:DisplayName", "Test Dockhand");
        builder.UseSetting("OAuth:Credentials:Mode", "Ephemeral");
        builder.UseSetting("OAuth:Cimd:Enabled", "false");
        builder.UseSetting("ConnectionStrings:Database", $"Data Source={_databasePath};Pooling=False");

        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient("dockhand").ConfigurePrimaryHttpMessageHandler(() => new NonDisposingHandler(Dockhand));
            services.AddDataProtection().UseEphemeralDataProtectionProvider();

            // Runs on demand in tests instead.
            var housekeeping = services.Single(d => d.ImplementationType == typeof(HousekeepingService));
            services.Remove(housekeeping);
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = ClientId,
            ClientType = ClientTypes.Public,
            ApplicationType = ApplicationTypes.Native,
            DisplayName = "Test App",
        };
        descriptor.RedirectUris.Add(new Uri(RedirectUri));
        OAuthClientPermissions.AddPublicClientPermissions(descriptor);
        applications.CreateAsync(descriptor).AsTask().GetAwaiter().GetResult();
        return host;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var file in new[] { _databasePath, _databasePath + "-shm", _databasePath + "-wal" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>A browser: cookies kept, redirects not followed.</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>Runs the whole authorization code flow with a password sign-in and returns the tokens.</summary>
    public async Task<OAuthTokens> ConnectWithPasswordAsync(string state = "state-1")
    {
        var flow = await StartAsync(state);
        var response = await flow.SubmitAsync(new()
        {
            [ConnectPage.UsernameField] = Username,
            [ConnectPage.PasswordField] = Password,
            [ConnectPage.DecisionField] = ConnectPage.DecisionPassword,
        });
        return await flow.FinishAsync(response);
    }

    public async Task<AuthorizationFlow> StartAsync(string state = "state-1")
    {
        var browser = Browser();
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var url = QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["scope"] = "mcp",
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = PublicBaseUrl + "/mcp",
        });

        var page = await browser.GetAsync(url);
        var html = await page.Content.ReadAsStringAsync();
        Assert.True(page.StatusCode == HttpStatusCode.OK, $"{(int)page.StatusCode}: {html}");
        return new AuthorizationFlow(this, browser, verifier, state, html);
    }

    public async Task<McpClient> McpClientAsync(string accessToken)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(PublicBaseUrl + "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + accessToken },
            },
            CreateClient(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    public async Task<HttpResponseMessage> RefreshAsync(string refreshToken)
    {
        using var client = CreateClient();
        return await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = ClientId,
        }));
    }

    public T Service<T>(Func<IServiceProvider, T> use)
    {
        using var scope = Services.CreateScope();
        return use(scope.ServiceProvider);
    }

    public async Task ServiceAsync(Func<IServiceProvider, Task> use)
    {
        await using var scope = Services.CreateAsyncScope();
        await use(scope.ServiceProvider);
    }

    private void ConfigureDockhandAuth(FakeDockhandServer dockhand)
    {
        dockhand.On(HttpMethod.Get, "/api/auth/session", r => FakeDockhandServer.Json(r.Cookie?.Contains("dockhand_session=sess-1", StringComparison.Ordinal) == true
            ? new { authenticated = true, authEnabled = AuthEnabled, user = new { id = 42, username = Username, displayName = "Andrea M", email = "andrea@example.test", isAdmin = false } }
            : new { authenticated = false, authEnabled = AuthEnabled }));

        dockhand.On(HttpMethod.Post, "/api/auth/login", r =>
        {
            using var body = JsonDocument.Parse(r.Body!);
            var root = body.RootElement;
            if (root.GetProperty("username").GetString() != Username || root.GetProperty("password").GetString() != Password)
            {
                return FakeDockhandServer.Json(new { error = "Invalid credentials" }, HttpStatusCode.Unauthorized);
            }

            if (MfaCode is not null)
            {
                if (!root.TryGetProperty("mfaToken", out var code))
                {
                    return FakeDockhandServer.Json(new { requiresMfa = true });
                }

                if (code.GetString() != MfaCode)
                {
                    return FakeDockhandServer.Json(new { error = "Invalid code" }, HttpStatusCode.Unauthorized);
                }
            }

            var response = FakeDockhandServer.Json(new { success = true });
            response.Headers.Add("Set-Cookie", "dockhand_session=sess-1; Path=/; HttpOnly");
            return response;
        });

        dockhand.OnJson(HttpMethod.Post, "/api/auth/tokens", new { token = MintedToken, id = 7, tokenPrefix = "dh_minte" }, HttpStatusCode.Created);
        dockhand.OnJson(HttpMethod.Get, "/api/auth/tokens", new[] { new { id = 7, name = "MCP: Test App", tokenPrefix = "dh_minte", createdAt = "2026-12-20T00:00:00Z" } });
        dockhand.OnJson(HttpMethod.Delete, "/api/auth/tokens/7", new { success = true });
        dockhand.OnJson(HttpMethod.Post, "/api/auth/logout", new { success = true });

        // Bearer-protected routes: an unknown token gets Dockhand's 401.
        var environments = new[] { new { id = 1, name = "hhdocker01", connectionType = "socket" }, new { id = 2, name = "hhdocker02", connectionType = "hawser-edge" } };
        dockhand.On(HttpMethod.Get, "/api/environments", r => Authorized(r) ? FakeDockhandServer.Json(environments) : Unauthorized());
    }

    internal bool Authorized(RecordedRequest request) =>
        request.Authorization is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal) && ValidTokens.Contains(header["Bearer ".Length..]);

    internal static HttpResponseMessage Unauthorized() => FakeDockhandServer.Json(new { error = "Unauthorized" }, HttpStatusCode.Unauthorized);

    /// <summary>The factory hands out one handler instance per client; HttpClientFactory disposes handlers it rotates.</summary>
    private sealed class NonDisposingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }

    [GeneratedRegex("""<input type="hidden" name="([^"]*)" value="([^"]*)">""")]
    internal static partial Regex HiddenField();

    [GeneratedRegex("""<meta http-equiv="refresh" content="0;url=([^"]*)">""")]
    internal static partial Regex MetaRefresh();
}

public sealed record OAuthTokens(string AccessToken, string RefreshToken);

/// <summary>One authorization request in a browser: the connect page, its forms, and the hand-back to the client.</summary>
public sealed class AuthorizationFlow(McpServerFactory factory, HttpClient browser, string verifier, string state, string page)
{
    public string Page { get; private set; } = page;

    public HttpClient Browser => browser;

    /// <summary>Posts the connect page's form: its hidden fields (the first form's) plus <paramref name="fields"/>.</summary>
    public async Task<HttpResponseMessage> SubmitAsync(Dictionary<string, string> fields)
    {
        var form = new List<KeyValuePair<string, string>>();
        var firstForm = Page[..(Page.IndexOf("</form>", StringComparison.Ordinal) + 7)];
        foreach (Match match in McpServerFactory.HiddenField().Matches(firstForm))
        {
            var name = WebUtility.HtmlDecode(match.Groups[1].Value);
            if (!fields.ContainsKey(name))
            {
                form.Add(new(name, WebUtility.HtmlDecode(match.Groups[2].Value)));
            }
        }

        form.AddRange(fields);
        var response = await browser.PostAsync("/connect/signin", new FormUrlEncodedContent(form));
        if (response.StatusCode == HttpStatusCode.OK)
        {
            Page = await response.Content.ReadAsStringAsync();
        }

        return response;
    }

    /// <summary>Follows the sign-in's redirect back to the authorization endpoint and returns the client's callback URL.</summary>
    public async Task<Uri> CallbackAsync(HttpResponseMessage signInResponse)
    {
        Assert.Equal(HttpStatusCode.Redirect, signInResponse.StatusCode);
        var back = await browser.GetAsync(signInResponse.Headers.Location);
        var html = await back.Content.ReadAsStringAsync();
        var match = McpServerFactory.MetaRefresh().Match(html);
        Assert.True(match.Success, $"Expected the meta refresh hand-back, got {(int)back.StatusCode}: {html}");
        return new Uri(WebUtility.HtmlDecode(match.Groups[1].Value));
    }

    public async Task<OAuthTokens> FinishAsync(HttpResponseMessage signInResponse)
    {
        var callback = await CallbackAsync(signInResponse);
        var query = QueryHelpers.ParseQuery(callback.Query);
        Assert.Equal(state, query["state"].ToString());
        Assert.False(query.ContainsKey("error"), $"Authorization failed: {callback}");

        using var client = factory.CreateClient();
        var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = query["code"].ToString(),
            ["redirect_uri"] = McpServerFactory.RedirectUri,
            ["client_id"] = McpServerFactory.ClientId,
            ["code_verifier"] = verifier,
            ["resource"] = McpServerFactory.PublicBaseUrl + "/mcp",
        }));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        using var json = JsonDocument.Parse(body);
        return new OAuthTokens(json.RootElement.GetProperty("access_token").GetString()!, json.RootElement.GetProperty("refresh_token").GetString()!);
    }
}

internal static class HttpExtensions
{
    public static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);
}
