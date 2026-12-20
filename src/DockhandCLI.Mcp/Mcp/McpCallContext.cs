using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using DockhandCLI.Core.Interfaces;
using DockhandCLI.Core.Models;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.Dockhand;
using Microsoft.Extensions.Caching.Memory;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.Mcp;

/// <summary>
/// Who a tool call runs as, and the Dockhand client it uses: the connection's credential, acting through the OAuth
/// client (the AI app) it connected with. Set by <see cref="McpToolFilters.CallTool"/> before the tool runs
/// (request-scoped); tools take it as a parameter.
/// </summary>
public sealed class McpCallContext
{
    private McpCaller? _caller;
    private IDockhandApi? _api;

    public McpCaller Caller
    {
        get => _caller ?? throw new InvalidOperationException("No MCP caller was resolved for this request.");
        set => _caller = value;
    }

    /// <summary>Dockhand, authenticated with the connection's token: exactly the user's access.</summary>
    public IDockhandApi Api
    {
        get => _api ?? throw new InvalidOperationException("No Dockhand client was created for this request.");
        set => _api = value;
    }
}

/// <param name="Credential">The connection's Dockhand credential.</param>
/// <param name="ClientId">The OAuth client_id; for Claude, ChatGPT, Grok and Cursor, their metadata document URL.</param>
/// <param name="AgentName">The app's display name, e.g. "Claude" or "Cursor".</param>
public sealed record McpCaller(ActiveCredential Credential, string ClientId, string AgentName);

public static partial class McpToolFilters
{
    private static readonly TimeSpan NameCacheDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Wraps every tool call: resolves the caller and their Dockhand client, and logs the call (tool, connection,
    /// client, duration; never the arguments). The SDK turns a tool's exceptions into an error result before they get
    /// here, so <see cref="DockhandTool"/> translates them instead.
    /// </summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CallTool(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var services = context.Services ?? throw new InvalidOperationException("MCP tool calls need request services.");
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(McpToolFilters));
            var tool = context.Params?.Name ?? "(unknown)";

            var user = context.User ?? throw new InvalidOperationException("MCP tool calls need an authenticated user.");
            var credentialId = user.GetClaim(Claims.Subject) ?? throw new InvalidOperationException("The access token names no connection.");
            var clientId = user.GetClaim(Claims.ClientId) ?? throw new InvalidOperationException("The access token names no OAuth client.");

            var credentials = services.GetRequiredService<CredentialStore>();
            var credential = await credentials.GetActiveAsync(credentialId, cancellationToken).ConfigureAwait(false)
                ?? throw new McpException(ConnectionEnded);

            if (await services.GetRequiredService<DockhandAuthStatus>().IsEnabledAsync(cancellationToken).ConfigureAwait(false) == false)
            {
                throw new McpException(DockhandAuthStatus.DisabledMessage);
            }

            var caller = new McpCaller(credential, clientId, await AgentNameAsync(services, clientId, cancellationToken).ConfigureAwait(false));
            var call = services.GetRequiredService<McpCallContext>();
            call.Caller = caller;
            call.Api = services.GetRequiredService<DockhandConnection>().Create(credential.Token);
            await credentials.TouchAsync(credentialId, cancellationToken).ConfigureAwait(false);

            // Whatever the client says about itself: detail for the logs, never trusted.
            var clientInfo = context.Server.ClientInfo is { } info ? $"{info.Name}/{info.Version}" : null;

            using var scope = logger.BeginScope(new Dictionary<string, object?>
            {
                ["McpTool"] = tool,
                ["McpConnection"] = credentialId,
                ["McpUser"] = credential.DisplayName,
                ["McpClientId"] = clientId,
                ["McpAgentName"] = caller.AgentName,
                ["McpClientInfo"] = clientInfo,
            });

            var stopwatch = Stopwatch.StartNew();
            try
            {
                var result = await next(context, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("MCP tool {McpTool} for {McpUser} via {McpAgentName} ({McpClientInfo}) {Outcome} in {ElapsedMs} ms",
                    tool, credential.DisplayName, caller.AgentName, clientInfo, result.IsError == true ? "failed" : "succeeded", stopwatch.ElapsedMilliseconds);
                return result;
            }
            catch (McpException)
            {
                logger.LogInformation("MCP tool {McpTool} for {McpUser} was refused in {ElapsedMs} ms", tool, credential.DisplayName, stopwatch.ElapsedMilliseconds);
                throw;
            }
        };

