namespace VectorRAGTestApp.Models;

public class VectorDocument
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GlobalUserId { get; set; } = string.Empty;
    public string Kind { get; set; } = "message";
    public string SourceId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public IReadOnlyList<float> Embedding { get; set; } = Array.Empty<float>();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
