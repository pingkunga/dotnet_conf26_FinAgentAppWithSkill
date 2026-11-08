using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using FinanceApp.Core.Abstractions;
using FinanceApp.Web.Services.AgUi;
using Markdig;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Tests;

/// <summary>
/// Step S4 (docs/AGUI_Migration_Progress.md): /agui/chat serves the read-only skills through the real hosted
/// pipeline. A scripted <see cref="IChatClient"/> plays the model; the skill tool calls must appear on the wire
/// with their exact names (CLAUDE.md: judge a skill by FunctionCallContent, not by the prose).
/// </summary>
public sealed class AgUiChatTests
{
    private const string AgUiKey = "agui-test-signing-key-agui-test-signing-key";

    private sealed class FakeRates : IExchangeRateService
    {
        public Task<decimal?> GetRateAsync(string fromCurrency, string toCurrency, CancellationToken cancellationToken = default)
            => Task.FromResult<decimal?>(fromCurrency == "USD" && toCurrency == "THB" ? 35m : null);
    }

    /// <summary>Plays: load_skill, then a script/resource step, then final text. Records what it was offered.</summary>
    private sealed class ScriptedModel(params Func<List<FunctionResultContent>, ChatResponseUpdate>[] steps) : IChatClient
    {
        public ConcurrentQueue<List<string>> OfferedTools { get; } = new();
        public ConcurrentQueue<string> Instructions { get; } = new();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            OfferedTools.Enqueue((options?.Tools ?? []).Select(t => t.Name).ToList());
            Instructions.Enqueue(options?.Instructions ?? "");
            var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
            await Task.Yield();
            var index = Math.Min(results.Count, steps.Length - 1);
            yield return steps[index](results);
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static ChatResponseUpdate Call(string callId, string tool, Dictionary<string, object?> args)
        => new(ChatRole.Assistant, [new FunctionCallContent(callId, tool, args)]) { MessageId = "m-" + callId, ResponseId = "r" };

    private static ChatResponseUpdate Text(string text)
        => new(ChatRole.Assistant, text) { MessageId = "m-text", ResponseId = "r" };

    private static WebApplicationFactory<Program> CreateFactory(IChatClient model)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Finance", "Host=unused;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("AUTO_MIGRATE", "false");
            builder.UseSetting("AgUi:SigningKey", AgUiKey);
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IChatClient) || d.ServiceType == typeof(IExchangeRateService)).ToList())
                {
                    services.Remove(d);
                }
                services.AddSingleton(model);
                services.AddSingleton<IExchangeRateService, FakeRates>();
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

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(
        WebApplicationFactory<Program> factory, string? bearer, string userText)
    {
        using var client = factory.CreateClient();
        var body = "{\"threadId\":\"t1\",\"runId\":\"r1\",\"messages\":[{\"id\":\"u1\",\"role\":\"user\",\"content\":"
            + System.Text.Json.JsonSerializer.Serialize(userText) + "}],\"state\":null,\"tools\":[],\"context\":[],\"forwardedProps\":{}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/agui/chat")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Chat_WithoutToken_Returns401_AndNeverCallsTheModel()
    {
        var model = new ScriptedModel(_ => Text("hi"));
        await using var factory = CreateFactory(model);

        var (status, _) = await PostAsync(factory, null, "convert 100 USD to THB");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Empty(model.OfferedTools);
    }

    [Fact]
    public async Task Chat_ExchangeRateSkill_ToolCallsReachTheWire_WithExactNames_AndTheRealScriptRuns()
    {
        var model = new ScriptedModel(
            _ => Call("c1", AgentSkillsProvider.LoadSkillToolName, new() { ["skillName"] = "exchange-rates" }),
            _ => Call("c2", AgentSkillsProvider.RunSkillScriptToolName, new()
            {
                ["skillName"] = "exchange-rates",
                ["scriptName"] = "convert_amount",
                ["arguments"] = new Dictionary<string, object?> { ["amount"] = 100, ["fromCurrency"] = "USD", ["toCurrency"] = "THB" },
            }),
            results => Text("done: " + results[^1].Result));
        await using var factory = CreateFactory(model);

        var (status, body) = await PostAsync(factory, Mint(Guid.NewGuid()), "convert 100 USD to THB");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(AgentSkillsProvider.LoadSkillToolName, body);
        Assert.Contains(AgentSkillsProvider.RunSkillScriptToolName, body);
        // The real ExchangeRateSkill ran against the fake rate: 100 USD * 35 = 3,500 THB.
        Assert.Contains("3,500", body.Replace("\\u0E3F", "").Replace("฿", ""));
    }

    [Fact]
    public async Task Chat_SavingsGoalsGuidance_LoadSkillAndReadResource_ReachTheWire()
    {
        var model = new ScriptedModel(
            _ => Call("c1", AgentSkillsProvider.LoadSkillToolName, new() { ["skillName"] = "savings-goals" }),
            _ => Call("c2", AgentSkillsProvider.ReadSkillResourceToolName, new() { ["skillName"] = "savings-goals", ["resourceName"] = "references/fifty-thirty-twenty.md" }),
            results => Text("done"));
        await using var factory = CreateFactory(model);

        var (status, body) = await PostAsync(factory, Mint(Guid.NewGuid()), "how should I plan to save for a car?");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(AgentSkillsProvider.LoadSkillToolName, body);
        Assert.Contains(AgentSkillsProvider.ReadSkillResourceToolName, body);
        // The skill's real reference text came back (not an error).
        Assert.Contains("50", body);
        Assert.DoesNotContain("not found", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Chat_OffersOnlyTheSafeSkills_AndNoPerUserOrApprovalGatedOnes()
    {
        var model = new ScriptedModel(_ => Text("hi"));
        await using var factory = CreateFactory(model);

        await PostAsync(factory, Mint(Guid.NewGuid()), "what can you do?");

        var tools = Assert.Single(model.OfferedTools);
        Assert.Contains(AgentSkillsProvider.LoadSkillToolName, tools);
        var text = string.Join("\n", model.Instructions);
        Assert.Contains("exchange-rates", text);
        Assert.Contains("savings-goals", text);
        // Not wired in S4: per-user budgeting, the subprocess calculator, receipts.
        Assert.DoesNotContain("budget", text.Replace("budgets", ""), StringComparison.OrdinalIgnoreCase);
        // The savings-goals text itself points at savings-calculator, which is not wired here, so the agent is told so.
        Assert.Contains("savings-calculator skill for exact projections: it is NOT available", text);
        Assert.DoesNotContain("receipt-ocr", text);
    }

    [Fact]
    public async Task Chat_ConcurrentUsers_AllGetTheirOwnCompleteRun()
    {
        var model = new ScriptedModel(
            _ => Call("c1", AgentSkillsProvider.LoadSkillToolName, new() { ["skillName"] = "exchange-rates" }),
            _ => Text("finished"));
        await using var factory = CreateFactory(model);

        var runs = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => PostAsync(factory, Mint(Guid.NewGuid()), "hi")));

        Assert.All(runs, r =>
        {
            Assert.Equal(HttpStatusCode.OK, r.Status);
            Assert.Contains("finished", r.Body);
        });
    }

    [Fact]
    public void Markdown_WithHtmlDisabled_DoesNotLetAScriptTagThrough()
    {
        // Same pipeline as AguiChat.razor / AguiDraft.razor. DisableHtml() is what makes this safe.
        var pipeline = new Markdig.MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();

        var html = Markdig.Markdown.ToHtml("hello <script>alert(1)</script> <img src=x onerror=alert(1)> **bold**", pipeline);

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<strong>bold</strong>", html);
    }
}
