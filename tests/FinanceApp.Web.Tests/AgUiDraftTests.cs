using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FinanceApp.Web.Services.AgUi;
using FinanceApp.Web.Services.AgUi.Draft;
using AGUI.Client;
using Microsoft.AspNetCore.Components.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Tests;

/// <summary>
/// Step S3 (docs/AGUI_Migration_Progress.md): the /agui/draft pilot agent. A scripted <see cref="IChatClient"/> records
/// exactly what the model would receive; the real JwtBearer + AG-UI hosting pipeline runs around it. No real model.
/// </summary>
public sealed class AgUiDraftTests
{
    private const string AgUiKey = "agui-test-signing-key-agui-test-signing-key";
    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid UserB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");

    private sealed record ModelCall(List<ChatMessage> Messages, ChatOptions? Options);

    private sealed class RecordingChatClient : IChatClient
    {
        public ConcurrentQueue<ModelCall> Calls { get; } = new();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(new ModelCall(messages.ToList(), options));
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok") { MessageId = "m-" + Guid.NewGuid().ToString("N")[..6], ResponseId = "r" };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static WebApplicationFactory<Program> CreateFactory(IChatClient model, bool logModelInput = false)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Finance", "Host=unused;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("AUTO_MIGRATE", "false");
            builder.UseSetting("AgUi:SigningKey", AgUiKey);
            builder.UseSetting("AgUi:LogModelInput", logModelInput ? "true" : "false");
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IChatClient)).ToList())
                {
                    services.Remove(d);
                }
                services.AddSingleton<IChatClient>(model);

                // Registering the S6 chat store makes the AG-UI server ask an AgentIsolationKeyProvider on EVERY /agui
                // request, /agui/draft included. The real one looks the user up in the database, which these store-less
                // draft tests deliberately do not have (the real provider is exercised in AgUiChatTests).
                foreach (var d in services.Where(d => d.ServiceType == typeof(Microsoft.Agents.AI.Hosting.AgentIsolationKeyProvider)).ToList())
                {
                    services.Remove(d);
                }
                services.AddSingleton<Microsoft.Agents.AI.Hosting.AgentIsolationKeyProvider, ClaimOnlyIsolationKeyProvider>();
            });
        });

    private static string Mint(Guid userId)
    {
        var token = new JwtSecurityToken(
            AgUiAccessTokenIssuer.Issuer, AgUiAccessTokenIssuer.Audience,
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AgUiKey)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<HttpStatusCode> RunAsync(
        WebApplicationFactory<Program> factory, string? bearer, string userText, object? state, string? rawStateJson = null)
    {
        using var client = factory.CreateClient();
        var stateJson = rawStateJson ?? (state is null ? "null" : JsonSerializer.Serialize(state));
        var body = "{\"threadId\":\"t1\",\"runId\":\"r1\",\"messages\":[{\"id\":\"u1\",\"role\":\"user\",\"content\":"
            + JsonSerializer.Serialize(userText) + "}],\"state\":" + stateJson + ",\"tools\":[],\"context\":[],\"forwardedProps\":{}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/agui/draft")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead);
        await response.Content.ReadAsStringAsync();
        return response.StatusCode;
    }

    private static string Flatten(ModelCall call) => string.Join("\n", call.Messages.Select(m => m.Role + ": " + m.Text));

    [Fact]
    public async Task Draft_WithoutToken_Returns401_AndNeverCallsTheModel()
    {
        var model = new RecordingChatClient();
        await using var factory = CreateFactory(model);

        Assert.Equal(HttpStatusCode.Unauthorized, await RunAsync(factory, null, "hi", new { draft = new { amount = 1 } }));
        Assert.Empty(model.Calls);
    }

    [Fact]
    public async Task Draft_Endpoint_CarriesTheAgUiAuthorizationPolicy()
    {
        await using var factory = CreateFactory(new RecordingChatClient());
        _ = factory.CreateClient(); // starts the host

        var endpoints = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/agui/draft", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();

        Assert.NotEmpty(endpoints);
        foreach (var endpoint in endpoints)
        {
            var policies = endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()
                .Select(a => a.Policy).ToList();
            Assert.Contains(AgUiAccessTokenIssuer.Policy, policies);
        }
    }

    [Fact]
    public async Task Draft_ForwardsTheUsersFormToTheModel_AsLabelledData()
    {
        var model = new RecordingChatClient();
        await using var factory = CreateFactory(model);

        var status = await RunAsync(factory, Mint(UserA), "what is my amount?",
            new { draft = new { amount = 120, category = "Food", note = "lunch" } });

        Assert.Equal(HttpStatusCode.OK, status);
        var call = Assert.Single(model.Calls);
        var text = Flatten(call);
        Assert.Contains(DraftStateAgent.StatePrefix, text);
        Assert.Contains("\"amount\":120", text);
        Assert.Contains("\"category\":\"Food\"", text);
        // The user's own message stays last.
        Assert.Equal("what is my amount?", call.Messages[^1].Text);
    }

    [Fact]
    public async Task Draft_IgnoresAForgedUserIdInTheState()
    {
        var model = new RecordingChatClient();
        await using var factory = CreateFactory(model);
        var victim = Guid.NewGuid();

        // Raw JSON so both spellings of the id can sit side by side, at the top level and inside the draft.
        var forged = $"{{\"userId\":\"{victim}\",\"UserId\":\"{victim}\",\"draft\":{{\"amount\":5,\"category\":\"Fun\",\"note\":\"x\",\"userId\":\"{victim}\",\"UserId\":\"{victim}\"}}}}";
        await RunAsync(factory, Mint(UserA), "hi", null, forged);

        var text = Flatten(Assert.Single(model.Calls));
        Assert.DoesNotContain(victim.ToString(), text);
        Assert.DoesNotContain("userId", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"category\":\"Fun\"", text);
    }

    [Fact]
    public async Task Draft_OversizedState_IsDropped_AndTheRequestStillSucceeds()
    {
        var model = new RecordingChatClient();
        await using var factory = CreateFactory(model);

        var status = await RunAsync(factory, Mint(UserA), "hi",
            new { draft = new { amount = 1, category = "Food", note = new string('x', DraftSanitizer.MaxRawStateChars * 2) } });

        Assert.Equal(HttpStatusCode.OK, status);
        var text = Flatten(Assert.Single(model.Calls));
        Assert.DoesNotContain(DraftStateAgent.StatePrefix, text);
        Assert.DoesNotContain("xxxxxxxx", text);
    }

    [Theory]
    [InlineData("{\"draft\":\"not an object\"}")]
    [InlineData("{\"something\":\"else\"}")]
    [InlineData("[1,2,3]")]
    [InlineData("\"just a string\"")]
    [InlineData("null")]
    public async Task Draft_WrongShapedState_IsIgnored_AndTheRequestStillSucceeds(string rawState)
    {
        var model = new RecordingChatClient();
        await using var factory = CreateFactory(model);

        var status = await RunAsync(factory, Mint(UserA), "hi", null, rawState);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(DraftStateAgent.StatePrefix, Flatten(Assert.Single(model.Calls)));
    }

    [Fact]
    public async Task Draft_OffersSetFilterWithTheCategoryEnum_ServerSide()
    {
        var model = new RecordingChatClient();
        await using var factory = CreateFactory(model);

        await RunAsync(factory, Mint(UserA), "show transport", new { draft = new { amount = 0, category = "", note = "" } });

        var tools = Assert.Single(model.Calls).Options!.Tools!;
        var setFilter = Assert.Single(tools, t => t.Name == DraftTools.SetFilterName);
        var schema = ((AIFunctionDeclaration)setFilter).JsonSchema.GetRawText();
        foreach (var category in new[] { "Food", "Transport", "Fun" })
        {
            Assert.Contains($"\"{category}\"", schema);
        }
        Assert.Contains(tools, t => t.Name == DraftTools.UpdateDraftName);
    }

    [Fact]
    public async Task Draft_TwoUsersAtOnce_EachModelCallSeesOnlyThatRequestsForm()
    {
        var model = new RecordingChatClient();
        await using var factory = CreateFactory(model);

        var tasks = Enumerable.Range(0, 20).Select(i =>
        {
            var user = i % 2 == 0 ? UserA : UserB;
            var category = i % 2 == 0 ? "FoodA" : "FunB";
            return RunAsync(factory, Mint(user), $"msg-{i}", new { draft = new { amount = i, category, note = $"n{i}" } });
        }).ToArray();
        var statuses = await Task.WhenAll(tasks);

        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.Equal(20, model.Calls.Count);
        foreach (var call in model.Calls)
        {
            var text = Flatten(call);
            var i = int.Parse(call.Messages[^1].Text!.Replace("msg-", ""));
            Assert.Contains(i % 2 == 0 ? "FoodA" : "FunB", text);
            Assert.DoesNotContain(i % 2 == 0 ? "FunB" : "FoodA", text);
            Assert.Contains($"\"amount\":{i}", text);
        }
    }

    [Fact]
    public void Sanitizer_BoundsTextStripsControlCharsAndRejectsBadAmounts()
    {
        var cleaned = DraftSanitizer.Clean(new Draft
        {
            Amount = -5,
            Category = new string('c', 500),
            Note = "line1\nline2\u0000\u001b[31m" + new string('n', 500),
        });

        Assert.Equal(0, cleaned.Amount);
        Assert.Equal(DraftSanitizer.MaxCategoryChars, cleaned.Category.Length);
        Assert.Equal(DraftSanitizer.MaxNoteChars, cleaned.Note.Length);
        Assert.DoesNotContain('\n', cleaned.Note);
        Assert.DoesNotContain('\u0000', cleaned.Note);
        Assert.DoesNotContain('\u001b', cleaned.Note);
        Assert.Equal(0, DraftSanitizer.Clean(new Draft { Amount = 5_000_000_000m }).Amount);
    }

    [Fact]
    public void Sanitizer_ReadsCaseInsensitively_AndIgnoresExtraProperties()
    {
        using var doc = JsonDocument.Parse("{\"Draft\":{\"Amount\":12.5,\"CATEGORY\":\"Food\",\"note\":\"n\",\"userId\":\"x\"},\"userId\":\"y\"}");

        var draft = DraftSanitizer.TryRead(doc.RootElement);

        Assert.NotNull(draft);
        Assert.Equal(12.5m, draft.Amount);
        Assert.Equal("Food", draft.Category);
        Assert.Equal("n", draft.Note);
    }

    [Fact]
    public async Task ModelInputLogging_LogsShapeAndToolNames_NeverMessageTextOrArguments()
    {
        var logger = new ListLogger();
        var inner = new RecordingChatClient();
        using var client = new ModelInputLoggingChatClient(inner, logger);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "my secret salary is 99999"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "update_draft", new Dictionary<string, object?> { ["note"] = "hidden-arg" })]),
        };

        await foreach (var _ in client.GetStreamingResponseAsync(messages, new ChatOptions { Tools = [AIFunctionFactory.Create(DraftTools.UpdateDraft, "update_draft")] }))
        {
        }

        var logged = string.Join("\n", logger.Lines);
        Assert.Contains("update_draft", logged);
        Assert.Contains("messages=2", logged);
        Assert.DoesNotContain("99999", logged);
        Assert.DoesNotContain("hidden-arg", logged);
    }

    private sealed class FixedReplyClient(params ChatResponseUpdate[] updates) : IChatClient
    {
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in updates)
            {
                await Task.Yield();
                yield return update;
            }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async Task<List<string>> LogReplyAsync(params ChatResponseUpdate[] reply)
    {
        var logger = new ListLogger();
        using var client = new ModelInputLoggingChatClient(new FixedReplyClient(reply), logger);
        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
        }

        return logger.Lines;
    }

    [Fact]
    public async Task ModelOutputLogging_FlagsAToolCallWrittenAsText_WithoutLoggingItsContent()
    {
        var lines = await LogReplyAsync(new ChatResponseUpdate(ChatRole.Assistant,
            "<tool_call> <function=run_skill_script> <parameter=skillName> secret-skill </parameter>"));

        var logged = string.Join("\n", lines);
        Assert.Contains("[LLM-OUT] calls=[] textChars=", logged);
        Assert.Contains("plain text instead of a structured call", logged);
        Assert.DoesNotContain("secret-skill", logged);
        Assert.DoesNotContain("skillName", logged);
    }

    [Fact]
    public async Task ModelOutputLogging_RecordsRealToolCallsByName_AndDoesNotWarn()
    {
        var lines = await LogReplyAsync(
            new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("c1", "load_skill", new Dictionary<string, object?> { ["skillName"] = "hidden" })]),
            new ChatResponseUpdate(ChatRole.Assistant, "all good"));

        var logged = string.Join("\n", lines);
        Assert.Contains("[LLM-OUT] calls=[load_skill] textChars=8", logged);
        Assert.DoesNotContain("plain text", logged);
        Assert.DoesNotContain("hidden", logged);
        Assert.DoesNotContain("all good", logged);
    }

    // ---- frontend tool the way the Blazor AI docs show it (RegisterUIAction -> UIActionBlock), through the real endpoint

    /// <summary>The server-side model: first request it asks for set_filter, afterwards it answers in text. Records what it was sent.</summary>
    private sealed class FilterThenTextModel : IChatClient
    {
        public ConcurrentQueue<ModelCall> Calls { get; } = new();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(new ModelCall(messages.ToList(), options));
            await Task.Yield();
            var first = Calls.Count == 1;
            AIContent content = first
                ? new FunctionCallContent("call-ui-1", DraftTools.SetFilterName, new Dictionary<string, object?> { ["category"] = "Transport" })
                : new TextContent("Showing Transport.");
            yield return new ChatResponseUpdate(ChatRole.Assistant, [content]) { MessageId = "m-" + Calls.Count, ResponseId = "r" + Calls.Count };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CaptureBodies : DelegatingHandler
    {
        public ConcurrentQueue<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                Bodies.Enqueue(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task UiAction_SetFilter_RoundTripsThroughTheDraftEndpoint_AndShowsWhatTheClientSendsAsItsSchema()
    {
        var model = new FilterThenTextModel();
        var capture = new CaptureBodies();
        await using var factory = CreateFactory(model);
        using var http = factory.CreateDefaultClient(capture);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Mint(UserA));
        IChatClient chat = new AGUIChatClient(new AGUIChatClientOptions(http, "/agui/draft"));

        var ran = new List<string>();
        var setFilter = AIFunctionFactory.Create(
            (TxCategory category) => { ran.Add(category.ToString()); return "filter set to " + category; },
            DraftTools.SetFilterName, "Show only one category in the Transactions table.");
        using var agent = new UIAgent(chat, o =>
        {
            o.ChatOptions = new ChatOptions { ConversationId = "t-ui" };
            o.RegisterUIAction(setFilter);
        });
        using var context = new AgentContext(agent);

        // The turn waits for the page to run the action, so it is not awaited before InvokeAsync().
        var sending = context.SendMessageAsync("show my transport spending", CancellationToken.None);
        UIActionBlock? action = null;
        for (var i = 0; i < 200 && action is null; i++)
        {
            action = context.Turns.SelectMany(t => t.ResponseBlocks).OfType<UIActionBlock>().FirstOrDefault();
            await Task.Delay(25);
        }

        Assert.NotNull(action);
        Assert.Equal(DraftTools.SetFilterName, action.ToolName);
        await action.InvokeAsync(CancellationToken.None);
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(10))));

        Assert.Equal(["Transport"], ran);                                    // ran once, in the client, with the model's argument
        Assert.True(action.IsComplete);

        var calls = model.Calls.ToList();
        Assert.Equal(2, calls.Count);                                        // the request, then the follow-up with the result
        var result = calls[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.Equal("call-ui-1", result.CallId);
        Assert.Contains("filter set to Transport", result.Result?.ToString());

        // What the client put in each request's "tools": the facts that decide whether the server still has to declare the schema.
        var bodies = capture.Bodies.ToList();
        var shape = string.Join("\n", bodies.Select((b, i) => $"request {i + 1}: tools={ToolsJson(b)}"));
        Assert.True(bodies.Count >= 2, shape);
        foreach (var body in bodies)
        {
            Assert.Contains(DraftTools.SetFilterName, ToolsJson(body), StringComparison.Ordinal);
        }

        // The client sends the full schema (with the enum) on BOTH requests.
        foreach (var body in bodies)
        {
            Assert.Contains("\"enum\"", ToolsJson(body), StringComparison.Ordinal);
        }

        // Measured, not assumed: on the follow-up request the model is also offered an EMPTY copy of set_filter
        // ({"type":"object","properties":{}}) next to the full one, and the server-side declaration is what keeps the enum visible.
        // So on every request at least one set_filter the model sees carries the category enum.
        foreach (var call in calls)
        {
            Assert.Contains(call.Options!.Tools!, t => t.Name == DraftTools.SetFilterName
                && t is AIFunctionDeclaration d && d.JsonSchema.GetRawText().Contains("\"Transport\"", StringComparison.Ordinal));
        }
    }

    private static string ToolsJson(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("tools", out var tools) ? tools.GetRawText() : "(none)";
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}

internal sealed class ClaimOnlyIsolationKeyProvider(Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) : Microsoft.Agents.AI.Hosting.AgentIsolationKeyProvider
{
    public override ValueTask<string?> GetIsolationKeyAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<string?>(accessor.HttpContext?.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
}
