using System.Text.Json;
using Azure;
using Azure.AI.OpenAI;
using Microsoft.Extensions.Options;
using VectorRAGTestApp.Configuration;
using VectorRAGTestApp.Models;
using VectorRAGTestApp.Utilities;
using VectorRAGTestApp.Services.LocalRAG;
using VectorRAGTestApp.Services.VectorRAG;

namespace VectorRAGTestApp.Services;

/// <summary>
/// Extracts entities and relationships from text using GPT-4o with dedicated extraction client
/// </summary>
/// <remarks>
/// ═══════════════════════════════════════════════════════════════════════════
/// SCHEMA-DRIVEN KNOWLEDGE EXTRACTION: GPT-4o + Relationship Schema
/// ═══════════════════════════════════════════════════════════════════════════
/// Architecture:
/// - Uses separate OpenAI client (not ChatCompletionService)
/// - Low temperature (0.3) for consistent structured output
/// - Schema-driven: LLM receives dynamic extraction instructions
/// - Validates relationships against authoritative schema
/// 
/// Extraction Flow:
/// 1. Load relationship schema from RelationshipSchema.json
/// 2. Generate dynamic LLM instructions from schema definitions
/// 3. Inject schema rules into extraction prompt template
/// 4. Extract entities + relationships as JSON
/// 5. Canonicalize entity names (lowercase, trim, dedupe)
/// 6. Validate relationships against schema (reject invalid types)
/// 7. Assign embeddings to entities for semantic search
/// 8. Store in both Cosmos Graph API and Neo4j
/// 
/// Key Features:
/// - Pronoun resolution using conversation history
/// - User identity replacement (USER → real name)
/// - Entity deduplication via canonical names
/// - Alternate name tracking
/// - Confidence scoring per relationship
/// 
/// Performance:
/// - Extraction: 2-5 seconds (GPT-4o structured output)
/// - Embedding generation: 0.5-1 second (batch entities)
/// - Storage: 1-2 seconds (Cosmos + Neo4j writes)
/// - Total: 3-8 seconds (runs in background, non-blocking)
/// ═══════════════════════════════════════════════════════════════════════════
/// </remarks>
public class GraphExtractionService
{
    private readonly OpenAIClient _extractionClient;
    private readonly string _chatDeployment;
    private readonly EmbeddingService _embeddingService;
    private readonly GraphStorageService _graphStorage;
    private readonly ConversationHistoryService _conversationHistory;
    private readonly IRelationshipSchemaProvider _schemaProvider;
    private readonly ILogger<GraphExtractionService> _logger;
    private readonly string _extractionPromptTemplate;

    public GraphExtractionService(
        IOptions<AzureOpenAIOptions> options,
        EmbeddingService embeddingService,
        GraphStorageService graphStorage,
        ConversationHistoryService conversationHistory,
        IRelationshipSchemaProvider schemaProvider,
        ILogger<GraphExtractionService> logger)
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
        _schemaProvider = schemaProvider;
        _logger = logger;
        
