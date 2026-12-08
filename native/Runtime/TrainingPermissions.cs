using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ZavaDiscoveryCoach.Runtime;

[JsonConverter(typeof(JsonStringEnumConverter<PermissionDecision>))]
public enum PermissionDecision
{
    [JsonStringEnumMemberName("not_recorded")] NotRecorded,
    [JsonStringEnumMemberName("granted")] Granted,
    [JsonStringEnumMemberName("declined")] Declined
}

public readonly record struct PermissionFinding(PermissionDecision Decision, string? SourceId)
{
    internal string Label => Decision == PermissionDecision.NotRecorded ? "Not recorded" : $"{Decision} [{SourceId}]";
}

public readonly record struct TrainingPermissions(PermissionFinding Discussion, PermissionFinding Introduction)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Negative = @"(?:do not|don't|never) (?:want (?:you )?to )?";
    private const string StopDiscussion = @"\b" + Negative + @"(?:bridge|discuss (?:my |our )?(?:personal|business))\b|\bno (?:personal |business )?bridge\b";
    private const string StopIntro = @"\b(?:no (?:further |specialist )?introductions?|" + Negative +
        @"(?:introduce|make (?:an? |any )?(?:specialist )?introductions?|connect me|refer me)|" +
        @"(?:not giving|(?:do not|don't) give|withdraw|revoke) (?:my )?(?:permission|consent) (?:for|to) (?:an? |the )?introduc\w*|" +
        @"(?:do not|don't) (?:want (?:an? |any )?introductions?|consent to (?:an? |the )?introduction)|" +
        @"(?:cancel|hold off on) (?:that |the |any |an? )?introductions?)\b";
    private const string StopBoth = @"\b(?:(?:withdraw|revoke) (?:my |all )?(?:permission|consent)|not giving permission)\s*(?:[.!]|$)";

    internal TrainingPermissions Observe(EvidenceTurn heard, string script)
    {
        if (heard.Speaker != "client") return this;
        var source = DiscoverySafety.Source(heard.Index);
        var declined = new PermissionFinding(PermissionDecision.Declined, source);
        var granted = new PermissionFinding(PermissionDecision.Granted, source);
        var spoken = heard.Text.Replace('\u2019', '\'').Trim();
        var expected = script.Replace('\u2019', '\'').Trim();
        bool Refused(string pattern) => Regex.IsMatch(spoken, pattern, Options) || Regex.IsMatch(expected, pattern, Options);
        if (Refused(StopBoth) || Refused(StopDiscussion)) return new(declined, declined);
        var discussion = Discussion;
        var introduction = Introduction;
        // Affirmation needs the same explicit first clause in this fixture and the heard client turn.
        // The script can veto an ASR mistake; it cannot supply a missing spoken grant.
        string? actual = GrantClause(spoken);
        if (actual is not null && actual == GrantClause(expected))
        {
            if (actual.StartsWith("yes you may bridge ", StringComparison.Ordinal)) discussion = granted;
            if (actual.StartsWith("yes you may introduce ", StringComparison.Ordinal)) introduction = granted;
        }
        if (Refused(StopIntro)) introduction = declined;
        return new(discussion, introduction);
    }

    private static string? GrantClause(string text)
    {
        if (text.Contains('?')) return null;
        string first = Regex.Replace(text, @"^yes[.,]\s+(?=you may\b)", "yes ", Options);
        var clause = Regex.Match(first, @"^yes\s+you may (?:bridge|introduce)\b[^.!?]*(?:[.!]|$)", Options);
        if (!clause.Success || Regex.IsMatch(clause.Value, @"\b(?:no|not|never|don't|if|unless)\b", Options)) return null;
        return Regex.Replace(clause.Value.TrimEnd('.', '!').ToLowerInvariant(), @"[,\s]+", " ").Trim();
    }

    internal IEnumerable<CoachSignal> Signals()
    {
        foreach (var (finding, id, label) in new[] { (Discussion, "bridge", "Discussion"), (Introduction, "introduce", "Introduction") })
            if (finding.SourceId is { } source)
                yield return new("permission_" + id, finding.Decision == PermissionDecision.Granted ? "good" : "attention",
                    $"{label} permission: {finding.Decision}", source);
    }
}
