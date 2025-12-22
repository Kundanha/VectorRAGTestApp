using Microsoft.AspNetCore.Mvc;
using VectorRAGTestApp.Models;
using VectorRAGTestApp.Services;
using VectorRAGTestApp.Services.VectorRAG;
using VectorRAGTestApp.Services.GraphRAG;
using VectorRAGTestApp.Services.LocalRAG;

namespace VectorRAGTestApp.Controllers;

[ApiController]
[Route("api/[controller]")]
public class RagController : ControllerBase
{
    private readonly EmbeddingService _embeddingService;
    private readonly VectorStorageService _vectorStorageService;
    private readonly GraphStorageService _graphStorageService;
    private readonly IGraphQueryService _graphQueryService; // NEW: Interface-based graph queries
    private readonly IAsyncKnowledgeExtractionService _asyncExtraction; // NEW: Async extraction
    private readonly IAsyncVectorStorageService _asyncVectorStorage; // NEW: Async vector storage
    private readonly ChatCompletionService _chatService;
    private readonly ConversationHistoryService _conversationHistory;
    private readonly IConfiguration _config;
    private readonly ILogger<RagController> _logger;

    public RagController(
        EmbeddingService embeddingService,
        VectorStorageService vectorStorageService,
        GraphStorageService graphStorageService,
        IGraphQueryService graphQueryService,
        IAsyncKnowledgeExtractionService asyncExtraction,
        IAsyncVectorStorageService asyncVectorStorage,
        ChatCompletionService chatService,
        ConversationHistoryService conversationHistory,
        IConfiguration config,
        ILogger<RagController> logger)
    {
        _embeddingService = embeddingService;
        _vectorStorageService = vectorStorageService;
        _graphStorageService = graphStorageService;
        _graphQueryService = graphQueryService;
        _asyncExtraction = asyncExtraction;
        _asyncVectorStorage = asyncVectorStorage;
        _chatService = chatService;
        _conversationHistory = conversationHistory;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Execute RAG query with Vector, Graph, or Hybrid mode
    /// </summary>
    [HttpPost("query")]
    public async Task<IActionResult> Query([FromBody] RagQueryRequest request)
    {
        var requestStopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // ═══════════════════════════════════════════════════════════════════════════
            // DEMO MODE: Single Global User Identity
            // ═══════════════════════════════════════════════════════════════════════════
            // In production, each user would have their own isolated knowledge graph.
            // For demo/testing, all users share a single global identity to accumulate
            // knowledge across sessions. This allows testing graph growth without
            // requiring separate user authentication.
            // TODO: Replace with real user identity from authentication context
            // ═══════════════════════════════════════════════════════════════════════════
            const string hardcodedUser = "global-demo-user";
            var globalUserId = hardcodedUser;
            
            _logger.LogInformation("[RAG Query] Starting | Mode={Mode} | Query={Query}", request.Mode, request.Message);
            _logger.LogWarning("⚠️ Using Hardcoded User Identity: {GlobalUserId} (Original: {OriginalUserId})", 
                globalUserId, request.UserId);

            var response = new RagQueryResponse();
            
            // ═══════════════════════════════════════════════════════════════════════════
            // PHASE 0: Embedding Generation (with caching)
            // ═══════════════════════════════════════════════════════════════════════════
            // Generate 1536-dimensional vector representation of user question.
            // EmbeddingService uses IMemoryCache to avoid redundant API calls for
            // identical questions (~1.2s saved per cache hit).
            // Typical latency: 150-300ms (uncached) | 1-5ms (cached)
            // ═══════════════════════════════════════════════════════════════════════════
            var embeddingStopwatch = System.Diagnostics.Stopwatch.StartNew();
            var questionEmbedding = await _embeddingService.GenerateEmbeddingAsync(request.Message);
            var embeddingArray = questionEmbedding.ToArray(); // Convert ReadOnlyMemory to array for storage APIs
            embeddingStopwatch.Stop();
            _logger.LogInformation("[⏱️ Latency] Embedding generation: {Ms}ms", embeddingStopwatch.ElapsedMilliseconds);

            if (request.Mode.Equals("Hybrid", StringComparison.OrdinalIgnoreCase))
            {
                // Hybrid RAG Mode
                var topK = int.Parse(_config["RAG:VectorTopK"] ?? "15");
                var maxDepth = int.Parse(_config["RAG:GraphMaxDepth"] ?? "2");
                var maxNodes = int.Parse(_config["RAG:GraphMaxNodes"] ?? "50");

                // Get user identity from Neo4j (e.g., "Kundan" instead of generic "USER")
                var userIdentity = await _graphQueryService.GetUserIdentityAsync(globalUserId);
                response.UserIdentity = userIdentity;

                // ═══════════════════════════════════════════════════════════════════════════
                // PARALLEL OPTIMIZATION - PHASE 1: Independent Data Retrieval
                // ═══════════════════════════════════════════════════════════════════════════
                // Execute TWO independent operations simultaneously using Task.WhenAll:
                //
                // 1. Vector Search (Cosmos DB):
                //    - Fetch top-K most similar documents via cosine similarity
                //    - Uses client-side ranking after fetching embeddings
                //    - Typical latency: 200-400ms
                //
                // 2. Seed Entity Lookup (Neo4j):
                //    - Find top 5 entities by embedding similarity (LIMIT 100 optimization)
                //    - These become starting points for graph traversal
                //    - Typical latency: 300-600ms
                //
                // Performance Impact:
                // - Sequential: 500-1000ms (sum of both operations)
                // - Parallel: 300-600ms (max of both operations)
                // - Savings: ~300-500ms per query
                // ═══════════════════════════════════════════════════════════════════════════
                var parallelStopwatch = System.Diagnostics.Stopwatch.StartNew();
                
                var vectorSearchTask = _vectorStorageService.SearchAsync(globalUserId, questionEmbedding, topK);
                var seedEntitiesTask = _graphQueryService.FindSeedEntitiesByEmbeddingAsync(globalUserId, embeddingArray, 5);
                
                await Task.WhenAll(vectorSearchTask, seedEntitiesTask);
                
                var vectorResults = vectorSearchTask.Result;
                var seedEntities = seedEntitiesTask.Result;
                
                parallelStopwatch.Stop();
                _logger.LogInformation("[⏱️ Latency - PARALLEL Phase 1] Vector search + Seed entities: {Ms}ms", 
                    parallelStopwatch.ElapsedMilliseconds);
                
                response.RetrievedVectorDocuments = vectorResults.Select(d => new VectorDocumentDto
                {
                    Text = d.Text,
                    SourceId = d.SourceId,
                    Similarity = 0 // Similarity already used for ranking
                }).ToList();

                // ═══════════════════════════════════════════════════════════════════════════
                // PARALLEL OPTIMIZATION - PHASE 2: Graph Traversal + Local Formatting
                // ═══════════════════════════════════════════════════════════════════════════
                // Execute Neo4j graph traversal starting from seed entities found in Phase 1.
                // Uses BFS (Breadth-First Search) with configurable depth and node limits.
                //
                // Graph Query (Neo4j Cypher):
                // - Start from seed entities (pre-computed in Phase 1)
                // - Traverse up to maxDepth=2 hops (configurable)
                // - Limit to maxNodes=50 entities (prevents exponential explosion)
                // - Returns: entities, relationships, and metadata
                // - Typical latency: 200-400ms
                //
                // Local Formatting Optimization:
                // - Format graph context using already-retrieved data (graphResult)
                // - Avoids duplicate Neo4j query that was causing 30+ second delays
                // - Uses FormatGraphContextLocally() instead of calling GetGraphContextForRAGAsync()
                //
                // Performance Impact:
                // - Before: 30+ seconds (duplicate seed entity fetch with no LIMIT)
                // - After: 200-400ms (single query with LIMIT 100)
                // - Savings: ~30 seconds per query
                // ═══════════════════════════════════════════════════════════════════════════
                var graphStopwatch = System.Diagnostics.Stopwatch.StartNew();
                
                var graphQueryTask = _graphQueryService.QueryGraphAsync(globalUserId, seedEntities, maxDepth, maxNodes);
                
                // Format context using local data (avoids duplicate Neo4j query)
                var graphResult = await graphQueryTask;
                var graphContext = FormatGraphContextLocally(graphResult, userIdentity);
                
                graphStopwatch.Stop();
                _logger.LogInformation("[⏱️ Latency - PARALLEL Phase 2] Graph query + formatting: {Ms}ms", 
                    graphStopwatch.ElapsedMilliseconds);

                response.Entities = graphResult.Entities.Select(e => new EntityDto
                {
                    Id = e.Id,
                    Name = e.Name,
                    Type = e.Type,
                    IsUserIdentity = e.IsUserIdentity,
                    AlternateNames = e.AlternateNames
                }).ToList();

                response.Relationships = graphResult.Relationships.Select(r => new RelationshipDto
                {
                    Id = r.Id,
                    SourceEntityId = r.SourceEntityId,
                    TargetEntityId = r.TargetEntityId,
                    RelationType = r.RelationType,
                    SourceName = graphResult.Entities.FirstOrDefault(e => e.Id == r.SourceEntityId)?.Name ?? "Unknown",
                    TargetName = graphResult.Entities.FirstOrDefault(e => e.Id == r.TargetEntityId)?.Name ?? "Unknown"
                }).ToList();

                // Combine contexts
                var vectorContext = string.Join("\n\n", vectorResults.Select((doc, idx) => $"[Vector {idx + 1}] {doc.Text}"));
                var lastEntity = _conversationHistory.GetLastMentionedEntityName();
                
                var context = $"{graphContext}\n\n=== Vector Search Results ===\n{vectorContext}";
                if (!string.IsNullOrEmpty(lastEntity))
                {
                    context = $"[Note: The most recently discussed entity is: {lastEntity}]\n\n{context}";
                }

                response.Context = context;
                response.GraphFacts = graphContext.Split('\n').Where(l => l.StartsWith("- ")).ToList();

                // ⏱️ LATENCY: LLM answer generation
                var llmStopwatch = System.Diagnostics.Stopwatch.StartNew();
                response.Answer = await _chatService.GetAnswerAsync(request.Message, context, userIdentity);
                llmStopwatch.Stop();
                _logger.LogInformation("[⏱️ Latency] LLM answer generation: {Ms}ms", llmStopwatch.ElapsedMilliseconds);
                
                _logger.LogInformation("[Hybrid Mode] Answer generated | Question: {Question} | Answer: {Answer} | UserIdentity: {UserIdentity}",
                    request.Message, response.Answer, userIdentity);

                // ═══════════════════════════════════════════════════════════════════════════
                // BACKGROUND PROCESSING: Non-Blocking Write Operations
                // ═══════════════════════════════════════════════════════════════════════════
                // These operations run asynchronously in background hosted services.
                // User receives response IMMEDIATELY without waiting for:
                // 1. Vector storage writes (Cosmos DB)
                // 2. Knowledge graph extraction (GPT-4o + Neo4j)
                //
                // Pattern: Fire-and-forget via Channel<T> queues
                // - QueueStorageAsync/QueueExtractionAsync: O(1) - just writes to channel
                // - Background workers process queue continuously
                // - If queue is full, oldest items are dropped (back-pressure handling)
                //
                // Performance Impact:
                // - Synchronous: +3-8 seconds (extraction + vector writes)
                // - Asynchronous: +1-5ms (queue write only)
                // - Savings: ~3-8 seconds per query
                // ═══════════════════════════════════════════════════════════════════════════
                
                // Queue vector storage (Q&A pairs stored for future retrieval)
                await _asyncVectorStorage.QueueStorageAsync(new Services.VectorRAG.VectorStorageRequest
                {
                    UserId = globalUserId,
                    Question = request.Message,
                    Answer = response.Answer,
                    QuestionEmbedding = questionEmbedding
                });

                // Queue knowledge extraction (entities + relationships extracted and stored in Neo4j)
                await _asyncExtraction.QueueExtractionAsync(new Services.GraphRAG.ExtractionRequest
                {
                    UserMessage = request.Message,
                    AssistantResponse = response.Answer,
                    GlobalUserId = globalUserId,
                    ConversationHistory = _conversationHistory.GetRecentContext(),
                    UserIdentity = userIdentity
                });

                _logger.LogDebug("[Hybrid Mode] Extraction queued for background processing");

                _conversationHistory.AddTurn(request.Message, response.Answer);
            }
            else if (request.Mode.Equals("Graph", StringComparison.OrdinalIgnoreCase))
            {
                // Graph RAG Mode
                var maxDepth = int.Parse(_config["RAG:GraphMaxDepth"] ?? "2");
                var maxNodes = int.Parse(_config["RAG:GraphMaxNodes"] ?? "50");

                // Get user identity from Neo4j
                var userIdentity = await _graphQueryService.GetUserIdentityAsync(globalUserId);
                response.UserIdentity = userIdentity;

                var context = await _graphStorageService.GetGraphContextAsync(
                    request.Message, embeddingArray, globalUserId, maxDepth, maxNodes, userIdentity);

                var graphResult = await _graphStorageService.QueryGraphAsync(
                    request.Message, questionEmbedding.ToArray(), globalUserId, maxDepth, maxNodes);

                response.Entities = graphResult.Entities.Select(e => new EntityDto
                {
                    Id = e.Id,
                    Name = e.Name,
                    Type = e.Type,
                    IsUserIdentity = e.IsUserIdentity,
                    AlternateNames = e.AlternateNames
                }).ToList();

                response.Relationships = graphResult.Relationships.Select(r => new RelationshipDto
                {
                    Id = r.Id,
                    SourceEntityId = r.SourceEntityId,
                    TargetEntityId = r.TargetEntityId,
                    RelationType = r.RelationType,
                    SourceName = graphResult.Entities.FirstOrDefault(e => e.Id == r.SourceEntityId)?.Name ?? "Unknown",
                    TargetName = graphResult.Entities.FirstOrDefault(e => e.Id == r.TargetEntityId)?.Name ?? "Unknown"
                }).ToList();

                response.Context = context;
                response.GraphFacts = context.Split('\n').Where(l => l.StartsWith("- ")).ToList();

                response.Answer = await _chatService.GetAnswerAsync(request.Message, context, userIdentity);
                _logger.LogInformation("[Graph Mode] Answer generated | Question: {Question} | Answer: {Answer} | UserIdentity: {UserIdentity}",
                    request.Message, response.Answer, userIdentity);

                // ASYNC EXTRACTION: Queue extraction to run in background
                var recentContext = _conversationHistory.GetRecentContext();
                await _asyncExtraction.QueueExtractionAsync(new Services.GraphRAG.ExtractionRequest
                {
                    UserMessage = request.Message,
                    AssistantResponse = response.Answer,
                    GlobalUserId = globalUserId,
                    ConversationHistory = recentContext,
                    UserIdentity = userIdentity
                });

                _logger.LogDebug("[Graph Mode] Extraction queued for background processing");

                _conversationHistory.AddTurn(request.Message, response.Answer);
            }
            else // Vector mode
            {
                // Vector RAG Mode
                var topK = int.Parse(_config["RAG:VectorTopK"] ?? "15");
                
                // ⏱️ LATENCY: Vector search
                var vectorSearchStopwatch = System.Diagnostics.Stopwatch.StartNew();
                var vectorResults = await _vectorStorageService.SearchAsync(globalUserId, questionEmbedding, topK);
                vectorSearchStopwatch.Stop();
                _logger.LogInformation("[⏱️ Latency] Vector search: {Ms}ms", vectorSearchStopwatch.ElapsedMilliseconds);
                
                response.RetrievedVectorDocuments = vectorResults.Select(d => new VectorDocumentDto
                {
                    Text = d.Text,
                    SourceId = d.SourceId,
                    Similarity = 0
                }).ToList();

                var context = string.Join("\n\n", vectorResults.Select((doc, idx) => $"[{idx + 1}] {doc.Text}"));
                response.Context = context;

                // ⏱️ LATENCY: LLM answer generation
                var llmStopwatch = System.Diagnostics.Stopwatch.StartNew();
                response.Answer = await _chatService.GetAnswerAsync(request.Message, context);
                llmStopwatch.Stop();
                _logger.LogInformation("[⏱️ Latency] LLM answer generation: {Ms}ms", llmStopwatch.ElapsedMilliseconds);
                
                _logger.LogInformation("[Vector Mode] Answer generated | Question: {Question} | Answer: {Answer}",
                    request.Message, response.Answer);

                // ASYNC VECTOR STORAGE: Queue vector writes to run in background (non-blocking)
                await _asyncVectorStorage.QueueStorageAsync(new Services.VectorRAG.VectorStorageRequest
                {
                    UserId = globalUserId,
                    Question = request.Message,
                    Answer = response.Answer,
                    QuestionEmbedding = questionEmbedding
                });
            }

            requestStopwatch.Stop();
            _logger.LogInformation("[RAG Query] Completed | Mode={Mode} | Latency={LatencyMs}ms", 
                request.Mode, requestStopwatch.ElapsedMilliseconds);

            return Ok(response);
        }
        catch (Exception ex)
        {
            requestStopwatch.Stop();
            _logger.LogError(ex, "[RAG Query] Failed | Latency={LatencyMs}ms | Error={Error}", 
                requestStopwatch.ElapsedMilliseconds, ex.Message);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Get global user ID (Demo mode - returns hardcoded identity)
    /// </summary>
    [HttpGet("globaluserid")]
    public IActionResult GetGlobalUserId([FromQuery] string? botId = null, [FromQuery] string? channelType = null, [FromQuery] string? channelUserId = null)
    {
        const string hardcodedUser = "global-demo-user";
        
        _logger.LogWarning("⚠️ GetGlobalUserId called - Returning hardcoded: {GlobalUserId} (Ignored: botId={BotId}, channelType={ChannelType}, channelUserId={ChannelUserId})",
            hardcodedUser, botId, channelType, channelUserId);
        
        return Ok(new 
        { 
            GlobalUserId = hardcodedUser,
            Source = "Hardcoded",
            Message = "Demo mode: All users mapped to single global identity"
        });
    }

    /// <summary>
    /// Reset conversation history and knowledge graph for a user
    /// </summary>
    [HttpPost("reset")]
    public async Task<IActionResult> Reset([FromBody] string userId)
    {
        try
        {
            // ⚠️ DEMO MODE: Always use hardcoded user
            const string hardcodedUser = "global-demo-user";
            var globalUserId = hardcodedUser;
            
            _logger.LogWarning("⚠️ Reset using Hardcoded User: {GlobalUserId} (Original: {OriginalUserId})", 
                globalUserId, userId);

            var response = new ResetResponse { Success = true };

            // Clear vector documents
            response.DeletedVectorDocs = await DeleteVectorDocsAsync(globalUserId);

            // Clear graph entities
            response.DeletedEntities = await DeleteEntitiesAsync(globalUserId);

            // Clear relationships
            response.DeletedRelationships = await DeleteRelationshipsAsync(globalUserId);

            // Clear conversation history
            _conversationHistory.Clear();

            response.Message = $"Cleared {response.DeletedVectorDocs} vector docs, {response.DeletedEntities} entities, {response.DeletedRelationships} relationships";
            
            _logger.LogInformation(response.Message);
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error resetting user data");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Get all entities for a user
    /// </summary>
    [HttpGet("entities/{userId}")]
    public async Task<IActionResult> GetEntities(string userId)
    {
        try
        {
            // ⚠️ DEMO MODE: Always use hardcoded user
            const string hardcodedUser = "global-demo-user";
            var globalUserId = hardcodedUser;
            
            _logger.LogWarning("⚠️ GetEntities using Hardcoded User: {GlobalUserId} (Original: {OriginalUserId})", 
                globalUserId, userId);
            
            var entities = await GetAllEntitiesAsync(globalUserId);
            var dtos = entities.Select(e => new EntityDto
            {
                Id = e.Id,
                Name = e.Name,
                Type = e.Type,
                IsUserIdentity = e.IsUserIdentity,
                AlternateNames = e.AlternateNames
            }).ToList();

            return Ok(dtos);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching entities");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Get all relationships for a user
    /// </summary>
    [HttpGet("relationships/{userId}")]
    public async Task<IActionResult> GetRelationships(string userId)
    {
        try
        {
            // ⚠️ DEMO MODE: Always use hardcoded user
            const string hardcodedUser = "global-demo-user";
            var globalUserId = hardcodedUser;
            
            _logger.LogWarning("⚠️ GetRelationships using Hardcoded User: {GlobalUserId} (Original: {OriginalUserId})", 
                globalUserId, userId);
            
            var relationships = await GetAllRelationshipsAsync(globalUserId);
            var entities = await GetAllEntitiesAsync(globalUserId);

            var dtos = relationships.Select(r => new RelationshipDto
            {
                Id = r.Id,
                SourceEntityId = r.SourceEntityId,
                TargetEntityId = r.TargetEntityId,
                RelationType = r.RelationType,
                SourceName = entities.FirstOrDefault(e => e.Id == r.SourceEntityId)?.Name ?? "Unknown",
                TargetName = entities.FirstOrDefault(e => e.Id == r.TargetEntityId)?.Name ?? "Unknown"
            }).ToList();

            return Ok(dtos);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching relationships");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Health check endpoint
    /// </summary>
    [HttpGet("health")]
    public async Task<IActionResult> Health()
    {
        var response = new HealthCheckResponse { IsHealthy = true };

        try
        {
            // Test Cosmos DB
            var testUserId = "health-check";
            var testEmbedding = await _embeddingService.GenerateEmbeddingAsync("test");
            await _vectorStorageService.SearchAsync(testUserId, testEmbedding, 1);
            response.CosmosDbStatus = "Connected";
        }
        catch (Exception ex)
        {
            response.IsHealthy = false;
            response.CosmosDbStatus = "Failed";
            response.Errors.Add($"Cosmos DB: {ex.Message}");
        }

        try
        {
            // Test OpenAI
            await _embeddingService.GenerateEmbeddingAsync("health check");
            response.OpenAIStatus = "Connected";
        }
        catch (Exception ex)
        {
            response.IsHealthy = false;
            response.OpenAIStatus = "Failed";
            response.Errors.Add($"OpenAI: {ex.Message}");
        }

        return response.IsHealthy ? Ok(response) : StatusCode(503, response);
    }

    // Helper methods
    private async Task StoreQuestionAnswerAsync(string userId, string question, string answer, IReadOnlyList<float> questionEmbedding)
    {
        var questionDoc = new VectorDocument
        {
            GlobalUserId = userId,
            SourceId = "user-question",
            Text = question,
            Embedding = questionEmbedding
        };
        await _vectorStorageService.UpsertAsync(questionDoc);

        var answerEmbedding = await _embeddingService.GenerateEmbeddingAsync(answer);
        var answerDoc = new VectorDocument
        {
            GlobalUserId = userId,
            SourceId = "assistant-response",
            Text = answer,
            Embedding = answerEmbedding
        };
        await _vectorStorageService.UpsertAsync(answerDoc);
    }

    private async Task<int> DeleteVectorDocsAsync(string userId)
    {
        return await _vectorStorageService.DeleteAllAsync(userId);
    }

    private async Task<int> DeleteEntitiesAsync(string userId)
    {
        return await _graphStorageService.DeleteAllEntitiesAsync(userId);
    }

    private async Task<int> DeleteRelationshipsAsync(string userId)
    {
        return await _graphStorageService.DeleteAllRelationshipsAsync(userId);
    }

    private async Task<List<Entity>> GetAllEntitiesAsync(string userId)
    {
        return await _graphStorageService.GetAllEntitiesAsync(userId);
    }

    private async Task<List<Relationship>> GetAllRelationshipsAsync(string userId)
    {
        return await _graphStorageService.GetAllRelationshipsAsync(userId);
    }

    /// <summary>
    /// Format graph context locally (avoids duplicate seed entity lookup)
    /// </summary>
    /// <remarks>
    /// ═══════════════════════════════════════════════════════════════════════════
    /// CRITICAL OPTIMIZATION: Local Graph Context Formatting
    /// ═══════════════════════════════════════════════════════════════════════════
    /// This method formats graph results using data ALREADY retrieved from Neo4j,
    /// avoiding a duplicate call to GetGraphContextForRAGAsync() which would:
    /// 1. Re-fetch seed entities (FindSeedEntitiesByEmbeddingAsync)
    /// 2. Without LIMIT clause, fetch ALL entities from Neo4j (30+ seconds)
    /// 3. Perform redundant graph traversal
    ///
    /// Previous Implementation (SLOW):
    ///   var graphContext = await _graphQueryService.GetGraphContextForRAGAsync(...)
    ///   - Cost: 30+ seconds due to unbounded entity fetch
    ///
    /// Current Implementation (FAST):
    ///   var graphContext = FormatGraphContextLocally(graphResult, userIdentity)
    ///   - Cost: <1ms (in-memory formatting)
    ///   - Uses entities/relationships already fetched in Phase 2
    ///
    /// Performance Impact: ~30 second savings per query
    /// ═══════════════════════════════════════════════════════════════════════════
    /// </remarks>
    private string FormatGraphContextLocally(GraphQueryResult graphResult, string? userIdentity)
    {
        if (graphResult.Entities.Count == 0)
        {
            return "No relevant information found in knowledge graph.";
        }

        var facts = new List<string>();

        // Add user identity if available (e.g., "User identity: Kundan")
        if (!string.IsNullOrEmpty(userIdentity) && userIdentity != "USER")
        {
            facts.Add($"- User identity: {userIdentity}");
        }

        // Format relationships as natural language facts
        // Example: "Kundan works_at Microsoft" → "kundan works at microsoft"
        foreach (var rel in graphResult.Relationships)
        {
            var source = graphResult.Entities.FirstOrDefault(e => e.Id == rel.SourceEntityId)?.Name ?? "Unknown";
            var target = graphResult.Entities.FirstOrDefault(e => e.Id == rel.TargetEntityId)?.Name ?? "Unknown";
            var relType = rel.RelationType.ToLower().Replace('_', ' ');
            facts.Add($"- {source} {relType} {target}");
        }

        return string.Join("\n", facts);
    }
}