    /// <summary>
    /// Turns a tool's failures into messages the agent can act on. A Dockhand 401 ends the connection, so the app is
    /// asked to sign in again instead of retrying a dead token (each failed token attempt counts towards Dockhand's
    /// per-IP lockout). Unexpected exceptions reach the agent as a generic message with a reference, while the details
    /// stay in the log.
    /// </summary>
    internal static async ValueTask<CallToolResult> TranslateFailuresAsync(
        RequestContext<CallToolRequestParams> request, Func<ValueTask<CallToolResult>> invoke, CancellationToken cancellationToken)
    {
        try
        {
            return await invoke().ConfigureAwait(false);
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var services = request.Services ?? throw new InvalidOperationException("MCP tool calls need request services.", ex);
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(McpToolFilters));
            var tool = request.Params?.Name ?? "(unknown)";
            var credential = services.GetRequiredService<McpCallContext>().Caller.Credential;

            switch (ex)
            {
                case ApiException { StatusCode: HttpStatusCode.Unauthorized }:
                    logger.LogWarning("Dockhand rejected the token of connection {McpConnection} ({McpUser}) during {McpTool}; ending the connection",
                        credential.Id, credential.DisplayName, tool);
                    await services.GetRequiredService<CredentialStore>()
                        .RevokeAsync(credential.Id, "Dockhand rejected its API token.", CancellationToken.None).ConfigureAwait(false);
                    throw new McpException(TokenRejected);

                case ApiException { StatusCode: HttpStatusCode.TooManyRequests }:
                    logger.LogWarning("Dockhand is rate limiting this server (during {McpTool})", tool);
                    throw new McpException("Dockhand is rate limiting requests from this MCP server. Wait a few minutes and try again.");

                case DockhandException:
                    logger.LogInformation("MCP tool {McpTool} for {McpUser} failed: {Message}", tool, credential.DisplayName, ex.Message);
                    throw new McpException(ForAgent(ex.Message));

                default:
                    var reference = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
                    logger.LogError(ex, "MCP tool {McpTool} for {McpUser} failed (reference {Reference})", tool, credential.DisplayName, reference);
                    throw new McpException($"Something went wrong running {tool}. Reference: {reference}.");
            }
        }
    }

    /// <summary>tools/list in a stable order (by name), whatever order the tools were registered in.</summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListTools(McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken).ConfigureAwait(false);
            result.Tools = [.. result.Tools.OrderBy(t => t.Name, StringComparer.Ordinal)];
            return result;
        };

    public const string ConnectionEnded =
        "This connection to Dockhand has ended (disconnected, expired, or its token was rejected). Reconnect the Dockhand connector to sign in again.";

    public const string TokenRejected =
        "Dockhand no longer accepts this connection's API token: it was deleted or has expired. The connection has been ended; reconnect the Dockhand connector to sign in again.";

    /// <summary>
    /// Dockhand error messages come from the shared API client, which was written for the CLI: drop the sentences that
    /// tell a terminal user which command or option to use.
    /// </summary>
    internal static string ForAgent(string message) => CliHint().Replace(message, "").Trim();

    [GeneratedRegex(@"\s*[^.]*('dockhand [^']*'|--[a-z][a-z-]*)[^.]*\.")]
    private static partial Regex CliHint();

    private static async Task<string> AgentNameAsync(IServiceProvider services, string clientId, CancellationToken cancellationToken)
    {
        var cache = services.GetRequiredService<IMemoryCache>();
        var key = $"mcp-agent-name:{clientId}";
        if (cache.TryGetValue(key, out string? cached) && cached is not null)
        {
            return cached;
        }

        var applications = services.GetRequiredService<IOpenIddictApplicationManager>();
        var name = clientId;
        if (await applications.FindByClientIdAsync(clientId, cancellationToken).ConfigureAwait(false) is { } application)
        {
            name = await applications.GetDisplayNameAsync(application, cancellationToken).ConfigureAwait(false) ?? clientId;
        }

        name = name.Length > 200 ? name[..200] : name;
        cache.Set(key, name, NameCacheDuration);
        return name;
    }
}
