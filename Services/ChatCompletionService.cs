using Azure;
using Azure.AI.OpenAI;
using Microsoft.Extensions.Options;
using VectorRAGTestApp.Configuration;

namespace VectorRAGTestApp.Services;

public class ChatCompletionService
{
    private readonly OpenAIClient _client;
    private readonly string _deploymentName;

    public ChatCompletionService(IOptions<AzureOpenAIOptions> options)
    {
        var config = options.Value;
        
        if (string.IsNullOrWhiteSpace(config.Endpoint))
            throw new ArgumentException("AzureOpenAI:Endpoint is required", nameof(config.Endpoint));
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            throw new ArgumentException("AzureOpenAI:ApiKey is required", nameof(config.ApiKey));
        if (string.IsNullOrWhiteSpace(config.ChatDeployment))
            throw new ArgumentException("AzureOpenAI:ChatDeployment is required", nameof(config.ChatDeployment));

        _client = new OpenAIClient(new Uri(config.Endpoint), new AzureKeyCredential(config.ApiKey));
        _deploymentName = config.ChatDeployment;
    }

    public async Task<string> GetAnswerAsync(string question, string context, string? userIdentity = null, CancellationToken cancellationToken = default)
    {
        try
        {
            Console.WriteLine("[ChatCompletionService] Generating answer...");
            
            // Prepend identity hint if provided
            var identityHint = string.Empty;
            if (!string.IsNullOrWhiteSpace(userIdentity) && userIdentity != "USER")
            {
                identityHint = $"[Important: The user you are talking to is {userIdentity}. NEVER refer to them as USER. Use their real name.]\n\n";
            }
            
            var fullContext = identityHint + context;
            
            var chatOptions = new ChatCompletionsOptions(_deploymentName, new ChatRequestMessage[]
            {
                new ChatRequestSystemMessage(@"You are a helpful assistant. Use the provided context from a knowledge graph to answer user questions and learn new information.

Important:
- NEVER refer to the user as 'USER'. If a real identity is provided in the context, use it.
- The user's identity is specified in the [Important: ...] note at the beginning of the context. This is ground truth.
- If the context shows relationships (e.g., 'John works at Acme Corp'), use that information directly.
- Answer naturally as if you know these facts.
- Only say you don't know if the context truly lacks relevant information.

**CRITICAL for Pronoun Resolution**:
- When you see [Note: The most recently discussed person/entity is: X] at the beginning of the context, use X to resolve pronouns like 'he', 'she', 'they', 'it' in the user's message.
- ALWAYS prioritize the entity hint over other context when resolving pronouns.
- Example: If the note says 'Bob' and the question is 'where does he work?', resolve 'he' to Bob, NOT to any other person mentioned in the context.

**CRITICAL for Statements vs Questions**:
- If the user makes a statement (e.g., 'he works at Tech Company', 'my laptop is a Dell'), acknowledge it positively and confirm you've noted the information.
- DO NOT say 'there is no information' when the user is TELLING you new information.
- Examples:
  * User: 'he works at Tech Company' → Response: 'Got it! I've noted that Bob works at Tech Company.'
  * User: 'where does he work?' → Response: Look up the information from context.

**CRITICAL for Relational Reasoning**:
- Use multi-hop reasoning to infer relationships from the graph facts.
- Examples:
  * Facts: 'Alice HAS_BROTHER Bob' + 'Bob MARRIED_TO Carol' → Answer: 'Carol is your sister-in-law (your brother Bob's wife)'
  * Facts: 'Bob WORKS_AT Company X' + 'Carol WORKS_AT same company' → Answer: 'Carol works at Company X'
  * Facts: 'A OWNS X' + 'A SOLD_TO B' → Answer: 'B owns X now'
  * Facts: 'User WORKS_AT Company X' + 'Person Y IS_COLLEAGUE_OF User' → Infer: 'Person Y likely works at Company X (as they are colleagues)'
- When asked about relationships ('who is X to me?'), trace the graph connections to explain the relationship clearly.
- **COLLEAGUE INFERENCE**: If Person A is a colleague of Person B, and Person B works at Company X, then Person A also works at Company X (unless explicitly stated otherwise)."),
                new ChatRequestUserMessage($"Context:\n{fullContext}\n\nUser message:\n{question}")
            })
            {
                Temperature = 0.7f,
                MaxTokens = 500
            };

            var response = await _client.GetChatCompletionsAsync(chatOptions, cancellationToken);
            var answer = response.Value.Choices[0].Message.Content;
            
            return answer;
        }
        catch (RequestFailedException ex)
        {
            Console.WriteLine($"[ChatCompletionService] Azure OpenAI request failed: {ex.Message}");
            throw;
        }
    }
}
