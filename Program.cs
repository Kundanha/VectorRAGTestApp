using VectorRAGTestApp.Configuration;
using VectorRAGTestApp.Services;
using VectorRAGTestApp.Services.VectorRAG;
using VectorRAGTestApp.Services.GraphRAG;
using VectorRAGTestApp.Services.LocalRAG;
using VectorRAGTestApp.Controllers;

var builder = WebApplication.CreateBuilder(args);

// Add memory cache for embedding caching
builder.Services.AddMemoryCache(options =>
{
    options.SizeLimit = 1000; // Limit to 1000 cached embeddings
});

// Configure services
builder.Services.Configure<CosmosOptions>(builder.Configuration.GetSection("CosmosDb"));
builder.Services.Configure<AzureOpenAIOptions>(builder.Configuration.GetSection("AzureOpenAI"));
builder.Services.Configure<Neo4jOptions>(builder.Configuration.GetSection("Neo4j"));

// Register core services
builder.Services.AddSingleton<EmbeddingService>();
builder.Services.AddSingleton<VectorStorageService>();
builder.Services.AddSingleton<ChatCompletionService>();
builder.Services.AddSingleton<ConversationHistoryService>();

// Register schema provider (TASK A - Relationship Schema)
builder.Services.AddSingleton<IRelationshipSchemaProvider, RelationshipSchemaProvider>();

// Register Graph Storage (Cosmos DB - still used for entity/relationship persistence)
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    return new GraphStorageService(
        config["GraphDB:Endpoint"] ?? config["CosmosDb:Endpoint"]!,
        config["GraphDB:Key"] ?? config["CosmosDb:Key"]!,
        config["GraphDB:DatabaseName"] ?? config["CosmosDb:DatabaseName"]!,
        config["GraphDB:GraphName"] ?? "knowledgegraph"
    );
});

// Register Graph Extraction (TASK B - Schema-driven extraction)
builder.Services.AddSingleton<GraphExtractionService>();

// Register Graph Query Service (TASK C - Neo4j or fallback)
builder.Services.AddSingleton<IGraphQueryService>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var neo4jOptions = config.GetSection("Neo4j").Get<Neo4jOptions>();
    var logger = sp.GetRequiredService<ILogger<Neo4jGraphQueryService>>();
    var graphStorage = sp.GetRequiredService<GraphStorageService>();
    var schemaProvider = sp.GetRequiredService<IRelationshipSchemaProvider>();

    if (neo4jOptions?.Enabled == true && !string.IsNullOrWhiteSpace(neo4jOptions.Password))
    {
        // Use Neo4j for graph traversal
        logger.LogInformation("[Startup] Using Neo4j for graph queries");
        
        // Pass Cosmos GraphStorage ONLY if fallback is enabled
        var fallbackStorage = neo4jOptions.UseCosmosGraphFallback ? graphStorage : null;
        
        return new Neo4jGraphQueryService(
            neo4jOptions.Uri,
            neo4jOptions.Username,
            neo4jOptions.Password,
            fallbackStorage,
            logger,
            schemaProvider,
            neo4jOptions.UseCosmosGraphFallback
        );
    }
    else
    {
        // Fallback: Use Cosmos-based in-memory traversal (deprecated but functional)
        logger.LogWarning("[Startup] Neo4j not configured - using legacy Cosmos BFS traversal");
        return new CosmosGraphQueryServiceAdapter(graphStorage, logger);
    }
});

// Register Async Extraction Service (TASK E - Background extraction)
builder.Services.AddSingleton<IAsyncKnowledgeExtractionService, AsyncKnowledgeExtractionService>();
builder.Services.AddHostedService(sp => (AsyncKnowledgeExtractionService)sp.GetRequiredService<IAsyncKnowledgeExtractionService>());

// Register Async Vector Storage Service (Background vector writes)
builder.Services.AddSingleton<IAsyncVectorStorageService, AsyncVectorStorageService>();
builder.Services.AddHostedService(sp => (AsyncVectorStorageService)sp.GetRequiredService<IAsyncVectorStorageService>());

// Register controllers
builder.Services.AddControllers();
builder.Services.AddScoped<RagController>();

// Add API documentation
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() 
    { 
        Title = "Graph + Vector RAG API", 
        Version = "v1",
        Description = "Domain-agnostic RAG memory engine for Azure Bot Service"
    });
});

// Add CORS for ngrok testing
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

// Add Razor Pages for UI
builder.Services.AddRazorPages();

// Add logging
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var app = builder.Build();

// Configure middleware
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Graph + Vector RAG API v1");
        c.RoutePrefix = "swagger";
    });
}

app.UseCors("AllowAll");
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();

app.MapControllers();
app.MapRazorPages();

// Redirect root to UI
app.MapGet("/", () => Results.Redirect("/ui"));

app.Run();

