using VectorRAGTestApp.Models;

namespace VectorRAGTestApp.Services;

/// <summary>
/// Interface for graph query operations
/// Abstracts graph traversal - currently Neo4j, previously in-memory BFS
/// </summary>
public interface IGraphQueryService
{
    /// <summary>
    /// Query graph starting from seed entity IDs with Cypher-based traversal
    /// </summary>
    /// <param name="userId">User partition key</param>
    /// <param name="seedEntityIds">Starting points for graph traversal</param>
    /// <param name="maxDepth">Maximum traversal depth</param>
    /// <param name="maxNodes">Maximum nodes to return</param>
    /// <returns>Graph query result with entities and relationships</returns>
    Task<GraphQueryResult> QueryGraphAsync(
        string userId,
        List<string> seedEntityIds,
        int maxDepth = 2,
        int maxNodes = 50
    );

    /// <summary>
    /// Find relevant entity IDs by semantic search on embeddings
    /// </summary>
    /// <param name="userId">User partition key</param>
    /// <param name="queryEmbedding">Query vector for semantic search</param>
    /// <param name="topK">Number of entities to return</param>
    /// <returns>List of entity IDs ranked by relevance</returns>
    Task<List<string>> FindSeedEntitiesByEmbeddingAsync(
        string userId,
        float[] queryEmbedding,
        int topK = 5
    );

    /// <summary>
    /// Get formatted graph context for RAG
    /// </summary>
    /// <param name="queryText">User query text</param>
    /// <param name="queryEmbedding">Query embedding for seed entity discovery</param>
    /// <param name="userId">User partition key</param>
    /// <param name="maxDepth">Maximum traversal depth</param>
    /// <param name="maxNodes">Maximum nodes to return</param>
    /// <param name="userIdentity">User's real identity for replacement</param>
    /// <returns>Formatted context string for LLM</returns>
    Task<string> GetGraphContextForRAGAsync(
        string queryText,
        float[] queryEmbedding,
        string userId,
        int maxDepth = 2,
        int maxNodes = 50,
        string? userIdentity = null
    );

    /// <summary>
    /// Get user's real identity from knowledge graph (NOT "USER")
    /// </summary>
    /// <param name="globalUserId">User partition key</param>
    /// <returns>User's actual name or "USER" if not found</returns>
    Task<string> GetUserIdentityAsync(string globalUserId);
}
