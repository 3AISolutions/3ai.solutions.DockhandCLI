using System.Net;
using System.Text.Json;
using DockhandCLI.IntegrationTests;
using DockhandCLI.Mcp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace DockhandCLI.Mcp.Tests;

public sealed class ToolTests : IDisposable
{
    private readonly McpServerFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Tools_are_listed_with_their_annotations()
    {
        await using var client = await ConnectAsync();
        var tools = await client.ListToolsAsync();
        var names = tools.Select(t => t.Name).ToList();

        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        foreach (var expected in new[]
        {
            "whoami", "list_environments", "list_containers", "inspect_container", "get_container_logs", "container_action",
            "check_updates", "update_container", "list_stacks", "get_stack_compose", "stack_action", "list_images", "get_system_info",
        })
        {
            Assert.Contains(expected, names);
        }

        Assert.True(tools.Single(t => t.Name == "container_action").ProtocolTool.Annotations?.DestructiveHint);
        Assert.True(tools.Single(t => t.Name == "list_containers").ProtocolTool.Annotations?.ReadOnlyHint);
    }

    [Fact]
    public async Task Whoami_returns_the_Dockhand_user()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("whoami");

        Assert.NotEqual(true, result.IsError);
        var json = Structured(result);
        Assert.Equal("andrea", json.GetProperty("username").GetString());
        Assert.Equal("password", json.GetProperty("signInMethod").GetString());
        Assert.Equal("Test Dockhand", json.GetProperty("dockhand").GetString());
    }

    [Fact]
    public async Task Tools_call_Dockhand_with_the_connection_token()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("list_containers", new Dictionary<string, object?> { ["environment"] = "hhdocker01" });

        Assert.NotEqual(true, result.IsError);
        var containers = Structured(result).GetProperty("containers");
        Assert.Equal(2, containers.GetArrayLength());
        Assert.Equal("nginx", containers[0].GetProperty("name").GetString());

        var call = _factory.Dockhand.Matching(HttpMethod.Get, "/api/containers").Last();
        Assert.Equal("Bearer " + McpServerFactory.MintedToken, call.Authorization);
        Assert.Contains("env=1", call.Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Several_environments_without_a_choice_asks_the_agent_to_choose()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("list_stacks");

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("hhdocker01 (id 1)", text, StringComparison.Ordinal);
        Assert.Contains("hhdocker02 (id 2)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dockhand_errors_reach_the_agent_as_their_message()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("list_stacks", new Dictionary<string, object?> { ["environment"] = "nosuchenv" });

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("nosuchenv", text, StringComparison.Ordinal);
        Assert.DoesNotContain("--", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_without_an_environment_searches_them_all()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("list_containers", new Dictionary<string, object?> { ["search"] = "redis" });

        Assert.NotEqual(true, result.IsError);
        var containers = Structured(result).GetProperty("containers");
        Assert.Equal(2, containers.GetArrayLength()); // the fake returns the same containers for both environments
        Assert.All(containers.EnumerateArray(), c => Assert.Equal("redis", c.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Dockhand_rejecting_the_token_ends_the_connection()
    {
        await using var client = await ConnectAsync();
        _factory.ValidTokens.Clear();

        var result = await client.CallToolAsync("list_environments");
        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("no longer accepts this connection's API token", text, StringComparison.Ordinal);

        var credential = _factory.Service(sp => sp.GetRequiredService<McpDbContext>().Credentials.AsNoTracking().Single());
        Assert.NotNull(credential.RevokedAt);
    }

    [Fact]
    public async Task Container_action_runs_on_the_resolved_container()
    {
        _factory.Dockhand.OnJson(HttpMethod.Post, "/api/containers/a1b2c3d4e5f6a7b8c9d0a1b2c3d4e5f6/restart", new { success = true });
        await using var client = await ConnectAsync();

        var result = await client.CallToolAsync("container_action", new Dictionary<string, object?>
        {
            ["container"] = "nginx",
            ["action"] = "restart",
            ["environment"] = "1",
        });

        Assert.NotEqual(true, result.IsError);
        Assert.True(Structured(result).GetProperty("success").GetBoolean());
        Assert.Single(_factory.Dockhand.Matching(HttpMethod.Post, "/api/containers/a1b2c3d4e5f6a7b8c9d0a1b2c3d4e5f6/restart"));
    }

    [Fact]
    public async Task Check_updates_reads_the_last_check()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("check_updates", new Dictionary<string, object?> { ["environment"] = "hhdocker01" });

        Assert.NotEqual(true, result.IsError);
        var environment = Structured(result).GetProperty("environments")[0];
        var nginx = environment.GetProperty("containers").EnumerateArray().Single(c => c.GetProperty("container").GetString() == "nginx");
        Assert.Equal("update-available", nginx.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Rate_limited_by_Dockhand_is_reported_without_ending_the_connection()
    {
        await using var client = await ConnectAsync();
        _factory.Dockhand.OnJson(HttpMethod.Get, "/api/images", new { error = "Too many requests" }, HttpStatusCode.TooManyRequests);

        var result = await client.CallToolAsync("list_images", new Dictionary<string, object?> { ["environment"] = "1" });

        Assert.True(result.IsError);
        var credential = _factory.Service(sp => sp.GetRequiredService<McpDbContext>().Credentials.AsNoTracking().Single());
        Assert.Null(credential.RevokedAt);
    }

    [Fact]
    public async Task Housekeeping_keeps_a_live_connection_and_ends_an_abandoned_sign_in()
    {
        await using var client = await ConnectAsync();
        await _factory.ServiceAsync(async sp =>
        {
            var db = sp.GetRequiredService<McpDbContext>();
            db.Credentials.Add(new DockhandCredential
            {
                Id = "abandoned0000000000000000000000",
                Kind = CredentialKind.ApiToken,
                DisplayName = "API token",
                ProtectedToken = "x",
                TokenHint = "dh_…",
                ClientId = McpServerFactory.ClientId,
                ClientName = "Test App",
                CreatedAt = DateTime.UtcNow.AddHours(-2),
            });
            await db.SaveChangesAsync();

            var housekeeping = ActivatorUtilities.CreateInstance<HousekeepingService>(sp);
            await housekeeping.RunAsync(CancellationToken.None);
        });

        var credentials = _factory.Service(sp => sp.GetRequiredService<McpDbContext>().Credentials.AsNoTracking().ToList());
        Assert.Null(credentials.Single(c => c.AuthorizationId != null).RevokedAt);
        Assert.NotNull(credentials.Single(c => c.Id.StartsWith("abandoned", StringComparison.Ordinal)).RevokedAt);

        var result = await client.CallToolAsync("whoami");
        Assert.NotEqual(true, result.IsError);
    }

    private async Task<McpClient> ConnectAsync()
    {
        var tokens = await _factory.ConnectWithPasswordAsync();
        return await _factory.McpClientAsync(tokens.AccessToken);
    }

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.NotNull(result.StructuredContent);
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }
}
