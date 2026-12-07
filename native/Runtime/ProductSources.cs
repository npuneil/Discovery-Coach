namespace ZavaDiscoveryCoach.Runtime;

public sealed record ProductSource(string Topic, string Category, string Scope)
{
    public string SourceId => "ZAVA-DEMO:" + Topic;
    public string Provenance => "Fictional Zava training catalog; not a bank product, offer or live CRM record.";
    public string Confirmation => "Availability, access, eligibility, licensing, geography and current terms require specialist confirmation.";
}

public static class ProductSources
{
    public static IReadOnlyList<ProductSource> Catalog { get; } =
    [
        new("mortgage", "Mortgage specialist", "Home loan discovery only; no rate, approval or eligibility claim."),
        new("life_insurance", "Life insurance specialist",
            "Life insurance specialist category only; no policy recommendation. Insurance purchase is not required for banking or credit."),
        new("estate_trust", "Estate / trust planning specialist",
            "Estate, trust and family planning alongside legal and tax advisors; access requires confirmation."),
        new("business_banking", "Business banker",
            "Business banking category only; no credit or eligibility determination."),
        new("treasury", "Business treasury specialist",
            "Business treasury category; collections/payroll requirements require discovery, not a feature promise.")
    ];
}
