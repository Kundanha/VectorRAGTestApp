using VectorRAGTestApp.Configuration;
using VectorRAGTestApp.Services;
using VectorRAGTestApp.Controllers;

var builder = WebApplication.CreateBuilder(args);

// Configure services
builder.Services.Configure<CosmosOptions>(builder.Configuration.GetSection("CosmosDb"));
builder.Services.Configure<AzureOpenAIOptions>(builder.Configuration.GetSection("AzureOpenAI"));

// Register RAG services
builder.Services.AddSingleton<EmbeddingService>();
builder.Services.AddSingleton<VectorStorageService>();
builder.Services.AddSingleton<ChatCompletionService>();
builder.Services.AddSingleton<ConversationHistoryService>();

// Register Graph RAG services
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
builder.Services.AddSingleton<GraphExtractionService>();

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

