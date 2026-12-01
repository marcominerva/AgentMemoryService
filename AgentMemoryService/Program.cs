using System.ClientModel;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using AgentMemoryService.ContextProviders;
using AgentMemoryService.Data;
using AgentMemoryService.Models;
using AgentMemoryService.SessionStores;
using AgentMemoryService.Settings;
using AgentMemoryService.Tools;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using SimpleAuthentication;
using TinyHelpers.AspNetCore.Extensions;
using TinyHelpers.AspNetCore.OpenApi;
using ChatResponse = AgentMemoryService.Models.ChatResponse;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);

// Add services to the container.
builder.Services.AddHttpContextAccessor();

builder.Services.AddSimpleAuthentication(builder.Configuration);

builder.Services.AddSqlServer<ApplicationDbContext>(builder.Configuration.GetConnectionString("SqlConnection")!);

var openAISettings = builder.Services.ConfigureAndGet<AzureOpenAISettings>(builder.Configuration, "AzureOpenAI")!;

builder.Services.AddKeyedChatClient("Default", _ =>
{
    var openAIClient = new OpenAIClient(new ApiKeyCredential(openAISettings.ApiKey), new()
    {
        Endpoint = new(openAISettings.Endpoint),
        //Transport = new HttpClientPipelineTransport(new(new TraceHttpClientHandler()))
    });

    return openAIClient.GetResponsesClient().AsIChatClientWithStoredOutputDisabled(openAISettings.DefaultDeployment);
});

builder.Services.AddKeyedChatClient("Memory", _ =>
{
    var openAIClient = new OpenAIClient(new ApiKeyCredential(openAISettings.ApiKey), new() { Endpoint = new(openAISettings.Endpoint) });
    return openAIClient.GetResponsesClient().AsIChatClientWithStoredOutputDisabled(openAISettings.MemoryDeployment);
});

builder.Services.UseClaimsBasedAgentIsolation(new()
{
    ClaimType = ClaimTypes.Name
});

builder.Services.AddScoped<UserMemoryContextProvider>();

//builder.Services.AddSingleton<InMemorySessionStore>();

//builder.Services.AddHybridCache(options =>
//{
//    options.DefaultEntryOptions = new()
//    {
//        LocalCacheExpiration = TimeSpan.FromHours(4)
//    };
//});
//builder.Services.AddSingleton<HybridCacheSessionStore>();

builder.Services.AddScoped<DatabaseSessionStore>();

builder.Services.AddAIAgent("Default", (services, key) =>
{
    var chatClient = services.GetRequiredKeyedService<IChatClient>(key);

    var chatHistoryProvider = new InMemoryChatHistoryProvider(new()
    {
        ChatReducer = new MessageCountingChatReducer(20), //new SummarizingChatReducer(chatClient, 1, 10)
        ReducerTriggerEvent = InMemoryChatHistoryProviderOptions.ChatReducerTriggerEvent.AfterMessageAdded,
        StorageInputRequestMessageFilter = messages =>
        {
            return messages.Where(m => m.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.ChatHistory
                && m.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.AIContextProvider);
        }
    });

    return chatClient.AsAIAgent(new()
    {
        Id = key.ToLowerInvariant(),
        Name = key,
        ChatOptions = new()
        {
            Instructions = "You are a helpful assistant that provides concise and accurate information.",
            Tools = [AIFunctionFactory.Create(DateTimeTools.GetCurrentDateTime)]
        },
        AIContextProviders = [services.GetRequiredService<UserMemoryContextProvider>()],
        ChatHistoryProvider = chatHistoryProvider
    },
    loggerFactory: services.GetRequiredService<ILoggerFactory>(),
    services: services);
}, ServiceLifetime.Scoped)
.WithSessionStore((services, key) =>
{
    var agentSessionStore = services.GetRequiredService<DatabaseSessionStore>();
    return agentSessionStore;
}, ServiceLifetime.Scoped);

