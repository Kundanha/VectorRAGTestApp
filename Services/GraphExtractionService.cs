using System.Text.Json;
using Azure;
using Azure.AI.OpenAI;
using Microsoft.Extensions.Options;
using VectorRAGTestApp.Configuration;
using VectorRAGTestApp.Models;
using VectorRAGTestApp.Utilities;

namespace VectorRAGTestApp.Services;

/// <summary>
/// Extracts entities and relationships from text using GPT-4o with dedicated extraction client
/// </summary>
public class GraphExtractionService
{
    private readonly OpenAIClient _extractionClient;
    private readonly string _chatDeployment;
    private readonly EmbeddingService _embeddingService;
    private readonly GraphStorageService _graphStorage;
    private readonly ConversationHistoryService _conversationHistory;

    public GraphExtractionService(
        IOptions<AzureOpenAIOptions> options,
        EmbeddingService embeddingService,
        GraphStorageService graphStorage,
        ConversationHistoryService conversationHistory)
    {
        var config = options.Value;
        
        if (string.IsNullOrWhiteSpace(config.Endpoint))
            throw new ArgumentException("AzureOpenAI:Endpoint is required");
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            throw new ArgumentException("AzureOpenAI:ApiKey is required");
        if (string.IsNullOrWhiteSpace(config.ChatDeployment))
            throw new ArgumentException("AzureOpenAI:ChatDeployment is required");

        // Dedicated client for extraction - NOT using ChatCompletionService
        _extractionClient = new OpenAIClient(new Uri(config.Endpoint), new AzureKeyCredential(config.ApiKey));
        _chatDeployment = config.ChatDeployment;
        _embeddingService = embeddingService;
        _graphStorage = graphStorage;
        _conversationHistory = conversationHistory;
    }

    /// <summary>
    /// Extract knowledge graph with canonicalization and deduplication
    /// </summary>
    public async Task<KnowledgeGraph> ExtractKnowledgeGraphAsync(
        string userMessage, 
        string assistantResponse, 
        string globalUserId, 
        string? conversationHistory = null,
        string? userIdentity = null)
    {
        // Get last mentioned entity hint for pronoun resolution
        var lastEntityHint = _conversationHistory.GetLastMentionedEntityName();
        
        var extractionPrompt = $@"You are a STRICT knowledge graph extraction engine.
Your job is to extract business-agnostic entities and relationships from conversation messages.
These will be stored in a universal memory system inside Azure Bot Service.

=== Input ===
USER: {userMessage}
ASSISTANT: {assistantResponse}

{(string.IsNullOrEmpty(conversationHistory) ? "" : $"=== Previous Turns ===\n{conversationHistory}\n")}
{(string.IsNullOrEmpty(lastEntityHint) ? "" : $"=== Pronoun Resolution Hint ===\nLast referenced entity: {lastEntityHint}\n")}
{(!string.IsNullOrWhiteSpace(userIdentity) && userIdentity != "USER" ? $"=== User Identity ===\nUse '{userIdentity}' instead of the token USER.\n" : "")}

=== Extraction Rules ===

1. Entities:
   Extract ANY meaningful noun phrase that represents a business concept:
   - orders, bookings, tickets, invoices, accounts
   - hotels, products, locations, restaurants
   - dates, time ranges, schedules, events
   - policies, statuses, categories, technologies
   - people only if explicitly named
   Do NOT create entities called 'USER' or 'ASSISTANT'.

2. Relationships:
   Extract semantic links that describe how entities relate:
   - BELONGS_TO, PART_OF, APPLIES_TO, LOCATED_IN
   - CREATED_BY, UPDATED_BY, REQUESTED_BY
   - ASSOCIATED_WITH, DEPENDS_ON, RESOLVES, UPDATES
   - OWNS, PURCHASED, BOOKED_BY, CANCELLED_BY

3. Pronouns:
   Resolve 'it', 'this', 'that', 'they' to the last referenced entity when applicable.

4. User identity:
   If the user says 'my name is X', 'I am X', or 'call me X',
   mark that entity with ""isUserIdentity"": true.

5. Output format:
   Return ONLY valid JSON. No commentary. No markdown fences.

{{
  ""entities"": [
    {{""name"": ""EntityName"", ""type"": ""Person|Organization|Product|Location|Concept|Skill|Event|Technology|Policy|Booking|Order|Ticket"", ""isUserIdentity"": false, ""properties"": {{}}}}
  ],
  ""relationships"": [
    {{""source"": ""EntityA"", ""target"": ""EntityB"", ""type"": ""RELATIONSHIP_TYPE"", ""properties"": {{}}}}
  ]
}}";

        try
        {
            // Call extraction with dedicated client
            var chatOptions = new ChatCompletionsOptions(_chatDeployment, new ChatRequestMessage[]
            {
                new ChatRequestSystemMessage("You are a precise knowledge graph extraction system. Return ONLY valid JSON."),
                new ChatRequestUserMessage(extractionPrompt)
            })
            {
                Temperature = 0.3f, // Low temperature for consistent extraction
                MaxTokens = 2000
            };

            var response = await _extractionClient.GetChatCompletionsAsync(chatOptions);
            var jsonText = response.Value.Choices[0].Message.Content.Trim();

            // Clean JSON fences
            jsonText = CleanJsonResponse(jsonText);

            // Validate and deserialize
            var extracted = JsonSerializer.Deserialize<ExtractedGraph>(jsonText, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (extracted == null || (extracted.Entities == null && extracted.Relationships == null))
            {
                Console.WriteLine("[GraphExtractionService] No valid extraction result");
                return new KnowledgeGraph();
            }

            // Process with canonicalization and deduplication
            var graph = await ProcessExtractedGraphAsync(extracted, globalUserId, userIdentity);
            
            // Update conversation history with extracted entities
            _conversationHistory.UpdateFromGraph(graph);
            
            return graph;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GraphExtractionService] Extraction failed: {ex.Message}");
            return new KnowledgeGraph();
        }
    }

