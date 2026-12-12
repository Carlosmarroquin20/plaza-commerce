using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Plaza.Assistant.Data;
using Plaza.Shopping;

namespace Plaza.Assistant;

public sealed record ConversationUsage(
    long InputTokens, long OutputTokens, decimal TurnCostUsd, decimal SpentUsd, decimal LimitUsd, int Turns);

/// <param name="Blocked">Why the assistant did not answer normally, or null when it did.</param>
public sealed record TurnResult(string Reply, Cart? Cart, string? Blocked, ConversationUsage Usage);

public static class BlockReasons
{
    public const string PromptInjection = "prompt_injection_suspected";
    public const string SystemPromptLeak = "system_prompt_leak";
    public const string BudgetExhausted = "conversation_budget_exhausted";
    public const string RateLimited = "rate_limited";
    public const string Busy = "conversation_busy";
}

/// <summary>Runs one turn of a conversation: guard the input, let the model work, guard the output, account for the cost.</summary>
public sealed partial class ConversationService(
    AssistantDbContext db,
    IChatClient model,
    ShoppingService shopping,
    SystemPrompt systemPrompt,
    IOptions<AssistantOptions> options,
    TimeProvider timeProvider,
    ILogger<ConversationService> logger)
{
    public const string InjectionReply =
        "I can't act on that message. I can help you find products, check stock and build a cart.";

    public const string LeakReply = "I can't share that. I can help you find products, check stock and build a cart.";

    public const string BudgetReply =
        "This conversation has reached its limit. Please start a new one to keep shopping.";

    public const string NoAnswerReply = "I couldn't come up with an answer to that. Could you rephrase what you are looking for?";

    public const string BusyReply = "The previous message in this conversation is still being answered. Send one message at a time.";

    /// <summary>
    /// How long a turn may hold its conversation. A process that stops in the middle of a turn
    /// leaves its claim behind; after this long the claim no longer counts.
    /// </summary>
    public static readonly TimeSpan TurnClaimLifetime = TimeSpan.FromMinutes(2);

    private const string RemovedFromHistory = "[message withheld by the input filter]";
    private const int MaxReplyCharacters = 4000;

    private readonly AssistantOptions _options = options.Value;

    public async Task<TurnResult> SendAsync(Guid conversationId, string text, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var conversation = await db.Conversations.FindAsync([conversationId], cancellationToken);
        if (conversation is null)
        {
            conversation = new Conversation { Id = conversationId, CreatedAt = now, UpdatedAt = now };
            db.Conversations.Add(conversation);
        }

        var limitMicroUsd = (long)(_options.MaxCostPerConversationUsd * 1_000_000m);

        // The limit is checked before the model is called, so a conversation can overshoot by
        // at most one turn, and a turn is itself bounded (output cap times tool rounds).
        if (conversation.SpentMicroUsd >= limitMicroUsd || conversation.Turns >= _options.MaxTurnsPerConversation)
        {
            return new TurnResult(BudgetReply, conversation.GetCart(), BlockReasons.BudgetExhausted, Usage(conversation, 0, limitMicroUsd));
        }

        if (conversation.TurnStartedAt is { } started && now - started < TurnClaimLifetime)
        {
            return new TurnResult(BusyReply, conversation.GetCart(), BlockReasons.Busy, Usage(conversation, 0, limitMicroUsd));
        }

        var history = conversation.GetMessages();
        conversation.Turns++;
        conversation.UpdatedAt = now;

        if (InjectionPatterns.LooksLikeInstructions(text))
        {
            // Not sent to the model, and not kept where a later turn would send it either.
            LogBlocked(logger, conversationId, BlockReasons.PromptInjection);
            history.Add(new StoredMessage("user", RemovedFromHistory));
            history.Add(new StoredMessage("assistant", InjectionReply));
            conversation.SetMessages(history);
            await db.SaveChangesAsync(cancellationToken);
            return new TurnResult(InjectionReply, conversation.GetCart(), BlockReasons.PromptInjection, Usage(conversation, 0, limitMicroUsd));
        }

        // The turn claims the conversation before the model is called. Another message sent at
        // the same time either finds the claim, or loses the race to save it (409): either way
        // before anything is spent. Without the claim both would call the model, and only the
        // cost of the one saved first would be recorded.
        conversation.TurnStartedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        var tools = new TurnTools(shopping);
        var messages = new List<ChatMessage> { new(ChatRole.System, systemPrompt.Text) };
        messages.AddRange(history.TakeLast(_options.MaxHistoryMessages)
            .Select(m => new ChatMessage(m.Role == "assistant" ? ChatRole.Assistant : ChatRole.User, m.Text)));
        messages.Add(new ChatMessage(ChatRole.User, text));

        ChatResponse response;
        try
        {
            // The model is paid for whether or not anybody reads its answer, so a client that
            // goes away does not cut the turn short: it runs to the end and its cost is recorded.
            response = await model.GetResponseAsync(
                messages,
                new ChatOptions { Tools = tools.AsTools(), MaxOutputTokens = _options.MaxOutputTokens },
                CancellationToken.None);
        }
        catch
        {
            await ReleaseTurnAsync(conversation);
            throw;
        }

        var reply = response.Text.Trim();
        string? blocked = null;
        if (systemPrompt.IsLeakedBy(reply))
        {
            LogBlocked(logger, conversationId, BlockReasons.SystemPromptLeak);
            reply = LeakReply;
            blocked = BlockReasons.SystemPromptLeak;
        }
        else if (reply.Length > MaxReplyCharacters)
        {
            reply = reply[..MaxReplyCharacters];
        }
        else if (reply.Length == 0)
        {
            // The model declined, ran out of output, or used up its tool rounds without answering.
            reply = NoAnswerReply;
        }

        if (tools.NeutralizedTexts > 0)
        {
            LogNeutralized(logger, conversationId, tools.NeutralizedTexts);
        }

        // A provider that reports no usage must not make the conversation free: estimate it.
        var inputTokens = response.Usage?.InputTokenCount ?? messages.Sum(m => m.Text.Length) / 4;
        var outputTokens = response.Usage?.OutputTokenCount ?? Math.Max(1, reply.Length / 4);
        // Dollars per million tokens is the same number as millionths of a dollar per token.
        var costMicroUsd = (long)Math.Ceiling(
            (inputTokens * _options.InputUsdPerMillionTokens) + (outputTokens * _options.OutputUsdPerMillionTokens));

        conversation.InputTokens += inputTokens;
        conversation.OutputTokens += outputTokens;
        conversation.SpentMicroUsd += costMicroUsd;
        conversation.TurnStartedAt = null;
        if (tools.Cart is not null)
        {
            conversation.SetCart(tools.Cart);
        }

        history.Add(new StoredMessage("user", text));
        history.Add(new StoredMessage("assistant", reply));
        conversation.SetMessages(history);
        await db.SaveChangesAsync(CancellationToken.None);

        return new TurnResult(reply, conversation.GetCart(), blocked, Usage(conversation, costMicroUsd, limitMicroUsd));
    }

    /// <summary>The model failed, so the turn did not happen: it is not counted and no longer holds the conversation.</summary>
    private async Task ReleaseTurnAsync(Conversation conversation)
    {
        conversation.Turns--;
        conversation.TurnStartedAt = null;
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // The claim then lapses on its own after TurnClaimLifetime.
        }
    }

    private static ConversationUsage Usage(Conversation conversation, long turnCostMicroUsd, long limitMicroUsd) => new(
        conversation.InputTokens,
        conversation.OutputTokens,
        turnCostMicroUsd / 1_000_000m,
        conversation.SpentMicroUsd / 1_000_000m,
        limitMicroUsd / 1_000_000m,
        conversation.Turns);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conversation {ConversationId}: turn blocked ({Reason})")]
    private static partial void LogBlocked(ILogger logger, Guid conversationId, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Conversation {ConversationId}: {Count} catalogue text(s) withheld from the model because they read like instructions")]
    private static partial void LogNeutralized(ILogger logger, Guid conversationId, int count);
}
