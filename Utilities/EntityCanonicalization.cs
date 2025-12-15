namespace VectorRAGTestApp.Utilities;

/// <summary>
/// Utility for canonicalizing entity names to ensure consistent deduplication
/// </summary>
public static class EntityCanonicalization
{
    /// <summary>
    /// Canonicalize an entity name for deduplication
    /// </summary>
    public static string CanonicalizeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        // Trim whitespace
        var canonical = raw.Trim();

        // Lowercase
        canonical = canonical.ToLowerInvariant();

        // Remove trailing punctuation
        canonical = canonical.TrimEnd('.', ',', '!', '?', ';', ':');

        // Replace multiple spaces with single space
        while (canonical.Contains("  "))
        {
            canonical = canonical.Replace("  ", " ");
        }

        return canonical;
    }

    /// <summary>
    /// Normalize entity type to standard categories
    /// </summary>
    public static string NormalizeEntityType(string rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
            return "Concept";

        var normalized = rawType.Trim().ToLowerInvariant();

        return normalized switch
        {
            "person" or "people" or "human" or "individual" => "Person",
            "organization" or "org" or "company" or "corporation" or "business" => "Organization",
            "product" or "item" or "good" or "merchandise" => "Product",
            "location" or "place" or "city" or "country" or "region" => "Location",
            "concept" or "idea" or "notion" => "Concept",
            "skill" or "ability" or "competency" => "Skill",
            "event" or "occurrence" or "happening" => "Event",
            "technology" or "tech" or "tool" => "Technology",
            _ => "Concept"
        };
    }
}
