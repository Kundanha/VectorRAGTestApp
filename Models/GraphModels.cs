namespace VectorRAGTestApp.Models;

/// <summary>
/// Represents an entity extracted from text (e.g., Person, Organization, Location)
/// </summary>
public class Entity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string CanonicalName { get; set; } = string.Empty; // Normalized lowercase name for deduplication
    public string Type { get; set; } = string.Empty; // Person, Organization, Location, Concept, etc.
    public List<string> AlternateNames { get; set; } = new(); // Other names this entity is known by
    public Dictionary<string, object> Properties { get; set; } = new();
    public bool IsUserIdentity { get; set; } = false; // TRUE if this entity represents the user themselves
    public string GlobalUserId { get; set; } = string.Empty;
    public float[]? Embedding { get; set; } // Normalized vector for semantic entity search
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Represents a relationship between two entities (e.g., "Kundan WORKS_AT Microsoft")
/// </summary>
public class Relationship
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string SourceEntityId { get; set; } = string.Empty;
    public string TargetEntityId { get; set; } = string.Empty;
    public string SourceCanonicalName { get; set; } = string.Empty; // Canonical source for deduplication
    public string TargetCanonicalName { get; set; } = string.Empty; // Canonical target for deduplication
    public string RelationType { get; set; } = string.Empty; // WORKS_AT, LOCATED_IN, KNOWS, etc.
    public Dictionary<string, object> Properties { get; set; } = new();
    public double Confidence { get; set; } = 1.0; // Optional confidence score
    public string GlobalUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    
    /// <summary>
    /// Generate unique key for deduplication: sourceCanonical|relationType|targetCanonical
    /// </summary>
    public string GetDeduplicationKey() => 
        $"{SourceCanonicalName}|{RelationType}|{TargetCanonicalName}";
}

/// <summary>
/// Knowledge graph extracted from conversation
/// </summary>
public class KnowledgeGraph
{
    public List<Entity> Entities { get; set; } = new();
    public List<Relationship> Relationships { get; set; } = new();
}

/// <summary>
/// Result from graph traversal query
/// </summary>
public class GraphQueryResult
{
    public List<Entity> Entities { get; set; } = new();
    public List<Relationship> Relationships { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}
