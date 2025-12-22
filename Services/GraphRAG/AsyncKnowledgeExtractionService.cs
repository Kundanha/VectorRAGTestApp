using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using VectorRAGTestApp.Configuration;
using VectorRAGTestApp.Models;
using VectorRAGTestApp.Services.VectorRAG;
using VectorRAGTestApp.Services.LocalRAG;

namespace VectorRAGTestApp.Services.GraphRAG;

/// <summary>
/// Asynchronous knowledge extraction request
/// </summary>
public class ExtractionRequest
{
    public string UserMessage { get; set; } = string.Empty;
    public string AssistantResponse { get; set; } = string.Empty;
    public string GlobalUserId { get; set; } = string.Empty;
    public string? ConversationHistory { get; set; }
    public string? UserIdentity { get; set; }
}

/// <summary>
/// Interface for async knowledge extraction queue
/// </summary>
public interface IAsyncKnowledgeExtractionService
{
    /// <summary>
    /// Enqueue extraction request (non-blocking)
    /// </summary>
    ValueTask QueueExtractionAsync(ExtractionRequest request);
    
    /// <summary>
    /// Get queue depth (for monitoring)
    /// </summary>
    int GetQueueDepth();
}

/// <summary>
/// Background service for asynchronous knowledge graph extraction
/// </summary>
/// <remarks>
/// ═══════════════════════════════════════════════════════════════════════════
/// BACKGROUND KNOWLEDGE EXTRACTION: Non-Blocking Graph Building
/// ═══════════════════════════════════════════════════════════════════════════
/// Design Pattern: Fire-and-Forget with Dual-Write (Cosmos + Neo4j)
/// 
/// Architecture:
/// - Hosted service runs continuously in background
/// - Uses System.Threading.Channels for thread-safe queue
/// - Bounded capacity: 1000 requests (configurable)
/// - Dual-write: Cosmos Graph API + Neo4j Cypher
/// 
/// Extraction Pipeline:
/// 1. Controller queues extraction request (~1ms, non-blocking)
/// 2. Background worker picks up request from channel
/// 3. Calls GraphExtractionService.ExtractKnowledgeGraphAsync()
///    - GPT-4o extracts entities + relationships (2-5s)
///    - Schema validation and canonicalization
///    - Embedding generation for entities
/// 4. Stores in Cosmos Graph API (1-2s)
/// 5. Stores in Neo4j with Cypher MERGE (1-2s)
/// 6. Logs success/failure (does not affect user)
/// 
/// Performance Impact:
/// - Synchronous: +5-10 seconds per request (unacceptable UX)
/// - Asynchronous: +1-5ms per request (imperceptible)
/// - Savings: ~5-10 seconds per user interaction
/// 
/// Reliability:
/// - Safe to drop: User already has their answer
/// - Graceful degradation: Missing graph data only affects future queries
/// - Extraction errors logged but don't crash service
/// 
/// Knowledge Graph Growth:
/// - Learns continuously from conversations
/// - Accumulates entities (people, orgs, products, concepts)
/// - Builds relationships (works_at, manages, located_in, etc.)
/// - First query: Empty graph → Future queries: Rich context
/// ═══════════════════════════════════════════════════════════════════════════
/// </remarks>
public class AsyncKnowledgeExtractionService : BackgroundService, IAsyncKnowledgeExtractionService
{
    private readonly Channel<ExtractionRequest> _queue;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<AsyncKnowledgeExtractionService> _logger;
    private readonly Neo4jOptions _neo4jOptions;
    private readonly IDriver? _neo4jDriver;
    private const int MaxQueueSize = 1000;

    public AsyncKnowledgeExtractionService(
        IServiceScopeFactory serviceScopeFactory,
        ILogger<AsyncKnowledgeExtractionService> logger,
        IOptions<Neo4jOptions> neo4jOptions)
    {
        _queue = Channel.CreateBounded<ExtractionRequest>(new BoundedChannelOptions(MaxQueueSize)
        {
            FullMode = BoundedChannelFullMode.DropOldest // Drop oldest if queue full
        });
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
        _neo4jOptions = neo4jOptions.Value;

        // Initialize Neo4j driver if enabled
        if (_neo4jOptions.Enabled && !string.IsNullOrEmpty(_neo4jOptions.Uri))
        {
            try
            {
                _neo4jDriver = GraphDatabase.Driver(
                    _neo4jOptions.Uri,
                    AuthTokens.Basic(_neo4jOptions.Username, _neo4jOptions.Password)
                );
                _logger.LogInformation("[AsyncExtraction] Neo4j writer enabled at {Uri}", _neo4jOptions.Uri);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[AsyncExtraction] Failed to initialize Neo4j driver");
                _neo4jDriver = null;
            }
        }
        else
        {
            _logger.LogWarning("[AsyncExtraction] Neo4j writer disabled - extraction will only write to Cosmos");
        }
    }

    /// <summary>
    /// Enqueue extraction request (non-blocking, safe to call from request path)
    /// </summary>
    public async ValueTask QueueExtractionAsync(ExtractionRequest request)
    {
        await _queue.Writer.WriteAsync(request);
        _logger.LogDebug(
            "[AsyncExtraction] Queued extraction for user {UserId} | Queue depth: {Depth}",
            request.GlobalUserId, GetQueueDepth()
        );
    }

    public int GetQueueDepth()
    {
        return _queue.Reader.Count;
    }

    /// <summary>
    /// Background worker loop
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[AsyncExtraction] Background worker started");

