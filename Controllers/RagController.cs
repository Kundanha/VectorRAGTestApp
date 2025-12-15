using Microsoft.AspNetCore.Mvc;
using VectorRAGTestApp.Models;
using VectorRAGTestApp.Services;

namespace VectorRAGTestApp.Controllers;

[ApiController]
[Route("api/[controller]")]
public class RagController : ControllerBase
{
    private readonly EmbeddingService _embeddingService;
    private readonly VectorStorageService _vectorStorageService;
    private readonly GraphStorageService _graphStorageService;
    private readonly GraphExtractionService _graphExtractionService;
    private readonly ChatCompletionService _chatService;
    private readonly ConversationHistoryService _conversationHistory;
    private readonly IConfiguration _config;
    private readonly ILogger<RagController> _logger;

    public RagController(
        EmbeddingService embeddingService,
        VectorStorageService vectorStorageService,
        GraphStorageService graphStorageService,
        GraphExtractionService graphExtractionService,
        ChatCompletionService chatService,
        ConversationHistoryService conversationHistory,
        IConfiguration config,
        ILogger<RagController> logger)
    {
        _embeddingService = embeddingService;
        _vectorStorageService = vectorStorageService;
        _graphStorageService = graphStorageService;
        _graphExtractionService = graphExtractionService;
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
        try
        {
            // ⚠️ DEMO MODE: Hardcode all users to single global identity
            const string hardcodedUser = "global-demo-user";
            var globalUserId = hardcodedUser;
            
            _logger.LogWarning("⚠️ Using Hardcoded User Identity: {GlobalUserId} (Original: {OriginalUserId})", 
                globalUserId, request.UserId);

            var response = new RagQueryResponse();
            var questionEmbedding = await _embeddingService.GenerateEmbeddingAsync(request.Message);
            var embeddingArray = questionEmbedding.ToArray(); // Convert for storage methods

            if (request.Mode.Equals("Hybrid", StringComparison.OrdinalIgnoreCase))
            {
                // Hybrid RAG Mode
                var topK = int.Parse(_config["RAG:VectorTopK"] ?? "15");
                var maxDepth = int.Parse(_config["RAG:GraphMaxDepth"] ?? "2");
                var maxNodes = int.Parse(_config["RAG:GraphMaxNodes"] ?? "50");

                // Get user identity
                var userIdentity = await _graphStorageService.GetUserIdentityAsync(globalUserId);
                response.UserIdentity = userIdentity;

                // Vector search
                var vectorResults = await _vectorStorageService.SearchAsync(globalUserId, questionEmbedding, topK);
                response.RetrievedVectorDocuments = vectorResults.Select(d => new VectorDocumentDto
                {
                    Text = d.Text,
                    SourceId = d.SourceId,
                    Similarity = 0 // Similarity already used for ranking
                }).ToList();

                // Graph search
                var graphContext = await _graphStorageService.GetGraphContextAsync(
                    request.Message, embeddingArray, globalUserId, maxDepth, maxNodes, userIdentity);
                
                var graphResult = await _graphStorageService.QueryGraphAsync(
                    request.Message, embeddingArray, globalUserId, maxDepth, maxNodes);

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

                // Generate answer
                response.Answer = await _chatService.GetAnswerAsync(request.Message, context, userIdentity);
                _logger.LogInformation("[Hybrid Mode] Answer generated | Question: {Question} | Answer: {Answer} | UserIdentity: {UserIdentity}",
                    request.Message, response.Answer, userIdentity);

                // Store in vector DB
                await StoreQuestionAnswerAsync(globalUserId, request.Message, response.Answer, questionEmbedding);

                // Extract graph
                var recentContext = _conversationHistory.GetRecentContext();
                var graph = await _graphExtractionService.ExtractKnowledgeGraphAsync(
                    request.Message, response.Answer, globalUserId, recentContext, userIdentity);

                _logger.LogInformation("[Hybrid Mode] Extracted Knowledge Graph | Entities: {EntityCount} | Relationships: {RelationshipCount}",
                    graph.Entities.Count, graph.Relationships.Count);
                
                foreach (var entity in graph.Entities)
                {
                    _logger.LogInformation("  → Entity: {Name} ({Type}) | IsUserIdentity: {IsUserIdentity}",
                        entity.Name, entity.Type, entity.IsUserIdentity);
                }
                
                foreach (var rel in graph.Relationships)
                {
                    var sourceName = graph.Entities.FirstOrDefault(e => e.Id == rel.SourceEntityId)?.Name ?? "Unknown";
                    var targetName = graph.Entities.FirstOrDefault(e => e.Id == rel.TargetEntityId)?.Name ?? "Unknown";
                    _logger.LogInformation("  → Relationship: {Source} --[{Type}]--> {Target}",
                        sourceName, rel.RelationType, targetName);
                }

                _conversationHistory.AddTurn(request.Message, response.Answer);

                foreach (var entity in graph.Entities)
                {
                    await _graphStorageService.UpsertEntityAsync(entity);
                }
                foreach (var rel in graph.Relationships)
                {
                    await _graphStorageService.UpsertRelationshipAsync(rel);
                }
            }
            else if (request.Mode.Equals("Graph", StringComparison.OrdinalIgnoreCase))
            {
                // Graph RAG Mode
                var maxDepth = int.Parse(_config["RAG:GraphMaxDepth"] ?? "2");
                var maxNodes = int.Parse(_config["RAG:GraphMaxNodes"] ?? "50");

                var userIdentity = await _graphStorageService.GetUserIdentityAsync(globalUserId);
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

                var recentContext = _conversationHistory.GetRecentContext();
                var graph = await _graphExtractionService.ExtractKnowledgeGraphAsync(
                    request.Message, response.Answer, globalUserId, recentContext, userIdentity);

                _logger.LogInformation("[Graph Mode] Extracted Knowledge Graph | Entities: {EntityCount} | Relationships: {RelationshipCount}",
                    graph.Entities.Count, graph.Relationships.Count);
                
                foreach (var entity in graph.Entities)
                {
                    _logger.LogInformation("  → Entity: {Name} ({Type}) | IsUserIdentity: {IsUserIdentity}",
                        entity.Name, entity.Type, entity.IsUserIdentity);
                }
                
                foreach (var rel in graph.Relationships)
                {
                    var sourceName = graph.Entities.FirstOrDefault(e => e.Id == rel.SourceEntityId)?.Name ?? "Unknown";
                    var targetName = graph.Entities.FirstOrDefault(e => e.Id == rel.TargetEntityId)?.Name ?? "Unknown";
                    _logger.LogInformation("  → Relationship: {Source} --[{Type}]--> {Target}",
                        sourceName, rel.RelationType, targetName);
                }

                _conversationHistory.AddTurn(request.Message, response.Answer);

                foreach (var entity in graph.Entities)
                {
                    await _graphStorageService.UpsertEntityAsync(entity);
                }
                foreach (var rel in graph.Relationships)
                {
                    await _graphStorageService.UpsertRelationshipAsync(rel);
                }
            }
            else // Vector mode
            {
                // Vector RAG Mode
                var topK = int.Parse(_config["RAG:VectorTopK"] ?? "15");
                
                var vectorResults = await _vectorStorageService.SearchAsync(globalUserId, questionEmbedding, topK);
                response.RetrievedVectorDocuments = vectorResults.Select(d => new VectorDocumentDto
                {
                    Text = d.Text,
                    SourceId = d.SourceId,
                    Similarity = 0
                }).ToList();

                var context = string.Join("\n\n", vectorResults.Select((doc, idx) => $"[{idx + 1}] {doc.Text}"));
                response.Context = context;

                response.Answer = await _chatService.GetAnswerAsync(request.Message, context);
                _logger.LogInformation("[Vector Mode] Answer generated | Question: {Question} | Answer: {Answer}",
                    request.Message, response.Answer);

                await StoreQuestionAnswerAsync(globalUserId, request.Message, response.Answer, questionEmbedding);
            }

            _logger.LogInformation("RAG Query completed successfully");
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing RAG query");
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
}
