using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DockhandCLI.Mcp.Mcp;

/// <summary>
/// A tool method with its failures translated for the agent (<see cref="McpToolFilters.TranslateFailuresAsync"/>).
/// The SDK catches what a tool throws and reports only "An error occurred invoking …", so the translation has to sit
/// between the SDK and the method, here.
/// </summary>
internal sealed class DockhandTool(McpServerTool inner) : DelegatingMcpServerTool(inner)
{
    public override ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default) =>
        McpToolFilters.TranslateFailuresAsync(request, () => base.InvokeAsync(request, cancellationToken), cancellationToken);

    /// <summary>Registers each <see cref="McpServerToolAttribute"/> method of <typeparamref name="T"/>, wrapped.</summary>
    public static IMcpServerBuilder Add<T>(IMcpServerBuilder builder)
    {
        foreach (var method in typeof(T).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.GetCustomAttribute<McpServerToolAttribute>() is not null)
            {
                builder.Services.AddSingleton<McpServerTool>(services =>
                    new DockhandTool(McpServerTool.Create(method, target: null, new McpServerToolCreateOptions { Services = services })));
            }
        }

        return builder;
    }
}