        await foreach (var request in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessExtractionAsync(request, stoppingToken);
            }
            catch (Exception ex)
            {
                // CRITICAL: Never throw - extraction failure must not crash service
                _logger.LogError(ex, 
                    "[AsyncExtraction] Extraction failed for user {UserId} | Error: {Error}",
                    request.GlobalUserId, ex.Message
                );
                // Drop failed extraction silently
            }
        }

        _logger.LogInformation("[AsyncExtraction] Background worker stopped");
    }

    /// <summary>
    /// Process extraction with schema validation
    /// </summary>
    private async Task ProcessExtractionAsync(ExtractionRequest request, CancellationToken cancellationToken)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var extractionService = scope.ServiceProvider.GetRequiredService<GraphExtractionService>();
        var graphStorage = scope.ServiceProvider.GetRequiredService<GraphStorageService>();

        var startTime = DateTime.UtcNow;
        
        _logger.LogInformation(
            "[AsyncExtraction] Starting extraction | UserId: {UserId}",
            request.GlobalUserId
        );

        try
        {
            // Extract knowledge graph with schema validation
            var graph = await extractionService.ExtractKnowledgeGraphAsync(
                request.UserMessage,
                request.AssistantResponse,
                request.GlobalUserId,
                request.ConversationHistory,
                request.UserIdentity
            );

            if (graph.Entities.Count == 0 && graph.Relationships.Count == 0)
            {
                _logger.LogDebug(
                    "[AsyncExtraction] No entities/relationships extracted for user {UserId}",
                    request.GlobalUserId
                );
                return;
            }

            // Store ONLY to Neo4j (not Cosmos)
            // Cosmos is for conversation transcripts + vectors ONLY
            if (_neo4jDriver != null)
            {
                await WriteToNeo4jAsync(graph, request.GlobalUserId);
            }
            else
            {
                _logger.LogError("[AsyncExtraction] Neo4j driver not available - entities/relationships will be LOST!");
            }

            var duration = (DateTime.UtcNow - startTime).TotalMilliseconds;
            
            _logger.LogInformation(
                "[AsyncExtraction] Completed | UserId: {UserId} | Entities: {Entities} | Relationships: {Relationships} | Duration: {Duration}ms",
                request.GlobalUserId, graph.Entities.Count, graph.Relationships.Count, duration
            );
        }
        catch (Exception ex)
        {
            // Schema validation failure or storage failure
            _logger.LogWarning(ex,
                "[AsyncExtraction] Extraction or storage failed | UserId: {UserId} | Error: {Error}",
                request.GlobalUserId, ex.Message
            );
            // Drop failed extraction - does not affect user experience
        }
    }

    /// <summary>
    /// Write extracted graph to Neo4j
    /// </summary>
    private async Task WriteToNeo4jAsync(KnowledgeGraph graph, string userId)
    {
        if (_neo4jDriver == null)
        {
            _logger.LogDebug("[AsyncExtraction] Neo4j driver is null, skipping write");
            return;
        }

        _logger.LogInformation(
            "[AsyncExtraction] Starting Neo4j write | Entities: {Entities} | Relationships: {Relationships}",
            graph.Entities.Count, graph.Relationships.Count
        );

        try
        {
            await using var session = _neo4jDriver.AsyncSession();

            // Upsert entities with embeddings
            foreach (var entity in graph.Entities)
            {
                var cypher = @"
                    MERGE (e:Entity {id: $entityId, userId: $userId})
                    SET e.name = $name,
                        e.type = $type,
                        e.canonicalName = $canonicalName,
                        e.embedding = $embedding,
                        e.isUserIdentity = $isUserIdentity,
                        e.lastUpdated = datetime()
                ";

                // Convert float[] to List<double> for Neo4j
                var embedding = entity.Embedding != null 
                    ? entity.Embedding.Select(f => (double)f).ToList() 
                    : null;

                await session.RunAsync(cypher, new
                {
                    entityId = entity.Id,
                    userId = userId,
                    name = entity.Name,
                    type = entity.Type,
                    canonicalName = entity.CanonicalName,
                    embedding = embedding,
                    isUserIdentity = entity.IsUserIdentity
                });
            }

            // Upsert relationships with proper source/target canonical names
            foreach (var rel in graph.Relationships)
            {
                var cypher = @"
                    MATCH (source:Entity {id: $sourceId, userId: $userId})
                    MATCH (target:Entity {id: $targetId, userId: $userId})
                    MERGE (source)-[r:RELATES {type: $relType}]->(target)
                    SET r.relationType = $relType,
                        r.sourceCanonical = $sourceCanonical,
                        r.targetCanonical = $targetCanonical,
                        r.confidence = $confidence,
                        r.lastUpdated = datetime()
                ";

                await session.RunAsync(cypher, new
                {
                    sourceId = rel.SourceEntityId,
                    targetId = rel.TargetEntityId,
                    userId = userId,
                    relType = rel.RelationType,
                    sourceCanonical = rel.SourceCanonicalName,
                    targetCanonical = rel.TargetCanonicalName,
                    confidence = rel.Confidence
                });
            }

            _logger.LogInformation(
                "[AsyncExtraction] ✅ Neo4j write completed | Entities: {Entities} | Relationships: {Relationships}",
                graph.Entities.Count, graph.Relationships.Count
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AsyncExtraction] ❌ Neo4j write failed - continuing with Cosmos only | Error: {Message}", ex.Message);
        }
    }

    public override void Dispose()
    {
        try
        {
            _queue.Writer.Complete();
        }
        catch (ChannelClosedException)
        {
            // Channel already closed, ignore
        }
        
        _neo4jDriver?.Dispose();
        base.Dispose();
    }
}