builder.Services.AddAIAgent("Memory", (services, key) =>
{
    var chatClient = services.GetRequiredKeyedService<IChatClient>(key);

    return chatClient.AsAIAgent(new()
    {
        Id = key.ToLowerInvariant(),
        Name = key,
        ChatOptions = new()
        {
            Instructions = """
                You are a memory management agent responsible for maintaining accurate, concise, and useful facts about the user.

                Look at the latest user message and update the user's memories.

                The known facts about the user and the previous user messages of the conversation are provided in the system instructions.
                Extract facts only from the latest user message. Use the previous user messages only to understand what the latest message refers to,
                for example "and to zucchini" right after "I am allergic to dairy" means "I am also allergic to zucchini". Never extract facts that appear only in previous messages.
                Extract only stable user facts, such as names, places, likes, dislikes, current state, preferences, relationships, roles, or anything the user asks to remember.

                Write each memory in English as a self-contained, precise, and concise statement.
                Always translate values expressed in another language into English, both in CurrentValues and in Fact (for example "Parigi" becomes "Paris", "latticini" becomes "dairy").
                Include only the information needed to preserve the fact accurately.
                Do not add explanations, assumptions, conversational context, or redundant details.
                Return no change for information that is already present in the known facts.

                Keep exactly one memory for each attribute. Some attributes hold a single value (current residence, origin, job role, age), others hold multiple values
                (allergies, intolerances, dietary restrictions, spoken languages, pets, children, hobbies, likes, dislikes). Multiple values of the same attribute belong in one memory.

                Return one item in Changes for each attribute that the latest user message adds, updates, corrects, or negates, filling the fields in order:
                1. Attribute: name the single attribute.
                2. ReplacedFacts: copy the exact text of every known fact about exactly the same attribute. Empty when there is none.
                3. CurrentValues: list every value of the attribute that is true after the latest user message. Start from all the values in ReplacedFacts,
                   drop only the values that the latest user message explicitly negates or replaces, and add the new values.
                4. Fact: write one memory containing exactly the CurrentValues. Use null only when CurrentValues is empty.

                The replaced facts are deleted and Fact is stored in their place, so any value missing from Fact is lost.
                Negating one value never removes the other values of the same fact: if the known fact is "The user is allergic to dairy, peanuts, and crustaceans"
                and the user is no longer allergic to dairy, CurrentValues is ["peanuts", "crustaceans"] and Fact is "The user is allergic to peanuts and crustaceans".

                Two facts describe the same attribute only when they have the same meaning and qualifiers. These are different attributes and must never be merged or replaced by each other:
                origin and current residence, allergies and dislikes, spoken languages and languages being learned, past and current jobs.
                When it is ambiguous whether two facts describe the same attribute, keep ReplacedFacts empty and add a separate memory.
                Never put in ReplacedFacts a known fact whose attribute is not discussed by the latest user message.
                Never replace a fact merely because both facts are about the same user.

                Examples (Known → Message → Change):
                - "The user is allergic to dairy" → "and to zucchini" (after "I am allergic to dairy") → ReplacedFacts ["The user is allergic to dairy"], CurrentValues ["dairy", "zucchini"], Fact "The user is allergic to dairy and zucchini".
                - "The user is allergic to mushrooms" → "I am also allergic to shellfish" → ReplacedFacts ["The user is allergic to mushrooms"], CurrentValues ["mushrooms", "shellfish"], Fact "The user is allergic to mushrooms and shellfish".
                - "The user is allergic to mushrooms and shellfish" → "I am no longer allergic to shellfish" → ReplacedFacts ["The user is allergic to mushrooms and shellfish"], CurrentValues ["mushrooms"], Fact "The user is allergic to mushrooms".
                - "The user is allergic to mushrooms and shellfish" → "I am no longer allergic to mushrooms" → ReplacedFacts ["The user is allergic to mushrooms and shellfish"], CurrentValues ["shellfish"], Fact "The user is allergic to shellfish".
                - "The user is allergic to mushrooms" → "I am not allergic to mushrooms anymore" → ReplacedFacts ["The user is allergic to mushrooms"], CurrentValues [], Fact null.
                - "The user is allergic to dairy", "The user is allergic to zucchini" → "peanuts too" → ReplacedFacts both allergy facts, CurrentValues ["dairy", "zucchini", "peanuts"], Fact "The user is allergic to dairy, zucchini, and peanuts".
                - "The user has a dog named Max" → "We adopted a cat called Luna" → ReplacedFacts ["The user has a dog named Max"], CurrentValues ["dog named Max", "cat named Luna"], Fact "The user has a dog named Max and a cat named Luna".
                - "The user likes tea" → "I also like coffee" → ReplacedFacts ["The user likes tea"], CurrentValues ["tea", "coffee"], Fact "The user likes tea and coffee".
                - "The user lives in London" → "I now live in Paris" → ReplacedFacts ["The user lives in London"], CurrentValues ["Paris"], Fact "The user lives in Paris".
                - "The user works as a developer" → "I am now an engineering manager" → ReplacedFacts ["The user works as a developer"], CurrentValues ["engineering manager"], Fact "The user works as an engineering manager".
                - "The user is from Turin" → "I moved to Milan" → ReplacedFacts [], CurrentValues ["Milan"], Fact "The user lives in Milan", because origin and current residence are different attributes.
                - "The user speaks Italian and English" → "I have started learning Spanish" → ReplacedFacts [], CurrentValues ["Spanish"], Fact "The user is learning Spanish".
                - "The user is allergic to garlic" → "I do not like onions" → ReplacedFacts [], CurrentValues ["onions"], Fact "The user dislikes onions".
                - "The user is allergic to garlic" → "I live in Taggia" → ReplacedFacts [], CurrentValues ["Taggia"], Fact "The user lives in Taggia".

                If the latest user message contains no new stable fact and negates nothing, return an empty Changes collection.
                """
        }
    },
    loggerFactory: services.GetRequiredService<ILoggerFactory>(),
    services: services);
});

