using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Plaza.Assistant.Data;
using Plaza.ServiceDefaults;
using Plaza.Shopping;

namespace Plaza.Assistant;

public sealed record SendMessageRequest(string? Text);

public sealed record ConversationResponse(
    Guid Id, IReadOnlyList<StoredMessage> Messages, Cart? Cart, int Turns, decimal SpentUsd, decimal LimitUsd);

public static class AssistantEndpoints
{
    public const string RateLimitPolicy = "per-customer";

    /// <summary>Set by the gateway to the customer who sent the message (ADR 0025).</summary>
    public const string CustomerHeader = "X-Plaza-Customer";

    /// <summary>
    /// Who a message counts against. Behind the gateway every request comes from the gateway's
    /// address, so counting by address would put all customers in one shared allowance and let
    /// one of them use it up for everybody. The gateway says who the customer is; a caller that
    /// does not is counted by its address.
    /// </summary>
    public static string RateLimitPartition(HttpContext context) =>
        Guid.TryParse(context.Request.Headers[CustomerHeader], out var customer) && customer != Guid.Empty
            ? $"customer:{customer:N}"
            : $"address:{context.Connection.RemoteIpAddress}";

    /// <summary>The answer when a customer sends more messages than the limit allows.</summary>
    public static ValueTask RejectAsync(OnRejectedContext rejected, CancellationToken cancellationToken)
    {
        if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            rejected.HttpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        return new ValueTask(Problem(
            "Too many messages", "Wait a minute before sending another message.", BlockReasons.RateLimited)
            .ExecuteAsync(rejected.HttpContext));
    }

    /// <summary>
    /// A 429 with the reason in it: a conversation that has used up its budget and a customer
    /// who is sending too fast need different answers, so the caller must be able to tell them apart.
    /// </summary>
    private static ProblemHttpResult Problem(string title, string detail, string reason) => TypedResults.Problem(
        title: title,
        detail: detail,
        statusCode: StatusCodes.Status429TooManyRequests,
        extensions: new Dictionary<string, object?> { ["reason"] = reason });

    private static ProblemHttpResult Busy() => TypedResults.Problem(
        title: "The conversation is busy", detail: "Send one message at a time.", statusCode: StatusCodes.Status409Conflict);

    public static IEndpointRouteBuilder MapAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var conversations = app.MapGroup("/conversations");
        conversations.MapPost("/{id:guid}/messages", SendAsync).RequireRateLimiting(RateLimitPolicy);
        conversations.MapGet("/{id:guid}", GetAsync);
        return app;
    }

    /// <summary>
    /// Sends the customer's message to the assistant. The conversation id is chosen by the
    /// client (any new GUID starts a conversation) and is the only thing that identifies it.
    /// </summary>
    private static async Task<Results<Ok<TurnResult>, ValidationProblem, ProblemHttpResult>> SendAsync(
        Guid id,
        SendMessageRequest request,
        ConversationService conversations,
        IOptions<AssistantOptions> options,
        CancellationToken cancellationToken)
    {
        var max = options.Value.MaxInputCharacters;
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > max)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["text"] = [$"A conversation id and a message of 1 to {max} characters are required."],
            });
        }

        try
        {
            var result = await conversations.SendAsync(id, request.Text, cancellationToken);
            return result.Blocked switch
            {
                BlockReasons.BudgetExhausted => Problem("Conversation limit reached", result.Reply, BlockReasons.BudgetExhausted),
                BlockReasons.Busy => Busy(),
                _ => TypedResults.Ok(result),
            };
        }
        catch (DbUpdateException)
        {
            // Two requests for the same conversation at once, and this one lost the race to
            // claim it. Nothing was spent; it has to try again.
            return Busy();
        }
        catch (Exception ex) when (HttpResilience.IsUnavailable(ex, cancellationToken))
        {
            return TypedResults.Problem(
                title: "The assistant is unavailable", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<Results<Ok<ConversationResponse>, NotFound>> GetAsync(
        Guid id, AssistantDbContext db, IOptions<AssistantOptions> options, CancellationToken cancellationToken)
    {
        var conversation = await db.Conversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        return conversation is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(new ConversationResponse(
                conversation.Id,
                conversation.GetMessages(),
                conversation.GetCart(),
                conversation.Turns,
                conversation.SpentMicroUsd / 1_000_000m,
                options.Value.MaxCostPerConversationUsd));
    }
}
