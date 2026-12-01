using AgentMemoryService.Data;
using AgentMemoryService.Data.Entities;
using AgentMemoryService.Models;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace AgentMemoryService.ContextProviders;

// Chat history messages are included when storing context so that the memory agent can resolve elliptical messages
// (e.g., "and to mushrooms" right after "I'm allergic to crustaceans").
internal class UserMemoryContextProvider([FromKeyedServices("Memory")] AIAgent memoryExtractorAgent, ApplicationDbContext dbContext, IHttpContextAccessor httpContextAccessor)
    // The storeInputRequestMessageFilter is used to include user messages from chat history and external sources (e.g., the current request).
    // Without this, context.RequestMessages will contain only External messages.
    : AIContextProvider(storeInputRequestMessageFilter: messages => messages.Where(message => message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.ChatHistory || message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External))
{
    private const int MaxPreviousUserMessages = 4;

    protected override async ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        var aiContext = new AIContext();
        var userName = httpContextAccessor.HttpContext?.User?.Identity?.Name;

        var memory = await dbContext.Memories.FirstOrDefaultAsync(x => x.UserName == userName, cancellationToken);

        if (memory?.Facts.Count is not > 0)
        {
            // There is nothing to provide, so we can return an empty context.
            return aiContext;
        }

        var knownFacts = string.Join("\n", memory.Facts.Select(fact => $"- {fact}"));
        var instructions = $"""
            ## User Memories
            {knownFacts}
            """;

        aiContext.Instructions = instructions;
        return aiContext;
    }

    protected override async ValueTask StoreAIContextAsync(InvokedContext context, CancellationToken cancellationToken = default)
    {
        // Only actual user text is worth analyzing: runs that just carry tool approval responses (or other
        // non-textual content) would produce an empty input for the extractor agent and make the request fail.
        var lastUserMessage = context.RequestMessages.LastOrDefault(message => message.Role == ChatRole.User && !string.IsNullOrWhiteSpace(message.Text)
                && message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External);

        if (lastUserMessage is null)
        {
            return;
        }

        // Include the last few user messages from chat history to provide context for the memory extractor agent.
        var previousUserMessages = context.RequestMessages.Where(message => message.Role == ChatRole.User && !string.IsNullOrWhiteSpace(message.Text) && message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.ChatHistory)
            .TakeLast(MaxPreviousUserMessages).Select(message => $"- {message.Text}");

        var userName = httpContextAccessor.HttpContext?.User?.Identity?.Name;
        var memory = await dbContext.Memories.FirstOrDefaultAsync(x => x.UserName == userName, cancellationToken);

        if (memory is null)
        {
            memory = new UserMemory { UserName = userName! };
            dbContext.Memories.Add(memory);
        }

        var knownFacts = memory.Facts.Count > 0 ? string.Join("\n", memory.Facts.Select(fact => $"- {fact}")) : "(none)";
        var previousMessages = string.Join("\n", previousUserMessages) is { Length: > 0 } messages ? messages : "(none)";

        var options = new ChatClientAgentRunOptions(new()
        {
            Instructions = $"""
                ## Known facts about the user:
                {knownFacts}

                ## Previous user messages, oldest first (context only, do not extract facts from them):
                {previousMessages}

                Use the known facts to avoid adding duplicates and to return their exact texts in ReplacedFacts.
                Never replace a known fact whose attribute is not discussed by the latest user message.
                """
        });

        var response = await memoryExtractorAgent.RunAsync<MemoryUpdate>(lastUserMessage, options: options, cancellationToken: cancellationToken);
        var memoryUpdate = response.Result;

        if (!memoryUpdate.Changes.Any())
        {
            // There is nothing to update, so we can return early.
            return;
        }

        foreach (var factToRemove in memoryUpdate.Changes.SelectMany(change => change.ReplacedFacts))
        {
            var factToRemoveTrimmed = factToRemove.TrimEnd('.');
            var existingMemory = memory.Facts.FirstOrDefault(fact => string.Equals(fact, factToRemoveTrimmed, StringComparison.OrdinalIgnoreCase));

            if (existingMemory is not null)
            {
                memory.Facts.Remove(existingMemory);
            }
        }

        // A change without a fact means that every value of the attribute has been negated, so its known facts are only removed.
        foreach (var factToAdd in memoryUpdate.Changes.Select(change => change.Fact).OfType<string>().Where(fact => !string.IsNullOrWhiteSpace(fact)))
        {
            var factToAddTrimmed = factToAdd.TrimEnd('.');

            if (!memory.Facts.Contains(factToAddTrimmed, StringComparer.OrdinalIgnoreCase))
            {
                memory.Facts.Add(factToAddTrimmed);
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
