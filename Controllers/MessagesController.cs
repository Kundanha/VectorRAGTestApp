using Microsoft.AspNetCore.Mvc;
using VectorRAGTestApp.Models;

namespace VectorRAGTestApp.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MessagesController : ControllerBase
{
    private readonly ILogger<MessagesController> _logger;
    private readonly RagController _ragController;

    public MessagesController(
        ILogger<MessagesController> logger,
        RagController ragController)
    {
        _logger = logger;
        _ragController = ragController;
    }

    /// <summary>
    /// Bot Framework compatible endpoint
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Post([FromBody] Activity activity)
    {
        try
        {
            _logger.LogInformation("Received Bot Framework activity: Type={Type}, Text={Text}", 
                activity.Type, activity.Text);

            if (activity.Type != "message" || string.IsNullOrWhiteSpace(activity.Text))
            {
                return Ok(); // Ignore non-message activities
            }

            // Extract userId from Bot Framework
            var userId = activity.From?.Id ?? "global-demo-user";

            // Call RAG query
            var ragRequest = new RagQueryRequest
            {
                UserId = userId,
                Message = activity.Text,
                Mode = "Hybrid" // Default to Hybrid mode for bots
            };

            var result = await _ragController.Query(ragRequest);
            
            if (result is OkObjectResult okResult && okResult.Value is RagQueryResponse response)
            {
                // Return Bot Framework compatible response
                var replyActivity = new Activity
                {
                    Type = "message",
                    Text = response.Answer,
                    From = activity.Recipient,
                    Recipient = activity.From,
                    ChannelId = activity.ChannelId
                };

                return Ok(replyActivity);
            }

            return StatusCode(500, new { error = "RAG query failed" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing Bot Framework activity");
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
