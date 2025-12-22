using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Options;
using VectorRAGTestApp.Configuration;
using VectorRAGTestApp.Models;

namespace VectorRAGTestApp.Services.VectorRAG;

public class VectorStorageService
{
    private readonly CosmosClient _cosmosClient;
    private readonly Container _container;
    private readonly string _databaseName;
    private readonly string _containerName;

    public VectorStorageService(IOptions<CosmosOptions> options)
    {
        var config = options.Value;
        
        if (string.IsNullOrWhiteSpace(config.Endpoint))
            throw new ArgumentException("CosmosDb:Endpoint is required", nameof(config.Endpoint));
        if (string.IsNullOrWhiteSpace(config.Key))
            throw new ArgumentException("CosmosDb:Key is required", nameof(config.Key));
        if (string.IsNullOrWhiteSpace(config.DatabaseName))
            throw new ArgumentException("CosmosDb:DatabaseName is required", nameof(config.DatabaseName));
        if (string.IsNullOrWhiteSpace(config.ContainerName))
            throw new ArgumentException("CosmosDb:ContainerName is required", nameof(config.ContainerName));

        var clientOptions = new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,  // More reliable for firewalls/VPNs
            RequestTimeout = TimeSpan.FromSeconds(60),
            SerializerOptions = new CosmosSerializationOptions
            {
                PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase
            }
        };

