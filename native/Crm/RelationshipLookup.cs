using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;

namespace ZavaDiscoveryCoach.Crm;

internal sealed record CrmView(string Mode, int ToolCalls, IReadOnlyList<string> Trace, RelationshipCard? Card, double? LookupMs = null)
{
    internal static readonly CrmView Local = new("none", 0, [], null);
    public string Prep => Card is { } card
        ? $"Before duplicating follow-up, review {card.ActivityId} ({card.OpenActivity}) with {card.OwnerTeam}. This is rep preparation, not permission to contact anyone."
        : "Use the conversation alone. No account history or existing follow-up was retrieved.";
}

internal sealed class LookupFailure(string message, int calls, IReadOnlyList<string> trace, Exception cause) : Exception(message, cause)
{
    internal CrmView View { get; } = new("mock-error", calls, trace, null);
}

internal static class RelationshipLookup
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    internal static async Task<CrmView> ReadAsync(bool useMock, string scenarioId, CancellationToken token,
        Func<CancellationToken, Task<McpClient>>? connect = null)
    {
        token.ThrowIfCancellationRequested();
        if (!useMock) return CrmView.Local; // No transport, process, fixture read or model call.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var trail = new List<string>();
        var clock = Stopwatch.StartNew();
        int calls = 0;
        try
        {
            await using var client = await (connect ?? ConnectAsync)(deadline.Token).ConfigureAwait(false);
            if (client.ServerInfo.Name != MockD365Server.Name)
                throw new InvalidDataException("Unexpected MCP server identity.");
            trail.Add("initialize: " + client.ServerInfo.Name + " (local stdio)");
            var tools = await client.ListToolsAsync(cancellationToken: deadline.Token).ConfigureAwait(false);
            if (tools.Count != 1 || tools[0].Name != MockD365Server.ReadTool ||
                tools[0].ProtocolTool.Annotations?.ReadOnlyHint != true)
                throw new InvalidDataException("Expected only the read-only mock relationship tool.");
            trail.Add("tools/list: " + tools[0].Name);
            calls++;
            trail.Add($"tools/call: {MockD365Server.ReadTool}(scenarioId={scenarioId})");
            var reply = await client.CallToolAsync(MockD365Server.ReadTool,
                new Dictionary<string, object?> { ["scenarioId"] = scenarioId }, cancellationToken: deadline.Token).ConfigureAwait(false);
            if (reply.IsError == true || reply.StructuredContent is not { } payload)
                throw new InvalidDataException("Mock D365 returned a tool error or no structured record.");
            var card = Decode(payload, scenarioId);
            deadline.Token.ThrowIfCancellationRequested();
            trail.Add($"result: {card.AccountId} / {card.ActivityId}");
            return new("mock", calls, trail, card, clock.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            string reason = deadline.IsCancellationRequested ? "Timed out waiting for mock D365." : ex.Message;
            throw new LookupFailure($"Mock D365 read failed: {reason} No CRM context was used.", calls, trail.ToArray(), ex);
        }
    }

    internal static RelationshipCard Decode(JsonElement payload, string expectedScenario)
    {
        var card = payload.Deserialize<RelationshipCard>(Wire);
        if (card is null || card.ScenarioId != expectedScenario ||
            !Regex.IsMatch(card.AccountId, @"\AZAC-[0-9]{3}\z") || !Regex.IsMatch(card.ActivityId, @"\AZACT-[0-9]{3}\z") ||
            new[] { card.AccountName, card.OwnerTeam, card.OpenActivity }.Any(s =>
                string.IsNullOrWhiteSpace(s) || s.Length > 120 || s.Any(char.IsControl)))
            throw new InvalidDataException("Unusable or mismatched mock account/activity record.");
        return card;
    }

    private static Task<McpClient> ConnectAsync(CancellationToken token)
    {
        var transport = new StdioClientTransport(new()
        {
            Command = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate this application's executable."),
            Arguments = ["--mock-d365-server"], WorkingDirectory = AppContext.BaseDirectory, Name = MockD365Server.Name,
            InheritEnvironmentVariables = false, EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(2)
        });
        return McpClient.CreateAsync(transport, cancellationToken: token);
    }
}
