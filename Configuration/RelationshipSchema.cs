namespace VectorRAGTestApp.Configuration;

/// <summary>
/// Relationship definition from schema
/// </summary>
public class RelationshipDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> SourceTypes { get; set; } = new();
    public List<string> TargetTypes { get; set; } = new();
    public List<string> Examples { get; set; } = new();
}

/// <summary>
/// Complete relationship schema loaded from JSON
/// </summary>
public class RelationshipSchema
{
    public string Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<RelationshipDefinition> Relationships { get; set; } = new();
}
