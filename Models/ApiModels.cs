namespace VectorRAGTestApp.Models;

/// <summary>
/// Request model for RAG query endpoint
/// </summary>
public class RagQueryRequest
{
    public string UserId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Mode { get; set; } = "Hybrid"; // Hybrid | Graph | Vector
}

/// <summary>
/// Response model for RAG query endpoint
/// </summary>
public class RagQueryResponse
{
    public string Answer { get; set; } = string.Empty;
    public string Context { get; set; } = string.Empty;
    public List<VectorDocumentDto> RetrievedVectorDocuments { get; set; } = new();
    public List<string> GraphFacts { get; set; } = new();
    public List<EntityDto> Entities { get; set; } = new();
    public List<RelationshipDto> Relationships { get; set; } = new();
    public string UserIdentity { get; set; } = "USER";
}

/// <summary>
/// DTO for vector documents in API responses
/// </summary>
public class VectorDocumentDto
{
    public string Text { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    public double Similarity { get; set; }
}

/// <summary>
/// DTO for entities in API responses
/// </summary>
public class EntityDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public bool IsUserIdentity { get; set; }
    public List<string> AlternateNames { get; set; } = new();
}

/// <summary>
/// DTO for relationships in API responses
/// </summary>
public class RelationshipDto
{
    public string Id { get; set; } = string.Empty;
    public string SourceEntityId { get; set; } = string.Empty;
    public string TargetEntityId { get; set; } = string.Empty;
    public string RelationType { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public string TargetName { get; set; } = string.Empty;
}

/// <summary>
/// Health check response
/// </summary>
public class HealthCheckResponse
{
    public bool IsHealthy { get; set; }
    public string CosmosDbStatus { get; set; } = string.Empty;
    public string OpenAIStatus { get; set; } = string.Empty;
    public List<string> Errors { get; set; } = new();
}

/// <summary>
/// Reset response
/// </summary>
public class ResetResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public int DeletedVectorDocs { get; set; }
    public int DeletedEntities { get; set; }
    public int DeletedRelationships { get; set; }
}

/// <summary>
/// Bot Framework Activity (simplified)
/// </summary>
public class Activity
{
    public string Type { get; set; } = "message";
    public string Id { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public ChannelAccount? From { get; set; }
    public ChannelAccount? Recipient { get; set; }
    public string ChannelId { get; set; } = string.Empty;
}

public class ChannelAccount
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}
