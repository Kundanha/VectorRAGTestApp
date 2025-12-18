using VectorRAGTestApp.Models;

namespace VectorRAGTestApp.Services.LocalRAG;

/// <summary>
/// Adapter to make legacy Cosmos GraphStorageService work with IGraphQueryService interface
/// DEPRECATED: Use Neo4jGraphQueryService in production
/// This exists only for graceful fallback when Neo4j is not configured
/// </summary>
public class CosmosGraphQueryServiceAdapter : IGraphQueryService
{
    private readonly GraphStorageService _graphStorage;
    private readonly ILogger _logger;

    public CosmosGraphQueryServiceAdapter(
        GraphStorageService graphStorage,
        ILogger logger)
    {
        _graphStorage = graphStorage;
        _logger = logger;
        
        _logger.LogWarning(
            "[CosmosGraphQueryServiceAdapter] Using DEPRECATED in-memory BFS traversal. " +
            "Configure Neo4j for production-grade graph queries."
        );
    }

    public async Task<GraphQueryResult> QueryGraphAsync(
        string userId,
        List<string> seedEntityIds,
        int maxDepth = 2,
        int maxNodes = 50)
    {
        // Delegate to legacy BFS traversal in GraphStorageService
        _logger.LogDebug(
            "[CosmosGraphQueryServiceAdapter] Using legacy traversal | Seeds: {Count}",
            seedEntityIds.Count
        );

        // Note: Legacy GraphStorageService doesn't support seed entity IDs directly
        // This is a limitation of the old approach
        // For now, return empty result - full query requires semantic search
        
        _logger.LogWarning(
            "[CosmosGraphQueryServiceAdapter] Direct seed entity query not supported in legacy mode. " +
            "Use GetGraphContextForRAGAsync instead."
        );
        
        return new GraphQueryResult
        {
            Entities = new List<Entity>(),
            Relationships = new List<Relationship>(),
            Summary = "Legacy mode: Use GetGraphContextForRAGAsync for queries"
        };
    }

    public async Task<List<string>> FindSeedEntitiesByEmbeddingAsync(
        string userId,
        float[] queryEmbedding,
        int topK = 5)
    {
        // This functionality exists in GraphStorageService but is private
        // We'd need to expose it or duplicate the logic
        // For now, return empty list
        
        _logger.LogWarning(
            "[CosmosGraphQueryServiceAdapter] Seed entity discovery not exposed in legacy mode"
        );
        
        return new List<string>();
    }

    public async Task<string> GetGraphContextForRAGAsync(
        string queryText,
        float[] queryEmbedding,
        string userId,
        int maxDepth = 2,
        int maxNodes = 50,
        string? userIdentity = null)
    {
        // Delegate to existing GetGraphContextAsync method
        return await _graphStorage.GetGraphContextAsync(
            queryText,
            queryEmbedding,
            userId,
            maxDepth,
            maxNodes,
            userIdentity
        );
    }

    public async Task<string> GetUserIdentityAsync(string globalUserId)
    {
        // Delegate to GraphStorageService (which now returns "USER" placeholder)
        return await _graphStorage.GetUserIdentityAsync(globalUserId);
    }
}
