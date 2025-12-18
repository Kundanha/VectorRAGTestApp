using VectorRAGTestApp.Models;
using VectorRAGTestApp.Utilities;

namespace VectorRAGTestApp.Services.VectorRAG;

/// <summary>
/// Maintains conversation history and tracks last mentioned entity for pronoun resolution
/// </summary>
public class ConversationHistoryService
{
    private readonly Queue<ConversationTurn> _history = new();
    private readonly int _maxTurns;
    private TrackedEntity? _lastMentionedEntity;

    public ConversationHistoryService(int maxTurns = 5)
    {
        _maxTurns = maxTurns;
    }

    public void AddTurn(string userMessage, string assistantResponse)
    {
        _history.Enqueue(new ConversationTurn 
        { 
            UserMessage = userMessage, 
            AssistantResponse = assistantResponse,
            Timestamp = DateTime.UtcNow
        });

        // Keep only recent N turns
        while (_history.Count > _maxTurns)
        {
            _history.Dequeue();
        }
    }

    public string GetRecentContext()
    {
        if (_history.Count == 0)
            return string.Empty;

        return string.Join("\n", _history.Select(t => 
            $"USER: {t.UserMessage}\nASSISTANT: {t.AssistantResponse}"));
    }

    /// <summary>
    /// Get last mentioned entity name for pronoun resolution
    /// </summary>
    public string GetLastMentionedEntityName()
    {
        return _lastMentionedEntity?.Name ?? string.Empty;
    }

    /// <summary>
    /// Update tracked entity from extracted knowledge graph (replaces regex approach)
    /// </summary>
    public void UpdateFromGraph(KnowledgeGraph graph)
    {
        if (graph.Entities == null || graph.Entities.Count == 0)
            return;

        // Prioritize entities marked as user identity
        var userEntity = graph.Entities
            .Where(e => e.IsUserIdentity)
            .OrderByDescending(e => e.CreatedAt)
            .FirstOrDefault();

        if (userEntity != null)
        {
            _lastMentionedEntity = new TrackedEntity
            {
                Name = userEntity.Name,
                CanonicalName = userEntity.CanonicalName,
                Type = userEntity.Type,
                Id = userEntity.Id
            };
        }
        else
        {
            // Fallback to most recently created entity, regardless of type
            var anyEntity = graph.Entities.OrderByDescending(e => e.CreatedAt).FirstOrDefault();
            if (anyEntity != null)
            {
            _lastMentionedEntity = new TrackedEntity
            {
                Name = anyEntity.Name,
                CanonicalName = anyEntity.CanonicalName,
                Type = anyEntity.Type,
                Id = anyEntity.Id
            };
            }
        }
    }

    public void Clear()
    {
        _history.Clear();
        _lastMentionedEntity = null;
    }

    private class ConversationTurn
    {
        public string UserMessage { get; set; } = string.Empty;
        public string AssistantResponse { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
    }

    private class TrackedEntity
    {
        public string Name { get; set; } = string.Empty;
        public string CanonicalName { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
    }
}