    /// <summary>
    /// Process extracted graph with canonicalization and deduplication
    /// </summary>
    private async Task<KnowledgeGraph> ProcessExtractedGraphAsync(ExtractedGraph extracted, string globalUserId, string? userIdentity = null)
    {
        var graph = new KnowledgeGraph();
        var entityMap = new Dictionary<string, Entity>(); // canonical name → entity

        // Process entities with deduplication
        foreach (var e in extracted.Entities ?? new List<ExtractedEntity>())
        {
            // Filter out USER entities - replace with real identity or skip
            if (e.Name.Equals("USER", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(userIdentity) && userIdentity != "USER")
                {
                    // Replace USER with real identity
                    e.Name = userIdentity;
                }
                else
                {
                    // Skip USER entity if no real identity
                    Console.WriteLine($"[GraphExtractionService] Skipping USER entity - no real identity available");
                    continue;
                }
            }
            
            var canonicalName = EntityCanonicalization.CanonicalizeName(e.Name);
            var normalizedType = EntityCanonicalization.NormalizeEntityType(e.Type);

            // Check if entity already exists in storage
            var existingEntity = await _graphStorage.GetEntityByCanonicalNameAsync(canonicalName, globalUserId);

            Entity entity;
            if (existingEntity != null)
            {
                // Reuse existing entity
                entity = existingEntity;
                
                // Update IsUserIdentity if marked in extraction
                if (e.IsUserIdentity && !entity.IsUserIdentity)
                {
                    entity.IsUserIdentity = true;
                    entity.UpdatedAt = DateTime.UtcNow;
                    Console.WriteLine($"[GraphExtractionService] Marked {entity.Name} as user identity");
                }
                
                // Update alternate names if needed
                if (!entity.AlternateNames.Contains(e.Name) && e.Name != entity.Name)
                {
                    entity.AlternateNames.Add(e.Name);
                    entity.UpdatedAt = DateTime.UtcNow;
                }
            }
            else
            {
                // Create new entity with embedding
                var embedding = await _embeddingService.GenerateEmbeddingAsync(e.Name);
                
                entity = new Entity
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = e.Name,
                    CanonicalName = canonicalName,
                    Type = normalizedType,
                    AlternateNames = new List<string>(),
                    IsUserIdentity = e.IsUserIdentity, // Copy IsUserIdentity flag
                    Properties = e.Properties ?? new Dictionary<string, object>(),
                    GlobalUserId = globalUserId,
                    Embedding = embedding.ToArray(),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                
                if (e.IsUserIdentity)
                {
                    Console.WriteLine($"[GraphExtractionService] Created user identity entity: {e.Name}");
                }
            }

            entityMap[canonicalName] = entity;
            graph.Entities.Add(entity);
        }

        // Process relationships with deduplication
        var relationshipKeys = new HashSet<string>();
        
        foreach (var r in extracted.Relationships ?? new List<ExtractedRelationship>())
        {
            var sourceCanonical = EntityCanonicalization.CanonicalizeName(r.Source);
            var targetCanonical = EntityCanonicalization.CanonicalizeName(r.Target);

            if (!entityMap.ContainsKey(sourceCanonical) || !entityMap.ContainsKey(targetCanonical))
            {
                Console.WriteLine($"[GraphExtractionService] Skipping relationship - entity not found: {r.Source} -> {r.Target}");
                continue;
            }

            var sourceEntity = entityMap[sourceCanonical];
            var targetEntity = entityMap[targetCanonical];

            // Create relationship with canonical names for deduplication
            var relationship = new Relationship
            {
                Id = Guid.NewGuid().ToString(),
                SourceEntityId = sourceEntity.Id,
                TargetEntityId = targetEntity.Id,
                SourceCanonicalName = sourceCanonical,
                TargetCanonicalName = targetCanonical,
                RelationType = r.Type.ToUpperInvariant(),
                Properties = r.Properties ?? new Dictionary<string, object>(),
                Confidence = 1.0,
                GlobalUserId = globalUserId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            // Check for duplicates using deduplication key
            var dedupKey = relationship.GetDeduplicationKey();
            if (!relationshipKeys.Contains(dedupKey))
            {
                // Check if relationship already exists in storage
                var existingRel = await _graphStorage.GetRelationshipByKeyAsync(dedupKey, globalUserId);
                if (existingRel == null)
                {
                    relationshipKeys.Add(dedupKey);
                    graph.Relationships.Add(relationship);
                }
            }
        }

        return graph;
    }

    /// <summary>
    /// Clean JSON response by removing markdown fences
    /// </summary>
    private string CleanJsonResponse(string jsonText)
    {
        jsonText = jsonText.Trim();
        
        // Remove ```json fence
        if (jsonText.StartsWith("```json"))
        {
            jsonText = jsonText.Substring(7);
        }
        // Remove ``` fence
        else if (jsonText.StartsWith("```"))
        {
            jsonText = jsonText.Substring(3);
        }
        
        // Remove trailing fence
        if (jsonText.EndsWith("```"))
        {
            jsonText = jsonText.Substring(0, jsonText.Length - 3);
        }
        
        return jsonText.Trim();
    }

    // Internal DTOs for JSON deserialization
    private class ExtractedGraph
    {
        public List<ExtractedEntity>? Entities { get; set; }
        public List<ExtractedRelationship>? Relationships { get; set; }
    }

    private class ExtractedEntity
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public bool IsUserIdentity { get; set; } = false; // Marks if this is the user's own identity
        public Dictionary<string, object>? Properties { get; set; }
    }

    private class ExtractedRelationship
    {
        public string Source { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public Dictionary<string, object>? Properties { get; set; }
    }
}
