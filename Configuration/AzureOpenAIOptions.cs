namespace VectorRAGTestApp.Configuration;

public class AzureOpenAIOptions
{
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string EmbeddingDeployment { get; set; } = string.Empty;
    public string ChatDeployment { get; set; } = string.Empty;
    public string ApiVersion { get; set; } = string.Empty;
}
