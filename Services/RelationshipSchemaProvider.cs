using System.Text.Json;

namespace VectorRAGTestApp.Services;

/// <summary>
/// Interface for relationship schema management
/// </summary>
public interface IRelationshipSchemaProvider
{
    /// <summary>
    /// Get allowed relationship types
    /// </summary>
    HashSet<string> GetAllowedRelationshipTypes();
    
    /// <summary>
    /// Check if a relationship type is valid
    /// </summary>
    bool IsValidRelationshipType(string relationshipType);
    
    /// <summary>
    /// Get relationship definition by name
    /// </summary>
    Configuration.RelationshipDefinition? GetRelationshipDefinition(string relationshipType);
    
    /// <summary>
    /// Get all relationship definitions
    /// </summary>
    List<Configuration.RelationshipDefinition> GetAllRelationships();
    
    /// <summary>
    /// Get schema version
    /// </summary>
    string GetSchemaVersion();
    
    /// <summary>
    /// Generate extraction instructions from schema (for LLM prompt)
    /// </summary>
    string GenerateExtractionInstructions();
}

/// <summary>
/// Loads and manages relationship schema from local JSON file
/// Designed to support remote schema loading in the future
/// </summary>
public class RelationshipSchemaProvider : IRelationshipSchemaProvider
{
    private readonly Configuration.RelationshipSchema _schema;
    private readonly HashSet<string> _allowedTypes;
    private readonly Dictionary<string, Configuration.RelationshipDefinition> _relationshipMap;
    private readonly ILogger<RelationshipSchemaProvider> _logger;

    public RelationshipSchemaProvider(ILogger<RelationshipSchemaProvider> logger)
    {
        _logger = logger;
        
        // Load schema from local JSON (future: support remote loading)
        var schemaPath = Path.Combine(AppContext.BaseDirectory, "Configuration", "RelationshipSchema.json");
        
        if (!File.Exists(schemaPath))
        {
            throw new FileNotFoundException($"Relationship schema not found at: {schemaPath}");
        }

        var schemaJson = File.ReadAllText(schemaPath);
        _schema = JsonSerializer.Deserialize<Configuration.RelationshipSchema>(schemaJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("Failed to deserialize relationship schema");

        // Build lookup structures
        _allowedTypes = new HashSet<string>(
            _schema.Relationships.Select(r => r.Name.ToUpperInvariant()), 
            StringComparer.OrdinalIgnoreCase
        );
        
        _relationshipMap = _schema.Relationships.ToDictionary(
            r => r.Name.ToUpperInvariant(), 
            r => r,
            StringComparer.OrdinalIgnoreCase
        );

        _logger.LogInformation(
            "[RelationshipSchemaProvider] Loaded schema v{Version} with {Count} relationship types",
            _schema.Version, _allowedTypes.Count
        );
    }

    public HashSet<string> GetAllowedRelationshipTypes() => _allowedTypes;

    public bool IsValidRelationshipType(string relationshipType)
    {
        return _allowedTypes.Contains(relationshipType.ToUpperInvariant());
    }

    public Configuration.RelationshipDefinition? GetRelationshipDefinition(string relationshipType)
    {
        _relationshipMap.TryGetValue(relationshipType.ToUpperInvariant(), out var definition);
        return definition;
    }

    public List<Configuration.RelationshipDefinition> GetAllRelationships()
    {
        return _schema.Relationships;
    }

    public string GetSchemaVersion() => _schema.Version;

    /// <summary>
    /// Generate extraction instructions from schema for LLM prompt
    /// This replaces the hard-coded extraction logic
    /// </summary>
    public string GenerateExtractionInstructions()
    {
        var instructions = new List<string>
        {
            "=== RELATIONSHIP EXTRACTION RULES ===",
            "",
            "You must ONLY propose relationships from the following AUTHORITATIVE schema.",
            "Any relationship not in this list will be REJECTED by the system.",
            "",
            "Allowed Relationship Types:"
        };

        foreach (var rel in _schema.Relationships)
        {
            instructions.Add($"\n• {rel.Name}");
            instructions.Add($"  Description: {rel.Description}");
            
            if (rel.Examples.Any())
            {
                instructions.Add($"  Examples: {string.Join(", ", rel.Examples)}");
            }
        }

        instructions.Add("");
        instructions.Add("CRITICAL RULES:");
        instructions.Add("1. Use ONLY the relationship types listed above (exact names)");
        instructions.Add("2. Do NOT invent new relationship types");
        instructions.Add("3. If uncertain, use ASSOCIATED_WITH as fallback");
        instructions.Add("4. Return relationship type names EXACTLY as shown (uppercase with underscores)");

        return string.Join("\n", instructions);
    }
}
