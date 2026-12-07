using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZavaDiscoveryCoach.Runtime;

internal sealed record ScenarioData(CoachScenario Metadata, CoachScript Script, IReadOnlyDictionary<int, CoachAnalysis> Rehearsal);
internal sealed record EvidenceTurn(int Index, string Speaker, string Text);

internal sealed class CoachData
{
    internal string Root { get; }
    internal IReadOnlyDictionary<string, ScenarioData> Scenarios { get; }

    internal CoachData(string root)
    {
        Root = Path.GetFullPath(root);
        var scripts = new Dictionary<string, ScenarioData>(StringComparer.Ordinal)
        {
            ["owner-comprehensive"] = Load("owner-comprehensive", "")
        };
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "samples.json")));
        foreach (var sample in catalog.RootElement.GetProperty("scenarios").EnumerateArray())
        {
            string id = Required(sample, "id");
            if (!Regex.IsMatch(id, "^[a-z][a-z0-9-]{0,50}$") || scripts.ContainsKey(id))
                throw new InvalidDataException("Unsafe or duplicate sample ID in shipped catalog.");
            scripts.Add(id, Load(id, id));
        }
        Scenarios = scripts;
    }

    private ScenarioData Load(string id, string folder)
    {
        string directory = Path.Combine(Root, folder);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "script.json")));
        var root = document.RootElement;
        var captions = root.GetProperty("rehearsal_es").EnumerateArray().Select(c => c.GetString() ?? "").ToArray();
        var turns = new List<CoachTurn>();
        foreach (var item in root.GetProperty("turns").EnumerateArray())
        {
            int index = item.GetProperty("index").GetInt32();
            string speaker = Required(item, "speaker");
            string file = Required(item, "file");
            string text = Required(item, "text");
            if (index != turns.Count || speaker is not ("pro" or "client") || text.Length > 600 ||
                !Regex.IsMatch(file, @"^turn-\d{2}\.wav$") || !File.Exists(Path.Combine(directory, file)) || index >= captions.Length)
                throw new InvalidDataException("Shipped synthetic call is incomplete or unsafe.");
            turns.Add(new(index, speaker, speaker == "pro" ? "Sam (relationship banker)" : "Customer (synthetic)",
                file, item.GetProperty("seconds").GetDouble(), text, captions[index]));
        }
        if (turns.Count is < 2 or > 16 || turns.Count != captions.Length || captions.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Shipped audio, captions and call lengths do not align.");
        var analyses = new Dictionary<int, CoachAnalysis>();
        foreach (var item in root.GetProperty("rehearsal_analysis").EnumerateObject())
        {
            int count = int.Parse(item.Name, System.Globalization.CultureInfo.InvariantCulture);
            if (count < 1 || count > turns.Count) throw new InvalidDataException("Invalid rehearsal analysis turn count.");
            analyses.Add(count, ParseAuthored(item.Value));
        }
        var metadata = new CoachScenario(id, Required(root, "title"), Required(root, "direction"), Required(root, "summary"),
            turns.Count, root.GetProperty("topics").EnumerateArray().Select(t => t.GetString() ?? "").ToArray());
        return new(metadata, new(id, metadata.Title, folder, Required(root, "voices"), turns), analyses);
    }

    internal ScenarioData Get(string id) =>
        !string.IsNullOrWhiteSpace(id) && Scenarios.TryGetValue(id, out var result) ? result :
            throw new ArgumentException("Unknown scenario ID. Select a shipped catalog scenario; arbitrary paths are not accepted.");

    internal string AudioPath(CoachScript script, CoachTurn turn) => Path.Combine(Root, script.Folder, turn.File);

    private static CoachAnalysis ParseAuthored(JsonElement item) => new(
        Required(item, "need"), item.GetProperty("open_items").EnumerateArray().Select(v => v.GetString() ?? "").ToArray(),
        Required(item, "sentiment"), Required(item, "next_question"), Required(item, "tip"));

    private static string Required(JsonElement item, string key) =>
        item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
            ? field.GetString()! : throw new InvalidDataException("Missing shipped call field: " + key);
}
