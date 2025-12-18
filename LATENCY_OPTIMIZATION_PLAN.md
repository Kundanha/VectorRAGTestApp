# Latency Optimization Plan

## Current Performance Baseline

### Query Latency Breakdown (Typical)
- **Embedding Generation**: 480-1089ms (15-35% of total)
- **Vector Search**: 391-987ms (12-32% of total)
- **Graph Query**: 168-354ms (5-11% of total)
- **LLM Generation**: 1250-4241ms (38-63% of total)
- **Total Query**: 2674-6934ms

### Background Processing
- **Extraction**: 6184-11321ms per conversation
- **Vector Storage**: 888-2061ms
- **Neo4j Write**: Included in extraction

---

## Priority 1: LLM Optimization (38-63% of latency)

### 1.1 Stream Response Instead of Waiting
**Impact**: Reduce perceived latency from 4000ms to ~500ms
```csharp
// Current: Wait for full response
var answer = await chatCompletion.GetCompletionAsync(...);

// Proposed: Stream tokens
await foreach (var token in chatCompletion.GetStreamingCompletionAsync(...))
{
    yield return token;
}
```

**Files to modify**:
- `Services/ChatCompletionService.cs` - Add streaming method
- `Controllers/RagController.cs` - Return IAsyncEnumerable<string>

### 1.2 Use Lower Max Tokens for Simple Queries
**Impact**: Save 500-1000ms on simple queries
```csharp
var maxTokens = query.Length < 50 ? 150 : 500; // Adaptive token limit
```

### 1.3 Implement Response Caching
**Impact**: 0ms for repeated similar questions
```csharp
private readonly MemoryCache _responseCache;
var cacheKey = $"{query}:{contextHash}";
```

---

## Priority 2: Embedding Optimization (15-35% of latency)

### 2.1 Batch Embeddings in Background Processing
**Impact**: Reduce 5 sequential calls (5000ms) to 1 batch call (1200ms)
```csharp
// Current: Sequential embedding generation
foreach (var entity in entities) {
    entity.Embedding = await GenerateEmbeddingAsync(entity.Name);
}

// Proposed: Batch embedding
var texts = entities.Select(e => e.Name).ToList();
var embeddings = await GenerateBatchEmbeddingsAsync(texts);
```

**Files to modify**:
- `Services/EmbeddingService.cs` - Add batch method
- `Services/GraphExtractionService.cs` - Use batch embeddings

### 2.2 Pre-compute Embeddings for Common Queries
**Impact**: 0ms for common patterns
```json
{
  "common_queries": {
    "greeting": [0.123, 0.456, ...],
    "status": [0.789, 0.012, ...]
  }
}
```

### 2.3 Lower Embedding Dimensions (If Using GPT-3.5)
**Impact**: 30-40% faster
```csharp
// Current: 1536 dimensions
// Proposed: Consider smaller models or truncated dimensions
```

---

## Priority 3: Vector Search Optimization (12-32% of latency)

### 3.1 Implement Approximate Nearest Neighbor (ANN)
**Impact**: Reduce from 987ms to ~200ms
```csharp
// Consider: HNSW index in Neo4j or Qdrant sidecar
```

### 3.2 Reduce Search Scope
**Impact**: Save 200-400ms
```csharp
// Current: Fetch all documents (3458ms)
// Proposed: Pre-filter by date/user/topic before similarity
var filtered = documents
    .Where(d => d.UpdatedAt > DateTime.UtcNow.AddDays(-7))
    .ToList();
```

### 3.3 Parallel Vector + Graph Query
**Impact**: Save 300-500ms by overlapping operations
```csharp
var vectorTask = VectorSearchAsync(query);
var graphTask = GraphQueryAsync(query);
await Task.WhenAll(vectorTask, graphTask);
```

**Files to modify**:
- `Controllers/RagController.cs` - Parallel execution

---

## Priority 4: Graph Query Optimization (5-11% of latency)

### 4.1 Implement Graph Query Caching
**Impact**: 0ms for recent queries
```csharp
private readonly MemoryCache _graphCache;
var cacheKey = $"graph:{userId}:{seedEntities}";
```

### 4.2 Reduce Max Depth/Nodes Dynamically
**Impact**: Save 50-100ms
```csharp
// Current: MaxDepth=2, MaxNodes=50 always
// Proposed: Adaptive based on query complexity
var maxDepth = IsComplexQuery(query) ? 2 : 1;
```

### 4.3 Use Graph Indexes
**Impact**: 20-30% faster Cypher queries
```cypher
CREATE INDEX entity_embedding IF NOT EXISTS FOR (e:Entity) ON (e.embedding);
CREATE INDEX entity_user IF NOT EXISTS FOR (e:Entity) ON (e.userId);
```

---

## Priority 5: Background Processing Optimization

### 5.1 Defer Non-Critical Extractions
**Impact**: Doesn't block response, user experience unchanged
```csharp
// Skip extraction for simple acknowledgments
if (IsSimpleAcknowledgment(userMessage)) {
    return; // Don't extract "cool", "ok", "thanks"
}
```

### 5.2 Batch Neo4j Writes
**Impact**: Reduce 7 writes to 1 transaction (save 500-1000ms)
```csharp
await session.ExecuteWriteAsync(async tx => {
    foreach (var entity in entities) {
        await tx.RunAsync(mergeQuery, entity);
    }
    // Single transaction commit
});
```

### 5.3 Use Async Background Queue with Lower Priority
**Impact**: Don't compete with foreground requests
```csharp
builder.Services.Configure<BackgroundTaskOptions>(options => {
    options.MaxConcurrency = 2; // Limit background threads
});
```

---

## Quick Wins (Implement First)

### 1. Enable Response Streaming (50% perceived latency reduction)
### 2. Parallel Vector + Graph Queries (save 300-500ms)
### 3. Batch Embeddings in Background (save 3000-4000ms)
### 4. Skip Extraction for Simple Messages (save 9000ms on acknowledgments)
### 5. Add Graph Indexes (save 50-100ms per query)

---

## Implementation Priority

### Phase 1: Quick Wins (1-2 days)
- Response streaming
- Parallel queries
- Skip simple extractions
- Graph indexes

### Phase 2: Caching Layer (2-3 days)
- Response caching
- Graph query caching
- Embedding caching

### Phase 3: Batch Processing (3-5 days)
- Batch embeddings
- Batch Neo4j writes
- Background queue optimization

### Phase 4: Advanced (1-2 weeks)
- ANN search
- Adaptive query parameters
- Pre-computed embeddings

---

## Expected Results

### Current
- Query latency: 2674-6934ms
- Background processing: 6184-11321ms

### After Phase 1
- Query latency: **1500-3000ms** (50-60% reduction)
- Background processing: **3000-5000ms** (50% reduction)

### After Phase 2
- Query latency: **500-1500ms** (80% reduction for cached queries)
- Background processing: **2000-3000ms** (60% reduction)

### After Phase 3
- Query latency: **500-1000ms** (85% reduction)
- Background processing: **1000-2000ms** (80% reduction)

---

## Monitoring Points

Add metrics for:
- P50, P95, P99 latencies
- Cache hit rates
- Embedding batch sizes
- Graph query complexity
- Background queue depth

```csharp
_metrics.RecordQueryLatency(queryType, duration);
_metrics.RecordCacheHit(cacheType, hit);
```
