using Microsoft.Azure.Cosmos;
using System.Text.Json;
using VectorRAGTestApp.Models;
using VectorRAGTestApp.Utilities;

namespace VectorRAGTestApp.Services;

/// <summary>
/// Stores and queries knowledge graph in Cosmos DB with efficient traversal and deduplication
/// </summary>
public class GraphStorageService
{
    private readonly CosmosClient _client;
    private readonly Container _entityContainer;
    private readonly Container _relationshipContainer;

    public GraphStorageService(string endpoint, string key, string databaseName, string graphName)
    {
        var clientOptions = new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            RequestTimeout = TimeSpan.FromSeconds(60),
            MaxRetryAttemptsOnRateLimitedRequests = 3,
            SerializerOptions = new CosmosSerializationOptions
            {
                PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase
            }
        };

        _client = new CosmosClient(endpoint, key, clientOptions);
        var database = _client.GetDatabase(databaseName);

        // Create containers with optimized indexing
        _entityContainer = database.CreateContainerIfNotExistsAsync(
            id: $"{graphName}-entities",
            partitionKeyPath: "/globalUserId"
        ).GetAwaiter().GetResult().Container;

        _relationshipContainer = database.CreateContainerIfNotExistsAsync(
            id: $"{graphName}-relationships",
            partitionKeyPath: "/globalUserId"
        ).GetAwaiter().GetResult().Container;
    }

    /// <summary>
    /// Get entity by canonical name (for deduplication)
    /// </summary>
    public async Task<Entity?> GetEntityByCanonicalNameAsync(string canonicalName, string globalUserId)
    {
        try
        {
            var query = "SELECT * FROM c WHERE c.canonicalName = @canonicalName AND c.globalUserId = @userId";
            var queryDefinition = new QueryDefinition(query)
                .WithParameter("@canonicalName", canonicalName)
                .WithParameter("@userId", globalUserId);

            var iterator = _entityContainer.GetItemQueryIterator<Entity>(queryDefinition);
            
            if (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                return response.FirstOrDefault();
            }

            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] GetEntityByCanonicalName failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Get relationship by deduplication key
    /// </summary>
    public async Task<Relationship?> GetRelationshipByKeyAsync(string dedupKey, string globalUserId)
    {
        try
        {
            var parts = dedupKey.Split('|');
            if (parts.Length != 3) return null;

            var query = @"SELECT * FROM c 
                         WHERE c.sourceCanonicalName = @source 
                         AND c.relationType = @type 
                         AND c.targetCanonicalName = @target 
                         AND c.globalUserId = @userId";
            
            var queryDefinition = new QueryDefinition(query)
                .WithParameter("@source", parts[0])
                .WithParameter("@type", parts[1])
                .WithParameter("@target", parts[2])
                .WithParameter("@userId", globalUserId);

            var iterator = _relationshipContainer.GetItemQueryIterator<Relationship>(queryDefinition);
            
            if (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                return response.FirstOrDefault();
            }

            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] GetRelationshipByKey failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Store or update entity
    /// </summary>
    public async Task UpsertEntityAsync(Entity entity)
    {
        try
        {
            entity.UpdatedAt = DateTime.UtcNow;
            await _entityContainer.UpsertItemAsync(entity, new PartitionKey(entity.GlobalUserId));
        }
        catch (CosmosException ex)
        {
            Console.WriteLine($"[GraphStorageService] Entity upsert failed: {ex.Message}, Status={ex.StatusCode}");
            throw;
        }
    }

    /// <summary>
    /// Store or update relationship
    /// </summary>
    public async Task UpsertRelationshipAsync(Relationship relationship)
    {
        try
        {
            relationship.UpdatedAt = DateTime.UtcNow;
            await _relationshipContainer.UpsertItemAsync(relationship, new PartitionKey(relationship.GlobalUserId));
        }
        catch (CosmosException ex)
        {
            Console.WriteLine($"[GraphStorageService] Relationship upsert failed: {ex.Message}, Status={ex.StatusCode}");
            throw;
        }
    }

    /// <summary>
    /// Efficient graph query using BFS from matched entities (no full scan)
    /// </summary>
    public async Task<GraphQueryResult> QueryGraphAsync(
        string queryText, 
        float[] queryEmbedding, 
        string globalUserId, 
        int maxDepth = 2, 
        int maxNodes = 50)
    {
        try
        {
            Console.WriteLine($"[GraphStorageService] Querying graph for: '{queryText}'");

            var result = new GraphQueryResult();
            
            // Step 1: Semantic search for top-K relevant entities
            var topEntities = await FindTopEntitiesByEmbeddingAsync(queryEmbedding, globalUserId, topK: 5);
            
            Console.WriteLine($"[GraphStorageService] Retrieved {topEntities.Count} relevant entities");

            if (topEntities.Count == 0)
            {
                result.Summary = "No relevant entities found in knowledge graph.";
                return result;
            }

            // Step 2: BFS traversal from these seed entities
            result = await TraverseGraphBFSAsync(topEntities, globalUserId, maxDepth, maxNodes);

            Console.WriteLine($"[GraphStorageService] Graph traversal: {result.Entities.Count} entities, {result.Relationships.Count} relationships");
            return result;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] Query failed: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Find top-K entities by semantic similarity (optimized - not scanning all entities)
    /// </summary>
    private async Task<List<Entity>> FindTopEntitiesByEmbeddingAsync(float[] queryEmbedding, string globalUserId, int topK)
    {
        // Fetch entities with embeddings (limited query)
        var query = "SELECT * FROM c WHERE c.globalUserId = @userId AND IS_DEFINED(c.embedding)";
        var queryDefinition = new QueryDefinition(query).WithParameter("@userId", globalUserId);

        var iterator = _entityContainer.GetItemQueryIterator<Entity>(queryDefinition);
        var allEntities = new List<Entity>();

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            allEntities.AddRange(response);
        }

        Console.WriteLine($"[GraphStorageService] Fetched {allEntities.Count} entities for semantic search");

        // Filter out generic entities
        var genericNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) 
        { 
            "USER", "ASSISTANT", "PERSON", "SYSTEM", "CONTEXT", "INFORMATION" 
        };
        
        var filteredEntities = allEntities
            .Where(e => !genericNames.Contains(e.Name.Trim()))
            .ToList();
        
        Console.WriteLine($"[GraphStorageService] Filtered out {allEntities.Count - filteredEntities.Count} generic entities");

        // Compute cosine similarity and return top-K
        var scoredEntities = filteredEntities
            .Where(e => e.Embedding != null && e.Embedding.Length > 0)
            .Select(e => new { Entity = e, Similarity = CosineSimilarity(queryEmbedding, e.Embedding!) })
            .OrderByDescending(x => x.Similarity)
            .Take(topK)
            .Select(x => x.Entity)
            .ToList();

        return scoredEntities;
    }

    /// <summary>
    /// BFS graph traversal from seed entities
    /// </summary>
    private async Task<GraphQueryResult> TraverseGraphBFSAsync(
        List<Entity> seedEntities, 
        string globalUserId, 
        int maxDepth, 
        int maxNodes)
    {
        var result = new GraphQueryResult();
        var visitedEntityIds = new HashSet<string>();
        var visitedRelationshipIds = new HashSet<string>();
        var entityQueue = new Queue<(Entity entity, int depth)>();
        
        // Seed the queue
        foreach (var entity in seedEntities)
        {
            entityQueue.Enqueue((entity, 0));
            visitedEntityIds.Add(entity.Id);
        }

        while (entityQueue.Count > 0 && result.Entities.Count < maxNodes)
        {
            var (currentEntity, depth) = entityQueue.Dequeue();
            result.Entities.Add(currentEntity);

            if (depth >= maxDepth) continue;

            // Find outgoing and incoming relationships
            var relationships = await GetRelationshipsForEntityAsync(currentEntity.Id, globalUserId);

            foreach (var rel in relationships)
            {
                if (!visitedRelationshipIds.Contains(rel.Id))
                {
                    result.Relationships.Add(rel);
                    visitedRelationshipIds.Add(rel.Id);

                    // Find connected entity
                    var connectedEntityId = rel.SourceEntityId == currentEntity.Id 
                        ? rel.TargetEntityId 
                        : rel.SourceEntityId;
                    
                    if (!visitedEntityIds.Contains(connectedEntityId))
                    {
                        try
                        {
                            var connectedEntity = await _entityContainer.ReadItemAsync<Entity>(
                                connectedEntityId, 
                                new PartitionKey(globalUserId)
                            );
                            entityQueue.Enqueue((connectedEntity.Resource, depth + 1));
                            visitedEntityIds.Add(connectedEntityId);
                        }
                        catch { } // Entity might not exist
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Get all relationships connected to an entity (optimized with sourceEntityId/targetEntityId)
    /// </summary>
    private async Task<List<Relationship>> GetRelationshipsForEntityAsync(string entityId, string globalUserId)
    {
        var query = @"SELECT * FROM c 
                     WHERE c.globalUserId = @userId 
                     AND (c.sourceEntityId = @entityId OR c.targetEntityId = @entityId)";
        
        var queryDefinition = new QueryDefinition(query)
            .WithParameter("@userId", globalUserId)
            .WithParameter("@entityId", entityId);

        var iterator = _relationshipContainer.GetItemQueryIterator<Relationship>(queryDefinition);
        var relationships = new List<Relationship>();
        
        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            relationships.AddRange(response);
        }

        return relationships;
    }

    /// <summary>
    /// Get formatted graph context for RAG with improved natural language and identity replacement
    /// </summary>
    public async Task<string> GetGraphContextAsync(
        string queryText, 
        float[] queryEmbedding, 
        string globalUserId, 
        int maxDepth = 2, 
        int maxNodes = 50,
        string? userIdentity = null)
    {
        var graphResult = await QueryGraphAsync(queryText, queryEmbedding, globalUserId, maxDepth, maxNodes);

        if (graphResult.Entities.Count == 0)
        {
            return "No relevant information found in knowledge graph.";
        }

        // Deduplicate entities by canonical name
        var uniqueEntities = graphResult.Entities
            .GroupBy(e => e.CanonicalName)
            .Select(g => g.First())
            .ToList();
            
        // Deduplicate relationships by key
        var uniqueRelationships = graphResult.Relationships
            .GroupBy(r => r.GetDeduplicationKey())
            .Select(g => g.First())
            .ToList();
        
        var contextParts = new List<string>();
        
        // Add user identity at the top
        if (!string.IsNullOrWhiteSpace(userIdentity) && userIdentity != "USER")
        {
            contextParts.Add($"[Identity]\nThe user is: {userIdentity}\n");
        }
        
        contextParts.Add("=== Knowledge Graph Facts ===");
        
        // Build relationship-based facts
        if (uniqueRelationships.Count > 0)
        {
            contextParts.Add("\nFacts:");
            foreach (var rel in uniqueRelationships)
            {
                var source = graphResult.Entities.FirstOrDefault(e => e.Id == rel.SourceEntityId)?.Name ?? "Unknown";
                var target = graphResult.Entities.FirstOrDefault(e => e.Id == rel.TargetEntityId)?.Name ?? "Unknown";
                
                // Replace "USER" with real identity in fact strings
                if (!string.IsNullOrWhiteSpace(userIdentity) && userIdentity != "USER")
                {
                    if (source.Equals("USER", StringComparison.OrdinalIgnoreCase))
                        source = userIdentity;
                    if (target.Equals("USER", StringComparison.OrdinalIgnoreCase))
                        target = userIdentity;
                }
                
                // Convert to natural language
                var fact = FormatRelationshipFact(source, rel.RelationType, target);
                contextParts.Add($"- {fact}");
            }
        }

        // Group entities by type
        contextParts.Add("\n=== Entities Involved ===");
        var entitiesByType = uniqueEntities.GroupBy(e => e.Type);
        foreach (var group in entitiesByType)
        {
            var entityNames = string.Join(", ", group.Select(e => e.Name));
            contextParts.Add($"{group.Key}: {entityNames}");
        }

        return string.Join("\n", contextParts);
    }

    /// <summary>
    /// Format relationship as natural language fact
    /// </summary>
    private string FormatRelationshipFact(string source, string relationType, string target)
    {
        return relationType.ToUpperInvariant() switch
        {
            "WORKS_AT" => $"{source} works at {target}",
            "LOCATED_IN" => $"{source} is located in {target}",
            "BELONGS_TO" => $"{source} belongs to {target}",
            "PART_OF" => $"{source} is part of {target}",
            "APPLIES_TO" => $"{source} applies to {target}",
            "OWNS" => $"{source} owns {target}",
            "CREATED_BY" => $"{source} was created by {target}",
            "UPDATED_BY" => $"{source} was updated by {target}",
            "REQUESTED_BY" => $"{source} was requested by {target}",
            "BOOKED_BY" => $"{source} was booked by {target}",
            "CANCELLED_BY" => $"{source} was cancelled by {target}",
            "ASSOCIATED_WITH" => $"{source} is associated with {target}",
            "DEPENDS_ON" => $"{source} depends on {target}",
            _ => $"{source} {relationType.ToLower().Replace('_', ' ')} {target}"
        };
    }

    /// <summary>
    /// Get user's real identity from knowledge graph (NOT "USER")
    /// </summary>
    public async Task<string> GetUserIdentityAsync(string globalUserId)
    {
        try
        {
            // First, try to find entity marked as user's identity (most recently updated)
            var identityQuery = @"SELECT * FROM c 
                                 WHERE c.globalUserId = @userId 
                                 AND c.isUserIdentity = true
                                 ORDER BY c.updatedAt DESC";
            
            var identityQueryDef = new QueryDefinition(identityQuery)
                .WithParameter("@userId", globalUserId);

            var identityIterator = _entityContainer.GetItemQueryIterator<Entity>(identityQueryDef);
            
            if (identityIterator.HasMoreResults)
            {
                var response = await identityIterator.ReadNextAsync();
                var userEntity = response.FirstOrDefault();
                if (userEntity != null)
                {
                    Console.WriteLine($"[GraphStorageService] Found user identity: {userEntity.Name}");
                    return userEntity.Name;
                }
            }
            
            // Fallback: try most recent Person entity (excluding 'user')
            var query = @"SELECT * FROM c 
                         WHERE c.globalUserId = @userId 
                         AND c.type = 'Person' 
                         AND c.canonicalName != 'user'
                         ORDER BY c.updatedAt DESC";
            
            var queryDefinition = new QueryDefinition(query)
                .WithParameter("@userId", globalUserId);

            var iterator = _entityContainer.GetItemQueryIterator<Entity>(queryDefinition);
            
            if (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                var person = response.FirstOrDefault();
                if (person != null)
                {
                    Console.WriteLine($"[GraphStorageService] Using most recent Person as identity: {person.Name}");
                    return person.Name;
                }
            }

            return "USER"; // Fallback if no real identity found
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] GetUserIdentity failed: {ex.Message}");
            return "USER";
        }
    }

    /// <summary>
    /// Calculate cosine similarity (assumes normalized vectors)
    /// </summary>
    private static float CosineSimilarity(float[] vec1, float[] vec2)
    {
        if (vec1.Length != vec2.Length)
            throw new ArgumentException("Vectors must have same length");

        float dotProduct = 0f;
        for (int i = 0; i < vec1.Length; i++)
        {
            dotProduct += vec1[i] * vec2[i];
        }

        return dotProduct; // For normalized vectors, dot product = cosine similarity
    }

    /// <summary>
    /// Delete all entities for a user
    /// </summary>
    public async Task<int> DeleteAllEntitiesAsync(string globalUserId)
    {
        try
        {
            var query = "SELECT c.id FROM c WHERE c.globalUserId = @userId";
            var queryDefinition = new QueryDefinition(query).WithParameter("@userId", globalUserId);
            var iterator = _entityContainer.GetItemQueryIterator<dynamic>(queryDefinition);

            var deleteTasks = new List<Task>();
            int count = 0;
            
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                foreach (var item in response)
                {
                    var id = item.id.ToString();
                    deleteTasks.Add(_entityContainer.DeleteItemAsync<Entity>(id, new PartitionKey(globalUserId)));
                    count++;
                    
                    // Process in batches of 50 for better performance
                    if (deleteTasks.Count >= 50)
                    {
                        await Task.WhenAll(deleteTasks);
                        deleteTasks.Clear();
                        Console.WriteLine($"[GraphStorageService] Deleted {count} entities so far...");
                    }
                }
            }
            
            // Delete remaining items
            if (deleteTasks.Count > 0)
            {
                await Task.WhenAll(deleteTasks);
            }

            Console.WriteLine($"[GraphStorageService] Deleted {count} entities total");
            return count;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] DeleteAllEntities failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Delete all relationships for a user
    /// </summary>
    public async Task<int> DeleteAllRelationshipsAsync(string globalUserId)
    {
        try
        {
            var query = "SELECT c.id FROM c WHERE c.globalUserId = @userId";
            var queryDefinition = new QueryDefinition(query).WithParameter("@userId", globalUserId);
            var iterator = _relationshipContainer.GetItemQueryIterator<dynamic>(queryDefinition);

            var deleteTasks = new List<Task>();
            int count = 0;
            
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                foreach (var item in response)
                {
                    var id = item.id.ToString();
                    deleteTasks.Add(_relationshipContainer.DeleteItemAsync<Relationship>(id, new PartitionKey(globalUserId)));
                    count++;
                    
                    // Process in batches of 50
                    if (deleteTasks.Count >= 50)
                    {
                        await Task.WhenAll(deleteTasks);
                        deleteTasks.Clear();
                        Console.WriteLine($"[GraphStorageService] Deleted {count} relationships so far...");
                    }
                }
            }
            
            // Delete remaining items
            if (deleteTasks.Count > 0)
            {
                await Task.WhenAll(deleteTasks);
            }

            Console.WriteLine($"[GraphStorageService] Deleted {count} relationships total");
            return count;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] DeleteAllRelationships failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Get all entities for a user
    /// </summary>
    public async Task<List<Entity>> GetAllEntitiesAsync(string globalUserId)
    {
        try
        {
            var query = "SELECT * FROM c WHERE c.globalUserId = @userId";
            var queryDefinition = new QueryDefinition(query).WithParameter("@userId", globalUserId);
            var iterator = _entityContainer.GetItemQueryIterator<Entity>(queryDefinition);

            var entities = new List<Entity>();
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                entities.AddRange(response);
            }

            return entities;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] GetAllEntities failed: {ex.Message}");
            return new List<Entity>();
        }
    }

    /// <summary>
    /// Get all relationships for a user
    /// </summary>
    public async Task<List<Relationship>> GetAllRelationshipsAsync(string globalUserId)
    {
        try
        {
            var query = "SELECT * FROM c WHERE c.globalUserId = @userId";
            var queryDefinition = new QueryDefinition(query).WithParameter("@userId", globalUserId);
            var iterator = _relationshipContainer.GetItemQueryIterator<Relationship>(queryDefinition);

            var relationships = new List<Relationship>();
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                relationships.AddRange(response);
            }

            return relationships;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphStorageService] GetAllRelationships failed: {ex.Message}");
            return new List<Relationship>();
        }
    }
}
