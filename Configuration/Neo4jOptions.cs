namespace VectorRAGTestApp.Configuration;

/// <summary>
/// Neo4j connection configuration
/// </summary>
public class Neo4jOptions
{
    public string Uri { get; set; } = "bolt://localhost:7687";
    public string Username { get; set; } = "neo4j";
    public string Password { get; set; } = string.Empty;
    public bool Enabled { get; set; } = false; // Feature flag
    public bool UseCosmosGraphFallback { get; set; } = true; // DISABLE for pure Neo4j testing
    public int MaxConnectionPoolSize { get; set; } = 50;
    public int ConnectionTimeoutSeconds { get; set; } = 30;
}
