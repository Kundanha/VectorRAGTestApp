using Azure;
using Azure.AI.OpenAI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using VectorRAGTestApp.Configuration;

namespace VectorRAGTestApp.Services;

public class EmbeddingService
{
    private readonly OpenAIClient _client;
    private readonly string _deploymentName;
    private readonly IMemoryCache _cache;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);

    public EmbeddingService(IOptions<AzureOpenAIOptions> options, IMemoryCache cache)
    {
        var config = options.Value;
        
        if (string.IsNullOrWhiteSpace(config.Endpoint))
            throw new ArgumentException("AzureOpenAI:Endpoint is required", nameof(config.Endpoint));
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            throw new ArgumentException("AzureOpenAI:ApiKey is required", nameof(config.ApiKey));
        if (string.IsNullOrWhiteSpace(config.EmbeddingDeployment))
            throw new ArgumentException("AzureOpenAI:EmbeddingDeployment is required", nameof(config.EmbeddingDeployment));

        _client = new OpenAIClient(new Uri(config.Endpoint), new AzureKeyCredential(config.ApiKey));
        _deploymentName = config.EmbeddingDeployment;
        _cache = cache;
    }

    public async Task<IReadOnlyList<float>> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
    {
        // Normalize text for cache key (trim, lowercase)
        var normalizedText = text.Trim().ToLowerInvariant();
        var cacheKey = $"embedding:{normalizedText}";

        // Try to get from cache first
        if (_cache.TryGetValue<float[]>(cacheKey, out var cachedEmbedding) && cachedEmbedding != null)
        {
            Console.WriteLine($"[EmbeddingService] ✅ Cache hit for query (saved ~1.2s)");
            return cachedEmbedding;
        }

        try
        {
            var options = new EmbeddingsOptions(_deploymentName, new[] { text });
            var response = await _client.GetEmbeddingsAsync(options, cancellationToken);
            var embedding = response.Value.Data[0].Embedding.ToArray();
            
            // Normalize the embedding vector before returning
            var normalized = NormalizeVector(embedding);
            
            // Cache the result for future queries
            _cache.Set(cacheKey, normalized, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = CacheDuration,
                Size = 1 // Track cache size
            });
            
            Console.WriteLine($"[EmbeddingService] 🔄 Generated new embedding (API call)");
            return normalized;
        }
        catch (RequestFailedException ex)
        {
            Console.WriteLine($"[EmbeddingService] Azure OpenAI request failed: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Normalize a vector to unit length for cosine similarity
    /// </summary>
    public static float[] NormalizeVector(float[] vector)
    {
        if (vector == null || vector.Length == 0)
            return Array.Empty<float>();

        // Calculate magnitude
        float magnitude = 0;
        for (int i = 0; i < vector.Length; i++)
        {
            magnitude += vector[i] * vector[i];
        }
        magnitude = MathF.Sqrt(magnitude);

        // Avoid division by zero
        if (magnitude < 1e-10f)
            return vector;

        // Normalize each component
        var normalized = new float[vector.Length];
        for (int i = 0; i < vector.Length; i++)
        {
            normalized[i] = vector[i] / magnitude;
        }

        return normalized;
    }
}
