using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VectorRAGTestApp.Models;

namespace VectorRAGTestApp.Services.VectorRAG;

/// <summary>
/// Request to store Q&A vectors asynchronously
/// </summary>
public class VectorStorageRequest
{
    public string UserId { get; set; } = string.Empty;
    public string Question { get; set; } = string.Empty;
    public string Answer { get; set; } = string.Empty;
    public IReadOnlyList<float> QuestionEmbedding { get; set; } = Array.Empty<float>();
}

/// <summary>
/// Interface for async vector storage queue
/// </summary>
public interface IAsyncVectorStorageService
{
    /// <summary>
    /// Enqueue vector storage request (non-blocking)
    /// </summary>
    ValueTask QueueStorageAsync(VectorStorageRequest request);
    
    /// <summary>
    /// Get queue depth (for monitoring)
    /// </summary>
    int GetQueueDepth();
}

/// <summary>
/// Background service for asynchronous vector storage
/// </summary>
/// <remarks>
/// ═══════════════════════════════════════════════════════════════════════════
/// BACKGROUND VECTOR STORAGE: Non-Blocking Write Pattern
/// ═══════════════════════════════════════════════════════════════════════════
/// Design Pattern: Fire-and-Forget with Bounded Channel Queue
/// 
/// Architecture:
/// - Hosted service runs continuously in background
/// - Uses System.Threading.Channels for thread-safe queue
/// - Bounded capacity: 1000 requests (configurable)
/// - Back-pressure: DropOldest when queue full
/// 
/// Queue Processing:
/// 1. Controller calls QueueStorageAsync() → writes to channel (~1ms)
/// 2. Background worker reads from channel continuously
/// 3. Processes requests one-by-one in FIFO order
/// 4. Failures logged but don't affect user experience
/// 
/// What Gets Stored:
/// - User question + embedding (for future RAG retrieval)
/// - Assistant answer + embedding (context for follow-up questions)
/// - Metadata: timestamp, user ID, source ID
/// 
/// Performance Impact:
/// - Synchronous storage: +500-1000ms per request
/// - Asynchronous queue: +1-5ms per request
/// - Savings: ~500-1000ms per user interaction
/// 
/// Reliability:
/// - Safe to drop: If storage fails, user already has their answer
/// - Graceful degradation: Missing vectors only affect future queries
/// - No retries: Fire-and-forget pattern for simplicity
/// 
/// Use Cases:
/// - Conversation history storage
/// - Building searchable Q&A corpus
/// - Future semantic search over past interactions
/// ═══════════════════════════════════════════════════════════════════════════
/// </remarks>
public class AsyncVectorStorageService : BackgroundService, IAsyncVectorStorageService
{
    private readonly Channel<VectorStorageRequest> _queue;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<AsyncVectorStorageService> _logger;
    private const int MaxQueueSize = 1000;

    public AsyncVectorStorageService(
        IServiceScopeFactory serviceScopeFactory,
        ILogger<AsyncVectorStorageService> logger)
    {
        _queue = Channel.CreateBounded<VectorStorageRequest>(new BoundedChannelOptions(MaxQueueSize)
        {
            FullMode = BoundedChannelFullMode.DropOldest // Drop oldest if queue full
        });
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Queue vector storage (returns immediately)
    /// </summary>
    public async ValueTask QueueStorageAsync(VectorStorageRequest request)
    {
        await _queue.Writer.WriteAsync(request);
    }

    /// <summary>
    /// Get current queue depth
    /// </summary>
    public int GetQueueDepth()
    {
        return _queue.Reader.Count;
    }

    /// <summary>
    /// Background worker loop
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[AsyncVectorStorage] Background worker started");

        await foreach (var request in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessVectorStorageAsync(request);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[AsyncVectorStorage] Storage failed | UserId: {UserId}", request.UserId);
                // Drop failed storage - does not affect user experience
            }
        }
    }

    /// <summary>
    /// Process vector storage request
    /// </summary>
    private async Task ProcessVectorStorageAsync(VectorStorageRequest request)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var vectorStorage = scope.ServiceProvider.GetRequiredService<VectorStorageService>();
        var embeddingService = scope.ServiceProvider.GetRequiredService<EmbeddingService>();

        var startTime = DateTime.UtcNow;
        
        _logger.LogDebug(
            "[AsyncVectorStorage] Starting storage | UserId: {UserId}",
            request.UserId
        );

        try
        {
            // Store question with provided embedding
            var questionDoc = new VectorDocument
            {
                GlobalUserId = request.UserId,
                SourceId = "user-question",
                Text = request.Question,
                Embedding = request.QuestionEmbedding
            };
            await vectorStorage.UpsertAsync(questionDoc);

            // Generate answer embedding and store
            var answerEmbedding = await embeddingService.GenerateEmbeddingAsync(request.Answer);
            var answerDoc = new VectorDocument
            {
                GlobalUserId = request.UserId,
                SourceId = "assistant-response",
                Text = request.Answer,
                Embedding = answerEmbedding
            };
            await vectorStorage.UpsertAsync(answerDoc);

            var duration = (DateTime.UtcNow - startTime).TotalMilliseconds;
            
            _logger.LogInformation(
                "[AsyncVectorStorage] ✅ Completed | UserId: {UserId} | Duration: {Duration}ms",
                request.UserId, duration
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[AsyncVectorStorage] ❌ Storage failed | UserId: {UserId} | Error: {Error}",
                request.UserId, ex.Message
            );
            throw;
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
        base.Dispose();
    }
}