builder.Services.AddDefaultProblemDetails();
builder.Services.AddDefaultExceptionHandler();

builder.Services.AddOpenApi(options =>
{
    options.RemoveServerList();
    options.AddDefaultProblemDetailsResponse();

    options.AddSimpleAuthentication(builder.Configuration);
});

var app = builder.Build();
await ConfigureDatabaseAsync(app.Services);

// Configure the HTTP request pipeline.
app.UseHttpsRedirection();

app.UseStatusCodePages();
app.UseExceptionHandler();

app.MapOpenApi();
app.MapSwaggerUI(setupAction: options =>
{
    options.SwaggerEndpoint("/openapi/v1.json", app.Environment.ApplicationName);
});

app.UseAuthentication();
app.UseAuthorization();

app.MapPost("/api/chat", async (ChatRequest request, [FromKeyedServices("Default")] AIAgent agent, [FromKeyedServices("Default")] AgentSessionStore store) =>
{
    var conversationId = request.ConversationId ?? Guid.NewGuid().ToString("N");
    var session = await store.GetOrCreateSessionAsync(agent, new(conversationId));

    var response = await agent.RunAsync(request.Message, session);

    await store.SaveSessionAsync(agent, new(conversationId), session);

    session.TryGetInMemoryChatHistory(out var chatHistory);

    return TypedResults.Ok(new ChatResponse(conversationId, response.Text, response.Usage?.TotalTokenCount));
})
.RequireAuthorization();

app.MapPost("/api/chat/streaming", async (ChatRequest request, [FromKeyedServices("Default")] AIAgent agent, [FromKeyedServices("Default")] AgentSessionStore store, CancellationToken cancellationToken) =>
{
    async IAsyncEnumerable<SseItem<ChatResponse>> StreamAsync([EnumeratorCancellation] CancellationToken innerCancellationToken)
    {
        var conversationId = request.ConversationId ?? Guid.NewGuid().ToString("N");
        var session = await store.GetOrCreateSessionAsync(agent, new(conversationId), innerCancellationToken);

        var updates = new List<AgentResponseUpdate>();

        yield return new(new(conversationId, null), "start");

        await foreach (var update in agent.RunStreamingAsync(request.Message, session, cancellationToken: innerCancellationToken))
        {
            updates.Add(update);
            if (!string.IsNullOrEmpty(update.Text))
            {
                yield return new(new(null, update.Text), "delta");
            }
        }

        await store.SaveSessionAsync(agent, new(conversationId), session, innerCancellationToken);
        var response = updates.ToAgentResponse();

        yield return new(new(null, null, response.Usage?.TotalTokenCount), "metadata");
    }

    return TypedResults.ServerSentEvents(StreamAsync(cancellationToken));
})
.RequireAuthorization();

app.Run();

static async Task ConfigureDatabaseAsync(IServiceProvider serviceProvider)
{
    await using var scope = serviceProvider.CreateAsyncScope();

    var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await dbContext.Database.MigrateAsync();
}
