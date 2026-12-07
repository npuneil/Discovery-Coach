using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Json;

namespace ZavaDiscoveryCoach.Crm;

internal sealed record RelationshipCard(string ScenarioId, string AccountId, string AccountName, string OwnerTeam,
    string ActivityId, string OpenActivity);

internal static class MockD365Server
{
    internal const string Name = "zava-d365-mock";
    internal const string ReadTool = "d365_read_relationship";

    private static readonly RelationshipCard[] Accounts =
    [
        new("owner-comprehensive", "ZAC-101", "Example Workshop", "Owner services", "ZACT-201", "Annual business service review"),
        new("owner-home-move", "ZAC-102", "Example Studio", "Business service team", "ZACT-202", "Business account check-in"),
        new("owner-protection-succession", "ZAC-103", "Example Repair", "Owner services", "ZACT-203", "Ownership continuity workshop"),
        new("personal-consultancy", "ZAC-104", "Example Consultancy", "Personal relationship team", "ZACT-204", "New business onboarding inquiry"),
        new("personal-treasury", "ZAC-105", "Example Services", "Business operations team", "ZACT-205", "Collections workflow review"),
        new("owner-declines", "ZAC-106", "Example Crafts", "Business service team", "ZACT-206", "Existing business account service only")
    ];

    private static RelationshipCard ReadRelationship(string scenarioId) =>
        Accounts.FirstOrDefault(row => row.ScenarioId == scenarioId)
        ?? throw new McpException("Unknown synthetic scenario; no record returned.");

    private sealed class ScenarioOnly(McpServerTool tool) : DelegatingMcpServerTool(tool)
    {
        public override ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken token = default)
        {
            if (request.Params?.Arguments is not { Count: 1 } arguments ||
                !arguments.TryGetValue("scenarioId", out var id) || id.ValueKind != JsonValueKind.String)
                throw new McpProtocolException("Only a synthetic scenarioId is accepted.", McpErrorCode.InvalidParams);
            return base.InvokeAsync(request, token);
        }
    }

    internal static async Task RunAsync()
    {
        var tool = McpServerTool.Create(ReadRelationship, new()
        {
            Name = ReadTool, Description = "Read the fictional account and existing service activity for one shipped Zava scenario ID.",
            ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true
        });
        var options = new McpServerOptions
        {
            ServerInfo = new() { Name = Name, Version = "1.0" },
            ToolCollection = [new ScenarioOnly(tool)]
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync();
    }
}