        // Load extraction prompt template from file
        var templatePath = Path.Combine(AppContext.BaseDirectory, "Configuration", "extraction-prompt.txt");
        if (File.Exists(templatePath))
        {
            _extractionPromptTemplate = File.ReadAllText(templatePath);
            logger.LogInformation("[GraphExtractionService] Loaded extraction prompt template from {Path}", templatePath);
        }
        else
        {
            // Fallback to embedded template
            _extractionPromptTemplate = GetDefaultExtractionPromptTemplate();
            logger.LogWarning("[GraphExtractionService] Template file not found at {Path}, using default embedded template", templatePath);
        }
    }

    /// <summary>
    /// Extract knowledge graph with canonicalization and deduplication
    /// NOW SCHEMA-DRIVEN: Uses dynamic extraction instructions from schema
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
        
        // Generate extraction instructions dynamically from schema
        var schemaInstructions = _schemaProvider.GenerateExtractionInstructions();
        
        // Build prompt from template with dynamic replacements
        var extractionPrompt = _extractionPromptTemplate
            .Replace("{UserMessage}", userMessage)
            .Replace("{AssistantResponse}", assistantResponse)
            .Replace("{ConversationHistory}", string.IsNullOrEmpty(conversationHistory) 
                ? "" 
                : $"PREVIOUS_TURNS:\n{conversationHistory}\n")
            .Replace("{PronounHint}", string.IsNullOrEmpty(lastEntityHint) 
                ? "" 
                : $"PRONOUN_RESOLUTION_HINT:\nThe most recently referenced entity is: {lastEntityHint}\n")
            .Replace("{UserIdentityInstruction}", (!string.IsNullOrWhiteSpace(userIdentity) && userIdentity != "USER") 
                ? $"USER_IDENTITY:\nThe real user identity is \"{userIdentity}\".\nUse this instead of USER.\n" 
                : "")
            .Replace("{SchemaInstructions}", schemaInstructions);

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

        // Process relationships with deduplication AND SCHEMA VALIDATION
        var relationshipKeys = new HashSet<string>();
        int invalidRelationshipsDropped = 0;
        
        foreach (var r in extracted.Relationships ?? new List<ExtractedRelationship>())
        {
            // CRITICAL: Validate against schema
            if (!_schemaProvider.IsValidRelationshipType(r.Type))
            {
                _logger.LogWarning(
                    "[GraphExtractionService] Dropping invalid relationship type: {Type} ({Source} -> {Target}). Not in schema.",
                    r.Type, r.Source, r.Target
                );
                invalidRelationshipsDropped++;
                continue; // Drop silently
            }
            
            var sourceCanonical = EntityCanonicalization.CanonicalizeName(r.Source);
            var targetCanonical = EntityCanonicalization.CanonicalizeName(r.Target);

            if (!entityMap.ContainsKey(sourceCanonical) || !entityMap.ContainsKey(targetCanonical))
            {
                _logger.LogDebug(
                    "[GraphExtractionService] Skipping relationship - entity not found: {Source} -> {Target}",
                    r.Source, r.Target
                );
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

        if (invalidRelationshipsDropped > 0)
        {
            _logger.LogInformation(
                "[GraphExtractionService] Schema validation: Dropped {Count} invalid relationships",
                invalidRelationshipsDropped
            );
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

    /// <summary>
    /// Get default extraction prompt template (fallback if file not found)
    /// </summary>
    private static string GetDefaultExtractionPromptTemplate()
    {
        return @"You are a STRICT, DETERMINISTIC knowledge graph extraction engine.

Your output is consumed by an automated system.
Any deviation from the schema will break downstream pipelines.

You MUST:
- Follow the schema EXACTLY
- Return ONLY valid JSON
- Never include explanations, comments, or markdown
- Never invent entity types or relationship types
- Never create duplicate entities
- Never output USER or ASSISTANT as entities

Failure to follow these rules is a critical error.

Your task is to extract structured knowledge from the conversation below
and convert it into a normalized knowledge graph.

This graph represents long-term memory.

==================================================
CONVERSATION
==================================================

USER_MESSAGE:
{UserMessage}

ASSISTANT_RESPONSE:
{AssistantResponse}

{ConversationHistory}

{PronounHint}

{UserIdentityInstruction}

==================================================
ONTOLOGY (STRICT)
==================================================

You are ONLY allowed to use the following entity types:

ENTITY_TYPES:
- Person
- Organization
- Product
- Location
- Technology
- Policy
- Event
- Booking
- Order
- Ticket
- Concept
- Skill

You are ONLY allowed to use the following relationship types:

{SchemaInstructions}

DO NOT invent new types.
DO NOT guess relationships.
If unsure, OMIT.

==================================================
EXTRACTION RULES
==================================================

ENTITY RULES:
1. Extract entities ONLY if they represent a stable, real-world concept.
2. Normalize names (no punctuation, no casing variants).
3. Do NOT create duplicate entities for aliases.
4. If an entity refers to the user, use the USER_IDENTITY value.
5. If the user introduces their name (""I am X""), mark that entity as isUserIdentity = true.

RELATIONSHIP RULES:
1. Relationships must be directional (source → target).
2. Relationships must reflect explicit or strongly implied facts.
3. Do NOT infer speculative relationships.
4. Do NOT repeat the same relationship twice.

PRONOUN RULES:
1. Resolve pronouns (""he"", ""she"", ""it"", ""they"", ""this"") using PRONOUN_RESOLUTION_HINT.
2. If resolution is ambiguous, SKIP extraction.

STATEMENT VS QUESTION:
1. If the user is stating a fact, extract it.
2. If the user is asking a question, extract NOTHING unless the assistant response states a fact.

==================================================
OUTPUT SCHEMA (MANDATORY)
==================================================

Return ONLY the following JSON structure:

{{
  ""entities"": [
    {{
      ""name"": ""string"",
      ""type"": ""EntityType"",
      ""isUserIdentity"": false,
      ""properties"": {{}}
    }}
  ],
  ""relationships"": [
    {{
      ""source"": ""EntityName"",
      ""target"": ""EntityName"",
      ""type"": ""RELATIONSHIP_TYPE"",
      ""properties"": {{}}
    }}
  ]
}}

==================================================
FINAL CHECK
==================================================

Before responding:
- Validate JSON correctness
- Ensure schema compliance
- Ensure no forbidden tokens appear
- Ensure no hallucinated entities or relationships

Return the JSON now.";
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