        _cosmosClient = new CosmosClient(config.Endpoint, config.Key, clientOptions);
        _databaseName = config.DatabaseName;
        _containerName = config.ContainerName;
        _container = _cosmosClient.GetContainer(_databaseName, _containerName);
    }

    public async Task UpsertAsync(VectorDocument doc, CancellationToken cancellationToken = default)
    {
        if (doc == null)
            throw new ArgumentNullException(nameof(doc));
        if (string.IsNullOrWhiteSpace(doc.GlobalUserId))
            throw new ArgumentException("GlobalUserId is required", nameof(doc.GlobalUserId));

        try
        {
            // Normalize embedding before storage
            if (doc.Embedding != null && doc.Embedding.Count > 0)
            {
                doc.Embedding = EmbeddingService.NormalizeVector(doc.Embedding.ToArray());
            }

            await _container.UpsertItemAsync(
                doc,
                new PartitionKey(doc.GlobalUserId),
                cancellationToken: cancellationToken);
        }
        catch (CosmosException ex)
        {
            Console.WriteLine($"[VectorStorageService] Cosmos DB upsert failed: {ex.Message}, Status={ex.StatusCode}");
            throw;
        }
    }

    public async Task<IReadOnlyList<VectorDocument>> SearchAsync(
        string globalUserId,
        IReadOnlyList<float> queryEmbedding,
        int topK = 5,
        CancellationToken cancellationToken = default)
    {
        // Validate input parameters
        if (string.IsNullOrWhiteSpace(globalUserId))
            throw new ArgumentException("GlobalUserId cannot be empty", nameof(globalUserId));
        if (queryEmbedding == null || queryEmbedding.Count == 0)
            throw new ArgumentException("Query embedding cannot be empty", nameof(queryEmbedding));

        Console.WriteLine("[VectorStorageService] Using optimized client-side vector search...");

        // VectorDistance requires vector index - skip and use optimized client-side
        return await SearchAsyncClientSide(globalUserId, queryEmbedding, topK, cancellationToken);
    }

    /// <summary>
    /// Client-side vector similarity search (optimized)
    /// </summary>
    /// <remarks>
    /// ═══════════════════════════════════════════════════════════════════════════
    /// CLIENT-SIDE VECTOR SEARCH: Cosine Similarity Ranking
    /// ═══════════════════════════════════════════════════════════════════════════
    /// Why Client-Side?
    /// - Cosmos DB vector indexing requires specific container configuration
    /// - VectorDistance() requires vector index policy (not always available)
    /// - Client-side approach works universally without schema changes
    /// 
    /// Strategy:
    /// 1. Fetch recent 30 documents (reduced from 100 for performance)
    /// 2. Calculate cosine similarity in parallel (AsParallel)
    /// 3. Rank by similarity score
    /// 4. Return top-K results
    /// 
    /// Optimizations:
    /// - Normalized embeddings stored (dot product = cosine similarity)
    /// - Parallel LINQ for similarity calculation
    /// - Single-page fetch (MaxItemCount=30)
    /// - Partition key specified (avoids cross-partition query)
    /// 
    /// Performance:
    /// - Cosmos fetch: 100-200ms (30 documents)
    /// - Similarity calc: 10-30ms (parallel on 30 docs)
    /// - Total: 150-250ms for vector search
    /// 
    /// Tradeoff:
    /// - Only searches recent 30 documents (may miss older relevant content)
    /// - Acceptable for conversational workloads (recency prioritized)
    /// - Could use Cosmos vector index for full-dataset search in production
    /// ═══════════════════════════════════════════════════════════════════════════
    /// </remarks>
    private async Task<IReadOnlyList<VectorDocument>> SearchAsyncClientSide(
        string globalUserId,
        IReadOnlyList<float> queryEmbedding,
        int topK,
        CancellationToken cancellationToken)
    {
        var totalStopwatch = System.Diagnostics.Stopwatch.StartNew();
        
        // Optimized: Fetch only 30 most recent documents for performance
        var query = "SELECT TOP 30 * FROM c WHERE c.globalUserId = @userId ORDER BY c.createdAt DESC";
        var queryDefinition = new QueryDefinition(query).WithParameter("@userId", globalUserId);

        var allDocs = new List<VectorDocument>();
        double totalRU = 0;

        var fetchStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var iterator = _container.GetItemQueryIterator<dynamic>(
            queryDefinition,
            requestOptions: new QueryRequestOptions
            {
                PartitionKey = new PartitionKey(globalUserId),
                MaxItemCount = 30, // Fetch all in one page
                MaxConcurrency = 1 // Single partition, no need for concurrency
            });

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync(cancellationToken);
            totalRU += response.RequestCharge;

            foreach (var item in response)
            {
                var jItem = (Newtonsoft.Json.Linq.JObject)item;
                var embeddingArray = jItem["embedding"]?.Select(t => (float)t).ToArray() ?? Array.Empty<float>();

                var doc = new VectorDocument
                {
                    Id = jItem["id"].ToString(),
                    GlobalUserId = jItem["globalUserId"].ToString(),
                    Kind = jItem["kind"]?.ToString() ?? "unknown",
                    SourceId = jItem["sourceId"]?.ToString() ?? "unknown",
                    Text = jItem["text"]?.ToString() ?? string.Empty,
                    Embedding = embeddingArray,
                    CreatedAt = jItem["createdAt"] != null ? DateTime.Parse(jItem["createdAt"].ToString()) : DateTime.UtcNow
                };
                allDocs.Add(doc);
            }
        }
        fetchStopwatch.Stop();
        Console.WriteLine($"[VectorStorageService] ⏱️ Cosmos fetch: {fetchStopwatch.ElapsedMilliseconds}ms");

        // Parallel similarity calculation for better performance
        var calcStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var scored = allDocs
            .Where(d => d.Embedding.Count > 0)
            .AsParallel()
            .Select(doc => new { Doc = doc, Similarity = CosineSimilarity(queryEmbedding, doc.Embedding) })
            .OrderByDescending(x => x.Similarity)
            .ToList();
        calcStopwatch.Stop();
        Console.WriteLine($"[VectorStorageService] ⏱️ Similarity calc: {calcStopwatch.ElapsedMilliseconds}ms");

        var filteredScored = scored
            .Where(x => 
                x.Doc.SourceId != "assistant-response" || 
                (!x.Doc.Text.StartsWith("I don't know", StringComparison.OrdinalIgnoreCase) &&
                 !x.Doc.Text.Contains("I don't have information", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        
        var boostedScored = filteredScored.Select(x => new
        {
            x.Doc,
            BoostedScore = x.Doc.SourceId == "assistant-response" ? x.Similarity * 1.5f : x.Similarity
        })
        .OrderByDescending(x => x.BoostedScore)
        .Take(topK)
        .ToList();

        totalStopwatch.Stop();
        Console.WriteLine($"[VectorStorageService] Client-side fallback retrieved {boostedScored.Count} documents (RU={totalRU:F2}) | Total: {totalStopwatch.ElapsedMilliseconds}ms");
        return boostedScored.Select(x => x.Doc).ToList();
    }

    private static float CosineSimilarity(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        if (a.Count != b.Count)
            throw new ArgumentException("Vectors must have the same dimensions");

        float dot = 0, magA = 0, magB = 0;
        for (int i = 0; i < a.Count; i++)
        {
            dot += a[i] * b[i];
            magA += a[i] * a[i];
            magB += b[i] * b[i];
        }
        
        return dot / (MathF.Sqrt(magA) * MathF.Sqrt(magB));
    }

    /// <summary>
    /// Delete all vector documents for a user
    /// </summary>
    public async Task<int> DeleteAllAsync(string globalUserId, CancellationToken cancellationToken = default)
    {
        try
        {
            var query = "SELECT c.id FROM c WHERE c.globalUserId = @userId";
            var queryDefinition = new QueryDefinition(query).WithParameter("@userId", globalUserId);
            var iterator = _container.GetItemQueryIterator<dynamic>(
                queryDefinition,
                requestOptions: new QueryRequestOptions
                {
                    PartitionKey = new PartitionKey(globalUserId)
                });

            var deleteTasks = new List<Task>();
            int count = 0;
            
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync(cancellationToken);
                foreach (var item in response)
                {
                    var id = item.id.ToString();
                    deleteTasks.Add(_container.DeleteItemAsync<VectorDocument>(id, new PartitionKey(globalUserId), cancellationToken: cancellationToken));
                    count++;
                    
                    // Process in batches of 50 for better performance
                    if (deleteTasks.Count >= 50)
                    {
                        await Task.WhenAll(deleteTasks);
                        deleteTasks.Clear();
                        Console.WriteLine($"[VectorStorageService] Deleted {count} documents so far...");
                    }
                }
            }
            
            // Delete remaining items
            if (deleteTasks.Count > 0)
            {
                await Task.WhenAll(deleteTasks);
            }

            Console.WriteLine($"[VectorStorageService] Deleted {count} vector documents total");
            return count;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VectorStorageService] DeleteAll failed: {ex.Message}");
            return 0;
        }
    }
}

