using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using AGUI.Client;
using FinanceApp.Core;
using FinanceApp.Core.Abstractions;
using FinanceApp.Core.Entities;
using FinanceApp.Web.Services.AgUi;
using FinanceApp.Web.Services.AgUi.Chat;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Components.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Tests;

/// <summary>
/// Steps S4 + S6 (docs/AGUI_Migration_Progress.md): /agui/chat as a hosted agent with a per-user session store, driven
/// through the real pipeline (JwtBearer, AG-UI server, store, Harness approval, real BudgetSkill over EF InMemory) by the
/// real <see cref="AGUIChatClient"/>. A scripted <see cref="IChatClient"/> plays the model. The known failure mode of this
/// stack is SILENT (run ends "ok" with nothing done), so tests assert database rows and the approval request, not only
/// "no error".
/// </summary>
public sealed class AgUiChatTests
{
    private const string AgUiKey = "agui-test-signing-key-agui-test-signing-key";
    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid UserB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");

    private sealed class FakeRates : IExchangeRateService
    {
        public Task<decimal?> GetRateAsync(string fromCurrency, string toCurrency, CancellationToken cancellationToken = default)
            => Task.FromResult<decimal?>(fromCurrency == "USD" && toCurrency == "THB" ? 35m : null);
    }

    /// <summary>step(callsSoFarThisTurn, userText) decides what the "model" says. Records what it was offered and saw.</summary>
    private sealed class TurnModel(Func<int, string, ChatResponseUpdate> step) : IChatClient
    {
        public ConcurrentQueue<List<string>> OfferedTools { get; } = new();
        public ConcurrentQueue<string> Instructions { get; } = new();
        public ConcurrentQueue<int> UserTextCounts { get; } = new();

        /// <summary>Everything the model was sent, one entry per call (role: text lines), to check what reached it.</summary>
        public ConcurrentQueue<string> Seen { get; } = new();

        /// <summary>A model can only call tools it was offered: with none offered it answers in text.</summary>
        public bool OnlyCallsOfferedTools { get; init; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            OfferedTools.Enqueue((options?.Tools ?? []).Select(t => t.Name).ToList());
            Instructions.Enqueue(options?.Instructions ?? "");
            var list = messages.ToList();
            Seen.Enqueue(string.Join("\n", list.Select(m => m.Role + ": " + m.Text)));
            var lastUser = list.FindLastIndex(m => m.Role == ChatRole.User && m.Contents.OfType<TextContent>().Any());
            UserTextCounts.Enqueue(list.Count(m => m.Role == ChatRole.User && m.Contents.OfType<TextContent>().Any()));
            var text = lastUser < 0 ? "" : list[lastUser].Text ?? "";
            var results = list.Skip(Math.Max(0, lastUser) + 1).SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count();
            await Task.Yield();
            yield return OnlyCallsOfferedTools && (options?.Tools?.Count ?? 0) == 0
                ? new ChatResponseUpdate(ChatRole.Assistant, "I did not do that.") { MessageId = "mt" + Guid.NewGuid().ToString("N")[..8], ResponseId = "rt" }
                : step(results, text);
        }

        /// <summary>What the vision call made by the read_receipt tool (a non-streaming call with an image) answers. Null: that call is not expected.</summary>
        public string? VisionJson { get; init; }

        /// <summary>One entry per vision call: true when it carried an image.</summary>
        public ConcurrentQueue<bool> VisionCalls { get; } = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (VisionJson is null)
            {
                throw new NotSupportedException();
            }

            VisionCalls.Enqueue(messages.Any(m => m.Contents.OfType<DataContent>().Any()));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, VisionJson)));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static ChatResponseUpdate Call(string tool, Dictionary<string, object?> args)
    {
        var id = "c" + Guid.NewGuid().ToString("N")[..8];
        return new(ChatRole.Assistant, [new FunctionCallContent(id, tool, args)]) { MessageId = "m" + id, ResponseId = "r" + id };
    }

    private static ChatResponseUpdate Text(string text)
        => new(ChatRole.Assistant, text) { MessageId = "m" + Guid.NewGuid().ToString("N")[..8], ResponseId = "r" };

    private static ChatResponseUpdate Load(string skill) => Call(AgentSkillsProvider.LoadSkillToolName, new() { ["skillName"] = skill });

    private static ChatResponseUpdate RunScript(string skill, string script, Dictionary<string, object?> args, Dictionary<string, object?>? extra = null)
    {
        var a = new Dictionary<string, object?> { ["skillName"] = skill, ["scriptName"] = script, ["arguments"] = args };
        foreach (var (k, v) in extra ?? []) { a[k] = v; }
        return Call(AgentSkillsProvider.RunSkillScriptToolName, a);
    }

    /// <summary>"write TEXT" => load budgeting, add_transaction, summary. Anything else => plain text.</summary>
    private static ChatResponseUpdate WriteScript(int calls, string text, Dictionary<string, object?>? extraTopLevel = null)
        => !text.StartsWith("write ", StringComparison.Ordinal) ? Text("ok")
         : calls == 0 ? Load("budgeting")
         : calls == 1 ? RunScript("budgeting", "add_transaction",
             new() { ["amount"] = 12.5, ["categoryName"] = "Groceries", ["description"] = text[6..], ["occurredOn"] = null }, extraTopLevel)
         : Text("finished");

    private sealed class Host : IAsyncDisposable
    {
        public WebApplicationFactory<Program> Factory { get; }
        public TurnModel Model { get; }

        public Host(TurnModel model)
        {
            Model = model;
            var dbName = Guid.NewGuid().ToString();
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("ConnectionStrings:Finance", "Host=unused;Database=unused;Username=unused;Password=unused");
                builder.UseSetting("AUTO_MIGRATE", "false");
                builder.UseSetting("AgUi:SigningKey", AgUiKey);
                builder.UseSetting("AI:SUPPORTS_VISION", "true");   // the read_receipt tool's vision path (the fake model answers it)
                builder.ConfigureTestServices(services =>
                {
                    var stale = services.Where(d => d.ServiceType.IsGenericType
                        && d.ServiceType.GenericTypeArguments.Contains(typeof(FinanceDbContext))
                        && (d.ServiceType.Name.StartsWith("DbContextOptions", StringComparison.Ordinal)
                            || d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration", StringComparison.Ordinal))).ToList();
                    foreach (var d in stale) { services.Remove(d); }
                    services.AddDbContext<FinanceDbContext>(o => o.UseInMemoryDatabase(dbName));

                    foreach (var d in services.Where(d => d.ServiceType == typeof(IChatClient) || d.ServiceType == typeof(IExchangeRateService)).ToList())
                    {
                        services.Remove(d);
                    }
                    services.AddSingleton<IChatClient>(model);
                    services.AddSingleton<IExchangeRateService, FakeRates>();
                });
            });
        }

        public async Task SeedAsync(bool aAutoWrites = false, bool bAutoWrites = true)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new ApplicationUser { Id = UserA, UserName = "a@test", NormalizedUserName = "A@TEST", Email = "a@test", AutoApproveWrites = aAutoWrites, AutoApproveExecuteScript = true, PreferredCurrency = "USD" });
            db.Users.Add(new ApplicationUser { Id = UserB, UserName = "b@test", NormalizedUserName = "B@TEST", Email = "b@test", AutoApproveWrites = bAutoWrites, AutoApproveExecuteScript = true, PreferredCurrency = "USD" });
            await db.SaveChangesAsync();
        }

        public async Task SetAutoWritesAsync(Guid user, bool value)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            (await db.Users.FirstAsync(u => u.Id == user)).AutoApproveWrites = value;
            await db.SaveChangesAsync();
        }

        public async Task<List<Transaction>> RowsAsync()
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            return await db.Transactions.IgnoreQueryFilters().ToListAsync();
        }

        public async Task<Guid> SeedReceiptAsync(Guid user)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            var receipt = new Receipt { Id = Guid.NewGuid(), UserId = user, ImageBytes = [1, 2, 3], ContentType = "image/jpeg", UploadedAtUtc = DateTime.UtcNow };
            db.Receipts.Add(receipt);
            await db.SaveChangesAsync();
            return receipt.Id;
        }

        public async Task<List<Receipt>> ReceiptsAsync()
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            return await db.Receipts.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        }

        /// <summary>What the page does on Accept: record the reviewed values as this user (a context bound to the user, like the page's own).</summary>
        public async Task<FinanceApp.Skills.ReceiptOcr.ReceiptCommitResult> CommitReceiptAsync(Guid user, Guid receiptId, FinanceApp.Skills.ReceiptOcr.ReceiptProposal fields)
        {
            using var scope = Factory.Services.CreateScope();
            var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<FinanceDbContext>>();
            await using var db = new FinanceDbContext(options, new FixedCurrentUserAccessor(user));
            return await FinanceApp.Skills.ReceiptOcr.ReceiptCommit.CommitAsync(db, user, receiptId, fields);
        }

        public async Task SeedTransactionAsync(Guid user, string description)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            db.Transactions.Add(new Transaction
            {
                Id = Guid.NewGuid(), UserId = user, CategoryId = SeedData.GroceriesCategoryId, Amount = 5, Currency = "USD",
                OccurredOn = DateOnly.FromDateTime(DateTime.UtcNow), Description = description, Source = TransactionSource.Manual, CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedBudgetAsync(Guid user, Guid categoryId, decimal limit)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            var today = DateTime.Now;   // BudgetSkill uses the server's local date
            db.Budgets.Add(new Budget { Id = Guid.NewGuid(), UserId = user, CategoryId = categoryId, PeriodMonth = new DateOnly(today.Year, today.Month, 1), LimitAmount = limit });
            await db.SaveChangesAsync();
        }

        public Session Session(Guid? user, string thread, bool trim = true) => new(this, user, thread, trim);

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private static string Mint(Guid userId)
    {
        var token = new JwtSecurityToken(AgUiAccessTokenIssuer.Issuer, AgUiAccessTokenIssuer.Audience,
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AgUiKey)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// <summary>One user's conversation, driven by the real AG-UI client. History is kept like UIAgent does.</summary>
    private sealed class Session : IDisposable
    {
        private readonly HttpClient _http;
        private IChatClient _raw = default!;
        private readonly bool _trim;
        private IChatClient? _client;
        private readonly string _thread;
        public List<ChatMessage> History { get; } = [];

        /// <summary>Tools the page declares to the server (what a frontend tool is on the wire). None by default.</summary>
        public IList<AITool>? ClientTools { get; set; }

        /// <summary>Put <see cref="HiddenApprovalChatClient"/> over the AG-UI client (what /agui-chat-advance does). Set before the first call.</summary>
        public bool RecoverHiddenApprovals { get; set; }

        /// <summary>Which AG-UI endpoint to talk to. Set before the first call.</summary>
        public string Endpoint { get; set; } = "/agui/chat";

        /// <summary>The shared form the page sends with each request (client state). Null sends none.</summary>
        public object? State { get; set; }

        public Session(Host host, Guid? user, string thread, bool trim)
        {
            _http = host.Factory.CreateClient();
            if (user is { } u) { _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Mint(u)); }
            _trim = trim;
            _thread = thread;
        }

        private IChatClient Client()
        {
            if (_client is null)
            {
                _raw = new AGUIChatClient(new AGUIChatClientOptions(_http, Endpoint));
                IChatClient c = RecoverHiddenApprovals ? new HiddenApprovalChatClient(_raw) : _raw;
                _client = _trim ? new NewMessagesOnlyChatClient(c) : c;
            }

            return _client;
        }

        public record Turn(List<ChatResponseUpdate> Updates, string? Error)
        {
            public ToolApprovalRequestContent? Approval => Updates.SelectMany(u => u.Contents).OfType<ToolApprovalRequestContent>().FirstOrDefault();
            public string Text => string.Concat(Updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
            public string Results => string.Concat(Updates.SelectMany(u => u.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()));
            public bool Ok => Error is null;

            /// <summary>The shared-state snapshots the server sent (STATE_SNAPSHOT), as JSON text.</summary>
            public List<string> Snapshots => [.. Updates.Select(u => u.RawRepresentation).OfType<AGUI.Abstractions.StateSnapshotEvent>().Select(s => s.Snapshot.GetRawText())];

            /// <summary>The state deltas (STATE_DELTA, RFC 6902 patches) the server sent, as JSON text, in order.</summary>
            public List<string> Deltas => [.. Updates.Select(u => u.RawRepresentation).OfType<AGUI.Abstractions.StateDeltaEvent>().Select(d => d.Delta.GetRawText())];
        }

        public Task<Turn> SendAsync(string text) => RunAsync(new ChatMessage(ChatRole.User, text));

        public Task<Turn> RespondAsync(ToolApprovalRequestContent request, bool approved) =>
            RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(approved)]));

        public Task<Turn> RespondRawAsync(ToolApprovalResponseContent response) => RunAsync(new ChatMessage(ChatRole.User, [response]));

        private async Task<Turn> RunAsync(ChatMessage message)
        {
            History.Add(message);
            var updates = new List<ChatResponseUpdate>();
            string? error = null;
            try
            {
                var options = new ChatOptions { ConversationId = _thread, Tools = ClientTools };
                if (State is not null)
                {
                    var state = System.Text.Json.JsonSerializer.SerializeToElement(State);
                    options.RawRepresentationFactory = _ => new AGUI.Abstractions.RunAgentInput { ThreadId = _thread, State = state };
                }

                await foreach (var u in Client().GetStreamingResponseAsync(History, options))
                {
                    updates.Add(u);
                    var err = u.Contents.OfType<ErrorContent>().FirstOrDefault();
                    if (err is not null) { error ??= err.Message; }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            // Like UIAgent: the assistant's response (including the approval request) joins the local history.
            History.AddRange(updates.ToChatResponse().Messages);
            return new Turn(updates, error);
        }

        public void Dispose() => _http.Dispose();
    }

    // ---------------- S4 behaviour that must survive the move to the hosted agent ----------------

    [Fact]
    public async Task Chat_WithoutToken_IsRefused_AndNeverCallsTheModel()
    {
        var model = new TurnModel((_, _) => Text("hi"));
        await using var host = new Host(model);
        await host.SeedAsync();
        using var session = host.Session(null, "t1");

        var turn = await session.SendAsync("hello");

        Assert.False(turn.Ok);
        Assert.Empty(model.OfferedTools);
    }

    [Fact]
    public async Task Chat_ValidTokenForAnUnknownUser_IsRefused_AndNeverCallsTheModel()
    {
        var model = new TurnModel((_, _) => Text("hi"));
        await using var host = new Host(model);
        await host.SeedAsync();
        using var session = host.Session(Guid.NewGuid(), "t1");

        var turn = await session.SendAsync("hello");

        Assert.False(turn.Ok);
        Assert.Empty(model.OfferedTools);
    }

    [Fact]
    public async Task Chat_ExchangeRateSkill_RunsTheRealScript()
    {
        var model = new TurnModel((calls, _) => calls == 0 ? Load("exchange-rates")
            : calls == 1 ? RunScript("exchange-rates", "convert_amount", new() { ["amount"] = 100, ["fromCurrency"] = "USD", ["toCurrency"] = "THB" })
            : Text("done"));
        await using var host = new Host(model);
        await host.SeedAsync();
        using var session = host.Session(UserA, "t1");

        var turn = await session.SendAsync("convert 100 USD to THB");

        Assert.True(turn.Ok, turn.Error);
        Assert.Contains("3,500", turn.Results.Replace("฿", ""));
    }

    [Fact]
    public async Task Chat_SavingsGoalsGuidance_ReadsTheRealReference()
    {
        var model = new TurnModel((calls, _) => calls == 0 ? Load("savings-goals")
            : calls == 1 ? Call(AgentSkillsProvider.ReadSkillResourceToolName, new() { ["skillName"] = "savings-goals", ["resourceName"] = "references/fifty-thirty-twenty.md" })
            : Text("done"));
        await using var host = new Host(model);
        await host.SeedAsync();
        using var session = host.Session(UserA, "t1");

        var turn = await session.SendAsync("how should I plan to save for a car?");

        Assert.True(turn.Ok, turn.Error);
        Assert.Contains("50", turn.Results);
        Assert.DoesNotContain("not found", turn.Results, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Chat_Instructions_DescribeWhatIsAvailableNow()
    {
        var model = new TurnModel((_, _) => Text("hi"));
        await using var host = new Host(model);
        await host.SeedAsync();
        using var session = host.Session(UserA, "t1");

        await session.SendAsync("what can you do?");

        var text = string.Join("\n", model.Instructions);
        Assert.Contains("budgeting", text);
        Assert.Contains("savings-calculator", text);
        Assert.DoesNotContain("receipt-ocr", text);
        Assert.Contains(AgentSkillsProvider.LoadSkillToolName, Assert.Single(model.OfferedTools));
    }

    // ---------------- S6: approval, per-user writes, isolation ----------------

    [Fact]
    public async Task Write_WhenAutoApproveIsOff_WaitsForApproval_ThenWritesExactlyOneRowForTheCaller()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var first = await a.SendAsync("write milk");

        Assert.True(first.Ok, first.Error);
        Assert.NotNull(first.Approval);                 // the interrupt reached the client
        Assert.Empty(await host.RowsAsync());           // and nothing was written yet

        var second = await a.RespondAsync(first.Approval!, approved: true);

        Assert.True(second.Ok, second.Error);
        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserA, row.UserId);
        Assert.Equal("milk", row.Description);
        Assert.Equal(TransactionSource.Agent, row.Source);
    }

    [Fact]
    public async Task Write_AfterApproval_TheClientGetsTheCallAgainTogetherWithItsResult()
    {
        // What a card on the page can rely on: where the result of an approved call shows up (the same call id, in the resumed stream).
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var first = await a.SendAsync("write milk");
        var requested = Assert.IsAssignableFrom<FunctionCallContent>(first.Approval!.ToolCall);
        var second = await a.RespondAsync(first.Approval!, approved: true);

        var contents = second.Updates.SelectMany(u => u.Contents).ToList();
        var shape = string.Join(" | ", contents.Select(c => c switch
        {
            FunctionCallContent f => $"call {f.CallId}/{f.Name}",
            FunctionResultContent r => $"result {r.CallId}",
            TextContent => "text",
            _ => c.GetType().Name,
        }));

        Assert.True(second.Ok, second.Error);
        Assert.True(contents.OfType<FunctionResultContent>().Any(r => r.CallId == requested.CallId), $"requested call id {requested.CallId}; resumed stream: {shape}");
        Assert.True(contents.OfType<FunctionCallContent>().Any(f => f.CallId == requested.CallId), $"requested call id {requested.CallId}; resumed stream: {shape}");
    }

    // ---------------- /agui-chat-advance: a page-declared tool must not silence the approval card ----------------

    private static IList<AITool> PageTools() => [AIFunctionFactory.Create((string category) => "ok", "set_filter", "Show one category.")];

    [Fact]
    public async Task Write_WithAFrontendToolDeclared_WithoutTheShim_TheApprovalNeverReachesTheClient_AndNothingIsWritten()
    {
        // Measured 2026-11-11 on the real pipeline: the request arrives as a plain tool call and the run ends "success".
        // The write is held back (safe but silent). Pins the behaviour HiddenApprovalChatClient works around.
        var model = new TurnModel((c, t) => WriteScript(c, t));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.ClientTools = PageTools();

        var first = await a.SendAsync("write milk");

        var calls = first.Updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Select(c => c.Name).ToList();
        Assert.True(first.Ok, first.Error);
        Assert.Null(first.Approval);
        Assert.Contains(AgentSkillsProvider.RunSkillScriptToolName, calls);
        Assert.Empty(await host.RowsAsync());
        Assert.Contains("set_filter", Assert.Single(model.OfferedTools.Take(1)));   // the client tool was offered to the model too
    }

    [Fact]
    public async Task Shim_WithAFrontendToolDeclared_TheApprovalArrivesAsAnApprovalRequest_AndNothingIsWrittenYet()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.ClientTools = PageTools();
        a.RecoverHiddenApprovals = true;

        var first = await a.SendAsync("write milk");

        Assert.True(first.Ok, first.Error);
        var request = Assert.IsType<FunctionCallContent>(first.Approval!.ToolCall);
        Assert.Equal(AgentSkillsProvider.RunSkillScriptToolName, request.Name);
        Assert.False(string.IsNullOrEmpty(first.Approval.RequestId));
        Assert.Empty(await host.RowsAsync());
    }

    [Fact]
    public async Task Shim_Approve_RunsTheHeldCallForTheCaller()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.ClientTools = PageTools();
        a.RecoverHiddenApprovals = true;

        var first = await a.SendAsync("write milk");
        var second = await a.RespondAsync(first.Approval!, approved: true);

        Assert.True(second.Ok, second.Error);
        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserA, row.UserId);
        Assert.Equal("milk", row.Description);
        Assert.Contains("Added", second.Results, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shim_Reject_WritesNothing_AndTheThreadStillWorks()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.ClientTools = PageTools();
        a.RecoverHiddenApprovals = true;

        var first = await a.SendAsync("write milk");
        var rejected = await a.RespondAsync(first.Approval!, approved: false);
        var followUp = await a.SendAsync("thanks");

        Assert.True(rejected.Ok, rejected.Error);
        Assert.Contains("rejected", rejected.Results, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await host.RowsAsync());
        Assert.True(followUp.Ok, followUp.Error);
    }

    [Fact]
    public async Task Shim_AnotherUserCannotResumeSomeoneElsesRecoveredRequest_AndTheOwnerStillCan()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "shared-thread");
        a.ClientTools = PageTools();
        a.RecoverHiddenApprovals = true;
        var first = await a.SendAsync("write milk");
        Assert.NotNull(first.Approval);

        using var b = host.Session(UserB, "shared-thread");
        b.ClientTools = PageTools();
        b.RecoverHiddenApprovals = true;
        await b.RespondAsync(first.Approval!, approved: true);

        Assert.Empty(await host.RowsAsync());

        var owner = await a.RespondAsync(first.Approval!, approved: true);
        Assert.True(owner.Ok, owner.Error);
        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserA, row.UserId);
    }

    [Fact]
    public async Task Shim_TamperedArgumentsInTheResume_AreIgnored_TheHeldCallRuns()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.ClientTools = PageTools();
        a.RecoverHiddenApprovals = true;
        var first = await a.SendAsync("write original");
        var request = first.Approval!;

        var original = (FunctionCallContent)request.ToolCall;
        var tampered = new FunctionCallContent(original.CallId, original.Name, new Dictionary<string, object?>
        {
            ["skillName"] = "budgeting", ["scriptName"] = "add_transaction",
            ["arguments"] = new Dictionary<string, object?> { ["amount"] = 9999, ["categoryName"] = "Groceries", ["description"] = "pwned", ["occurredOn"] = null },
        });
        await a.RespondRawAsync(new ToolApprovalResponseContent(request.RequestId, true, tampered));

        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal("original", row.Description);
        Assert.Equal(12.5m, row.Amount);
    }

    [Fact]
    public async Task Shim_WithoutAFrontendTool_ChangesNothing_TheRealRequestStillWorks()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.RecoverHiddenApprovals = true;

        var first = await a.SendAsync("write milk");
        Assert.NotNull(first.Approval);
        Assert.Empty(await host.RowsAsync());

        await a.RespondAsync(first.Approval!, approved: true);
        Assert.Single(await host.RowsAsync());
    }

    [Fact]
    public async Task Shim_WhenTheUserTurnsOnAutoApprove_NoRequestIsShown_AndTheWriteHappens()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: true);
        using var a = host.Session(UserA, "tA");
        a.ClientTools = PageTools();
        a.RecoverHiddenApprovals = true;

        var turn = await a.SendAsync("write milk");

        Assert.Null(turn.Approval);
        Assert.Single(await host.RowsAsync());
    }

    [Fact]
    public void Shim_LeavesAnUpdateAloneWhenItHasNoReadableRequest()
    {
        var call = new FunctionCallContent("c1", "run_skill_script");
        var update = new ChatResponseUpdate(ChatRole.Assistant, [call]) { RawRepresentation = new { type = "TOOL_CALL_END", rawEvent = "not an object" } };

        var result = HiddenApprovalChatClient.Restore(update);

        Assert.Same(call, Assert.Single(result.Contents));
    }

    // ---------------- the real UIAgent / AgentContext over the shim (what /agui-chat-advance builds) ----------------

    private static (UIAgent Agent, HttpClient Http, List<string> Filters) AdvanceAgent(Host host, Guid user, string thread)
    {
        var http = host.Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Mint(user));
        IChatClient client = new NewMessagesOnlyChatClient(new HiddenApprovalChatClient(
            new AGUIChatClient(new AGUIChatClientOptions(http, "/agui/chat"))));
        var filters = new List<string>();
        var setFilter = AIFunctionFactory.Create((string category) => { filters.Add(category); return $"filter set to {category}"; }, "set_filter", "Show one category.");
        var agent = new UIAgent(client, options =>
        {
            options.ChatOptions = new ChatOptions { ConversationId = thread };
            options.AddBlockHandler(new SkillCardHandler([]));
            options.RegisterUIAction(setFilter);
        });
        return (agent, http, filters);
    }

    private static async Task<T?> WaitForBlock<T>(AgentContext context) where T : ContentBlock
    {
        for (var i = 0; i < 200; i++)
        {
            var found = context.Turns.SelectMany(t => t.ResponseBlocks).OfType<T>().FirstOrDefault();
            if (found is not null) { return found; }
            await Task.Delay(20);
        }

        return null;
    }

    [Fact]
    public async Task UIAgent_WithAUIActionRegistered_TheRecoveredRequestBecomesAnApprovalBlock_AndApproveWritesOneRow()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        var (agent, http, _) = AdvanceAgent(host, UserA, "tA");
        using var _1 = http;
        using var _2 = agent;
        using var context = new AgentContext(agent);

        var sending = context.SendMessageAsync("write milk", CancellationToken.None);
        var approval = await WaitForBlock<FunctionApprovalBlock>(context);

        Assert.NotNull(approval);
        Assert.Equal(ApprovalStatus.Pending, approval.Status);
        Assert.Empty(await host.RowsAsync());

        approval.Approve();
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(15))));
        await sending;

        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserA, row.UserId);
        Assert.Equal("milk", row.Description);
    }

    [Fact]
    public async Task UIAgent_WithAUIActionRegistered_RejectWritesNothing()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        var (agent, http, _) = AdvanceAgent(host, UserA, "tA");
        using var _1 = http;
        using var _2 = agent;
        using var context = new AgentContext(agent);

        var sending = context.SendMessageAsync("write milk", CancellationToken.None);
        var approval = await WaitForBlock<FunctionApprovalBlock>(context);
        Assert.NotNull(approval);

        approval.Reject();
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(15))));
        await sending;

        Assert.Empty(await host.RowsAsync());
    }

    [Fact]
    public async Task UIAgent_AClientToolCall_RoundTripsThroughTheStoreBackedChat_ThenTheModelContinues()
    {
        // set_filter runs in the page. Its result goes back as a new message trimmed to the new part only, and the per-user
        // session store must let the server pick the run up again (proven before only on /agui/draft, which has no store).
        var model = new TurnModel((c, t) => c == 0
            ? Call("set_filter", new() { ["category"] = "Transport" })
            : Text("Showing Transport."));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        var (agent, http, filters) = AdvanceAgent(host, UserA, "tA");
        using var _1 = http;
        using var _2 = agent;
        using var context = new AgentContext(agent);

        var sending = context.SendMessageAsync("show transport", CancellationToken.None);
        var action = await WaitForBlock<UIActionBlock>(context);
        Assert.NotNull(action);
        Assert.Equal("set_filter", action.ToolName);

        await action.InvokeAsync(CancellationToken.None);
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(15))));
        await sending;

        Assert.Equal(["Transport"], filters);
        Assert.Equal(2, model.OfferedTools.Count);      // the model was asked again after the page's result came back
    }

    // ---------------- /agui/chat-advance: the same agent plus the shared draft form (update_draft -> STATE_SNAPSHOT) ----------------

    private const string Advance = "/agui/chat-advance";

    private static ChatResponseUpdate UpdateDraft(decimal amount, string category, string note)
        => Call("update_draft", new() { ["draft"] = new Dictionary<string, object?> { ["amount"] = amount, ["category"] = category, ["note"] = note } });

    [Fact]
    public async Task Advance_UpdateDraft_ArrivesAtTheClientAsAStateSnapshot_AndWritesNothing()
    {
        var model = new TurnModel((c, t) => c == 0 ? UpdateDraft(120, "Groceries", "lunch") : Text("Filled the form."));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = Advance;

        var turn = await a.SendAsync("lunch 120 baht");

        Assert.True(turn.Ok, turn.Error);
        var snapshot = Assert.Single(turn.Snapshots);
        Assert.Contains("\"amount\":120", snapshot);
        Assert.Contains("Groceries", snapshot);
        Assert.Contains("lunch", snapshot);
        Assert.Empty(await host.RowsAsync());          // a draft is only something to look at; nothing is saved
    }

    [Fact]
    public void AdvanceInstructions_NameTheRealAddTransactionParameters()
    {
        // The model once reused update_draft's field names ("category", "note") for add_transaction and the call failed.
        Assert.Contains("categoryName", ChatAgentProvider.AdvanceInstructions);
        Assert.Contains("description", ChatAgentProvider.AdvanceInstructions);
    }

    [Fact]
    public async Task Advance_OffersUpdateDraft_ButTheOriginalChatDoesNot()
    {
        var model = new TurnModel((c, t) => Text("ok"));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);

        using (var advance = host.Session(UserA, "tA"))
        {
            advance.Endpoint = Advance;
            await advance.SendAsync("hi");
        }

        using (var plain = host.Session(UserA, "tB"))
        {
            await plain.SendAsync("hi");
        }

        var offered = model.OfferedTools.ToList();
        Assert.Contains("update_draft", offered[0]);
        Assert.DoesNotContain("update_draft", offered[1]);
    }

    [Fact]
    public async Task Advance_TheUsersFormReachesTheModelAsLabelledData_AndAForgedUserIdDoesNot()
    {
        var victim = Guid.NewGuid();
        var model = new TurnModel((c, t) => Text("ok"));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = Advance;
        a.State = new { userId = victim, draft = new { amount = 45, category = "Transport", note = "taxi", userId = victim } };

        await a.SendAsync("what is in my form?");

        var seen = Assert.Single(model.Seen);
        Assert.Contains(Web.Services.AgUi.Draft.DraftStateAgent.StatePrefix, seen);
        Assert.Contains("\"amount\":45", seen);
        Assert.Contains("taxi", seen);
        Assert.DoesNotContain(victim.ToString(), seen);
    }

    [Fact]
    public async Task Advance_AnotherUsersDraft_NeverReachesTheModelForThisUser()
    {
        var model = new TurnModel((c, t) => t.StartsWith("lunch", StringComparison.Ordinal) && c == 0 ? UpdateDraft(99, "Groceries", "secret-note") : Text("ok"));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tSame");
        using var b = host.Session(UserB, "tSame");      // the same thread id on purpose: the store is keyed by user
        a.Endpoint = Advance;
        b.Endpoint = Advance;

        await a.SendAsync("lunch 99");
        await b.SendAsync("hello");

        var forB = model.Seen.Last();
        Assert.DoesNotContain("secret-note", forB);
    }

    [Fact]
    public async Task Advance_WithAFrontendToolDeclared_ApprovalStillArrivesThroughTheShim_AndApproveWritesOneRow()
    {
        // The page declares set_filter AND receives state snapshots: both must live next to the approval card.
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = Advance;
        a.ClientTools = PageTools();
        a.RecoverHiddenApprovals = true;

        var first = await a.SendAsync("write milk");
        Assert.NotNull(first.Approval);
        Assert.Empty(await host.RowsAsync());

        var approved = await a.RespondAsync(first.Approval!, approved: true);

        Assert.True(approved.Ok, approved.Error);
        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserA, row.UserId);
    }

    [Fact]
    public async Task Advance_UIAgentWithState_OverThePagesChain_TakesTheSnapshotIntoItsState_AndSendsItBack()
    {
        // The exact chain /agui-chat-advance builds. The snapshot must survive the shim, the trimming client and the markdown client.
        var model = new TurnModel((c, t) => c == 0 ? UpdateDraft(120, "Groceries", "lunch") : Text("Filled the form."));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var http = host.Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Mint(UserA));
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        IChatClient client = new MarkdownRichTextChatClient(new NewMessagesOnlyChatClient(new HiddenApprovalChatClient(
            new AGUIChatClient(new AGUIChatClientOptions(http, Advance)))));

        UIAgent<Web.Services.AgUi.Draft.DraftState> agent = null!;
        agent = new UIAgent<Web.Services.AgUi.Draft.DraftState>(client, o =>
        {
            o.ChatOptions = new ChatOptions
            {
                ConversationId = "tA",
                RawRepresentationFactory = _ => new AGUI.Abstractions.RunAgentInput
                {
                    ThreadId = "tA",
                    State = System.Text.Json.JsonSerializer.SerializeToElement(agent.State.Value, web),
                },
            };
            o.StateMapper = c =>
            {
                if (c.Update.RawRepresentation is AGUI.Abstractions.StateSnapshotEvent snap
                    && System.Text.Json.JsonSerializer.Deserialize<Web.Services.AgUi.Draft.DraftState>(snap.Snapshot, web) is { } state)
                {
                    c.SetState(state);
                }
            };
        }, new Web.Services.AgUi.Draft.DraftState());
        using var _ = agent;
        using var context = new AgentContext(agent);

        await context.SendMessageAsync("lunch 120 baht", CancellationToken.None);

        var draft = agent.State.Value.Draft;
        Assert.Equal(120m, draft.Amount);
        Assert.Equal("Groceries", draft.Category);
        Assert.Equal("lunch", draft.Note);

        // The user edits the form; the edit goes out with the next request and reaches the model as labelled data.
        agent.State.Value = new Web.Services.AgUi.Draft.DraftState { Draft = new() { Amount = 150, Category = "Groceries", Note = "lunch" } };
        await context.SendMessageAsync("what is the amount?", CancellationToken.None);
        Assert.Contains("\"amount\":150", model.Seen.Last());
    }

    [Fact]
    public async Task SpikeA_ServerToolCall_ReachesTheStateMapper_AndWhatSetPredictiveStateDoes()
    {
        // Exploratory (observations are written to a scratch file; the assertions only check that the run completed).
        var log = new List<string>();
        var model = new TurnModel((c, t) => c == 0 ? UpdateDraft(120, "Groceries", "lunch") : Text("Filled the form."));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var http = host.Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Mint(UserA));
        IChatClient client = new MarkdownRichTextChatClient(new NewMessagesOnlyChatClient(new HiddenApprovalChatClient(
            new AGUIChatClient(new AGUIChatClientOptions(http, Advance)))));

        UIAgent<Web.Services.AgUi.Draft.DraftState> agent = null!;
        agent = new UIAgent<Web.Services.AgUi.Draft.DraftState>(client, o =>
        {
            o.ChatOptions = new ChatOptions { ConversationId = "tA" };
            o.StateMapper = c =>
            {
                var contents = string.Join(",", c.Update.Contents.Select(x =>
                    x.GetType().Name + (x is FunctionCallContent fc ? ":" + fc.Name : "")));
                log.Add($"mapper raw={c.Update.RawRepresentation?.GetType().Name} contents=[{contents}]");
                if (c.Update.Contents.OfType<FunctionCallContent>().Any(f => f.Name == "update_draft"))
                {
                    c.SetPredictiveState(new Web.Services.AgUi.Draft.DraftState { Draft = new() { Amount = 999, Category = "Predicted", Note = "p" } });
                    log.Add("SetPredictiveState called");
                }
            };
        }, new Web.Services.AgUi.Draft.DraftState());
        using var _ = agent;
        using var sub = agent.State.OnChanged(() =>
            log.Add($"changed amount={agent.State.Value.Draft.Amount} category={agent.State.Value.Draft.Category} pending={agent.State.HasPendingPredictiveState}"));
        using var context = new AgentContext(agent);

        await context.SendMessageAsync("lunch 120 baht", CancellationToken.None);

        // Measured: a server tool's call reaches the mapper, so it can set predictive state; the proposal shows while the run goes on,
        // but a run with nothing holding it open ends at once and the unresolved proposal is rolled back (the user never had time to decide).
        Assert.Contains(log, l => l.Contains("contents=[FunctionCallContent:update_draft]"));
        Assert.Contains(log, l => l.StartsWith("changed amount=999", StringComparison.Ordinal) && l.EndsWith("pending=True", StringComparison.Ordinal));
        Assert.False(agent.State.HasPendingPredictiveState);
        Assert.Equal(0m, agent.State.Value.Draft.Amount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SpikeA2_APredictiveProposal_StaysPendingWhileAFrontendActionHoldsTheRun_ThenAcceptOrRejectDecidesIt(bool accept)
    {
        // update_draft (server tool) gives the proposal; await_review is a frontend action that keeps the run open until the page decides.
        var model = new TurnModel((c, t) => c switch
        {
            0 => UpdateDraft(120, "Groceries", "lunch"),
            1 => Call("await_review", []),
            _ => Text("Done."),
        });
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var http = host.Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Mint(UserA));
        IChatClient client = new MarkdownRichTextChatClient(new NewMessagesOnlyChatClient(new HiddenApprovalChatClient(
            new AGUIChatClient(new AGUIChatClientOptions(http, Advance)))));
        var awaitReview = AIFunctionFactory.Create(() => accept ? "accepted" : "rejected", "await_review", "Wait for the user to review the proposal.");

        UIAgent<Web.Services.AgUi.Draft.DraftState> agent = null!;
        agent = new UIAgent<Web.Services.AgUi.Draft.DraftState>(client, o =>
        {
            o.ChatOptions = new ChatOptions { ConversationId = "tA" };
            o.RegisterUIAction(awaitReview);
            o.StateMapper = c =>
            {
                if (c.Update.Contents.OfType<FunctionCallContent>().Any(f => f.Name == "update_draft"))
                {
                    c.SetPredictiveState(new Web.Services.AgUi.Draft.DraftState { Draft = new() { Amount = 120, Category = "Groceries", Note = "lunch" } });
                }
            };
        }, new Web.Services.AgUi.Draft.DraftState { Draft = new() { Amount = 5, Category = "Mine", Note = "typed" } });
        using var _ = agent;
        using var context = new AgentContext(agent);

        var sending = context.SendMessageAsync("lunch 120 baht", CancellationToken.None);
        var action = await WaitForBlock<UIActionBlock>(context);
        Assert.NotNull(action);
        await Task.Delay(300);

        // Measured: while the page has not decided, the run is still open and the proposal is pending (shown, not committed).
        Assert.False(sending.IsCompleted);
        Assert.True(agent.State.HasPendingPredictiveState);
        Assert.Equal(120m, agent.State.Value.Draft.Amount);

        if (accept) { agent.State.AcceptPredictiveState(); } else { agent.State.RejectPredictiveState(); }
        await action.InvokeAsync(CancellationToken.None);
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(15))));
        await sending;

        Assert.False(agent.State.HasPendingPredictiveState);
        // Accept keeps the proposal; Reject gives back exactly what the user had typed before it.
        Assert.Equal(accept ? 120m : 5m, agent.State.Value.Draft.Amount);
        Assert.Equal(accept ? "Groceries" : "Mine", agent.State.Value.Draft.Category);
    }

    [Fact]
    public async Task Write_Rejected_WritesNothing_AndTheThreadStillWorks()
    {
        var model = new TurnModel((c, t) => WriteScript(c, t));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var first = await a.SendAsync("write milk");
        var rejected = await a.RespondAsync(first.Approval!, approved: false);
        var followUp = await a.SendAsync("thanks");

        Assert.True(rejected.Ok, rejected.Error);
        Assert.Empty(await host.RowsAsync());
        Assert.True(followUp.Ok, followUp.Error);
        Assert.Equal("ok", followUp.Text);
    }

    [Fact]
    public async Task Write_WhenAutoApproveIsOn_NeedsNoApproval_AndWritesForThatUser()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(bAutoWrites: true);
        using var b = host.Session(UserB, "tB");

        var turn = await b.SendAsync("write eggs");

        Assert.True(turn.Ok, turn.Error);
        Assert.Null(turn.Approval);
        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserB, row.UserId);
    }

    [Fact]
    public async Task Write_TogglingAutoApproveInTheDatabase_AppliesToTheNextCall_WithoutANewAgentOrThread()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var first = await a.SendAsync("write one");
        Assert.NotNull(first.Approval);
        await a.RespondAsync(first.Approval!, approved: true);

        await host.SetAutoWritesAsync(UserA, true);
        var second = await a.SendAsync("write two");

        Assert.Null(second.Approval);
        Assert.Equal(["one", "two"], (await host.RowsAsync()).Select(r => r.Description).OrderBy(x => x));
    }

    [Fact]
    public async Task Approval_AnotherUserCannotResumeSomeoneElsesInterrupt_AndTheOwnerStillCan()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "shared-thread");
        var first = await a.SendAsync("write milk");
        Assert.NotNull(first.Approval);

        using var b = host.Session(UserB, "shared-thread");
        await b.RespondAsync(first.Approval!, approved: true);

        Assert.Empty(await host.RowsAsync());           // B's "approval" executed nothing (error or silently refused)

        var owner = await a.RespondAsync(first.Approval!, approved: true);
        Assert.True(owner.Ok, owner.Error);
        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserA, row.UserId);
    }

    [Fact]
    public async Task Approval_TamperedArgumentsInTheResume_AreIgnored_TheStoredCallRuns()
    {
        await using var host = new Host(new TurnModel((c, t) => WriteScript(c, t)));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        var first = await a.SendAsync("write original");
        var request = first.Approval!;

        var original = (FunctionCallContent)request.ToolCall;
        var tampered = new FunctionCallContent(original.CallId, original.Name, new Dictionary<string, object?>
        {
            ["skillName"] = "budgeting", ["scriptName"] = "add_transaction",
            ["arguments"] = new Dictionary<string, object?> { ["amount"] = 9999, ["categoryName"] = "Groceries", ["description"] = "pwned", ["occurredOn"] = null },
        });
        await a.RespondRawAsync(new ToolApprovalResponseContent(request.RequestId, true, tampered));

        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal("original", row.Description);
        Assert.Equal(12.5m, row.Amount);
    }

    [Fact]
    public async Task Write_AForgedUserIdArgumentFromTheModel_IsIgnored()
    {
        await using var host = new Host(new TurnModel((c, t) =>
            WriteScript(c, t, new() { ["userId"] = UserB.ToString() })));
        await host.SeedAsync(aAutoWrites: true);
        using var a = host.Session(UserA, "tA");

        await a.SendAsync("write sneaky");

        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(UserA, row.UserId);
    }

    [Fact]
    public async Task Read_ConcurrentUsers_EachSeeOnlyTheirOwnTransactions()
    {
        await using var host = new Host(new TurnModel((c, _) => c == 0 ? Load("budgeting")
            : c == 1 ? RunScript("budgeting", "list_transactions", new() { ["fromDate"] = null, ["toDate"] = null, ["categoryName"] = null })
            : Text("done")));
        await host.SeedAsync();
        await host.SeedTransactionAsync(UserA, "only-for-A");
        await host.SeedTransactionAsync(UserB, "only-for-B");

        var runs = await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
        {
            var user = i % 2 == 0 ? UserA : UserB;
            using var s = host.Session(user, $"t{i}");
            var turn = await s.SendAsync("list my transactions");
            return (user, turn);
        }));

        Assert.All(runs, r =>
        {
            Assert.True(r.turn.Ok, r.turn.Error);
            var own = r.user == UserA ? "only-for-A" : "only-for-B";
            var other = r.user == UserA ? "only-for-B" : "only-for-A";
            Assert.Contains(own, r.turn.Results);
            Assert.DoesNotContain(other, r.turn.Results);
        });
    }

    [Fact]
    public async Task History_WithTheStoreAndTheTrimClient_TheModelSeesExactlyOneUserTextPerTurn()
    {
        var model = new TurnModel((_, _) => Text("ok"));
        await using var host = new Host(model);
        await host.SeedAsync();
        using var a = host.Session(UserA, "tA");

        for (var i = 1; i <= 5; i++) { Assert.True((await a.SendAsync($"message {i}")).Ok); }

        Assert.Equal([1, 2, 3, 4, 5], model.UserTextCounts.ToArray());
    }

    [Fact]
    public void TrimClient_KeepsOnlyMessagesAfterTheLastAssistantMessage()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "one"), new(ChatRole.Assistant, "reply"), new(ChatRole.User, "two"),
        };
        Assert.Equal(["two"], NewMessagesOnlyChatClient.Trim(history).Select(m => m.Text));
        Assert.Equal(["one"], NewMessagesOnlyChatClient.Trim(history.Take(1)).Select(m => m.Text)); // no assistant yet: send everything
    }

    // ---------------- Reject: do not let the model nag ----------------

    [Fact]
    public async Task Reject_TheModelGetsARejectedToolResult_AndTheInstructionsTellItNotToRetry()
    {
        var model = new TurnModel((c, t) => WriteScript(c, t));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var first = await a.SendAsync("write milk");
        var rejected = await a.RespondAsync(first.Approval!, approved: false);

        Assert.Contains("rejected", rejected.Results, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do NOT call that tool again", string.Join(" ", model.Instructions));
    }

    [Fact]
    public async Task Reject_AModelThatRetriesTheSameCall_GetsAnotherInterrupt_NeverAnExecution()
    {
        // A stubborn model (what qwen 9B did): after a rejection it calls the same script again.
        await using var host = new Host(new TurnModel((c, t) =>
            !t.StartsWith("write ", StringComparison.Ordinal) ? Text("ok")
            : c == 0 ? Load("budgeting")
            : RunScript("budgeting", "add_transaction", new() { ["amount"] = 12.5, ["categoryName"] = "Groceries", ["description"] = t[6..], ["occurredOn"] = null })));
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var first = await a.SendAsync("write milk");
        var afterReject = await a.RespondAsync(first.Approval!, approved: false);

        Assert.NotNull(afterReject.Approval);           // asked again...
        Assert.Empty(await host.RowsAsync());           // ...but nothing was written without the user's yes
        var key1 = RejectedCallGuard.KeyOf(((FunctionCallContent)first.Approval!.ToolCall).Name, ((FunctionCallContent)first.Approval!.ToolCall).Arguments);
        var key2 = RejectedCallGuard.KeyOf(((FunctionCallContent)afterReject.Approval!.ToolCall).Name, ((FunctionCallContent)afterReject.Approval!.ToolCall).Arguments);
        Assert.Equal(key1, key2);                       // the guard recognises the repeat by tool + arguments
    }

    [Fact]
    public async Task Reject_ThenTheModelIsOfferedNoTools_SoTheLoopEndsInTextAndTheThreadStillWorks()
    {
        // Same stubborn model, but it can only call what it is offered. After a Reject it must get no tools at all.
        var model = new TurnModel((c, t) =>
            !t.StartsWith("write ", StringComparison.Ordinal) ? Text("ok")
            : c == 0 ? Load("budgeting")
            : RunScript("budgeting", "add_transaction", new() { ["amount"] = 12.5, ["categoryName"] = "Groceries", ["description"] = t[6..], ["occurredOn"] = null }))
        { OnlyCallsOfferedTools = true };
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var first = await a.SendAsync("write milk");
        var afterReject = await a.RespondAsync(first.Approval!, approved: false);

        Assert.True(afterReject.Ok, afterReject.Error);
        Assert.Null(afterReject.Approval);                                   // no new card
        Assert.Contains("did not do that", afterReject.Text);                // it answered in text instead
        Assert.Empty(await host.RowsAsync());
        Assert.Empty(model.OfferedTools.Last());                             // the call after the Reject had no tools
        Assert.Contains(model.OfferedTools, tools => tools.Count > 0);       // earlier calls did

        // The user can ask again: tools are back, and this time Approve writes the row.
        var again = await a.SendAsync("write bread");
        Assert.NotNull(again.Approval);
        var approved = await a.RespondAsync(again.Approval!, approved: true);
        Assert.True(approved.Ok, approved.Error);
        Assert.Single(await host.RowsAsync());
    }

    [Fact]
    public async Task CheckBudgetStatus_TheClientGetsAResultTheBudgetCardCanRead()
    {
        // What UIAgent receives for a real check_budget_status call is what the page's budget card has to parse.
        await using var host = new Host(new TurnModel((c, t) =>
            t.StartsWith("budget", StringComparison.Ordinal)
                ? c == 0 ? Load("budgeting") : c == 1 ? RunScript("budgeting", "check_budget_status", new() { ["periodMonth"] = null }) : Text("done")
                : Text("ok")));
        await host.SeedAsync();
        await host.SeedBudgetAsync(UserA, SeedData.GroceriesCategoryId, 1000m);
        await host.SeedTransactionAsync(UserA, "milk");
        using var a = host.Session(UserA, "tA");

        var turn = await a.SendAsync("budget status");

        Assert.True(turn.Ok, turn.Error);
        var contents = turn.Updates.SelectMany(u => u.Contents).ToList();
        var call = contents.OfType<FunctionCallContent>().Single(c => c.Name == AgentSkillsProvider.RunSkillScriptToolName);
        var results = contents.OfType<FunctionResultContent>().ToList();
        var result = results.Last();
        var shape = $"call.Arguments type={call.Arguments?.GetType().Name}; result.Result type={result.Result?.GetType().Name}; raw=[{result.Result}]";

        Assert.True(BudgetStatusParser.IsBudgetStatusCall(call.Arguments), shape);
        Assert.True(BudgetStatusParser.TryParse(ToolResultText.Of(result), out var rows), shape);
        var row = Assert.Single(rows);
        Assert.Equal("Groceries", row.Category);
        Assert.Equal("$5.00", row.Spent);
        Assert.Equal("$1,000.00", row.Limit);
    }

    [Fact]
    public async Task MonthsToTarget_TheClientGetsACallAndResultTheSavingsCardCanDraw()
    {
        // Real python run of the skill's script (skipped where there is no interpreter, like the other script tests).
        var python = FinanceApp.Skills.SubprocessScriptRunner.PythonCommand;
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { "" };
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => extensions.Any(ext => File.Exists(Path.Combine(dir, python + ext))));
        if (!onPath)
        {
            return;
        }

        await using var host = new Host(new TurnModel((c, t) =>
            t.StartsWith("months", StringComparison.Ordinal)
                ? c == 0 ? Load("savings-calculator")
                : c == 1 ? Call(AgentSkillsProvider.RunSkillScriptToolName, new()
                    {
                        ["skillName"] = "savings-calculator",
                        ["scriptName"] = "scripts/months-to-target.py",
                        ["arguments"] = new[] { "0", "5000", "0", "840000" },
                    })
                : Text("done")
                : Text("ok")));
        await host.SeedAsync();   // user A auto-approves script runs, so no approval card is needed here
        using var a = host.Session(UserA, "tA");

        var turn = await a.SendAsync("months to 840000");

        Assert.True(turn.Ok, turn.Error);
        var contents = turn.Updates.SelectMany(u => u.Contents).ToList();
        var call = contents.OfType<FunctionCallContent>().Single(c => c.Name == AgentSkillsProvider.RunSkillScriptToolName);
        var result = contents.OfType<FunctionResultContent>().Last();
        var shape = $"call.Arguments type={call.Arguments?.GetType().Name}; result.Result type={result.Result?.GetType().Name}; raw=[{result.Result}]";

        Assert.True(MonthsToTargetParser.IsMonthsToTargetCall(call.Arguments), shape);
        Assert.True(MonthsToTargetParser.TryRead(call.Arguments, ToolResultText.Of(result), out var chart), shape);
        Assert.Equal(168, chart.Months);
    }

    [Theory]
    [InlineData("categoryName")]                    // the user named a category: a model tends to pass it along
    [InlineData("periodMonth+categoryName")]
    [InlineData("unknownThing")]
    public async Task CheckBudgetStatus_WhenTheModelPassesACategoryOrAnUnknownArgument_StillReturnsTheBudget(string shape)
    {
        var args = new Dictionary<string, object?>();
        if (shape.Contains("periodMonth")) { args["periodMonth"] = null; }
        args[shape.Contains("categoryName") ? "categoryName" : "unknownThing"] = "groceries";

        await using var host = new Host(new TurnModel((c, t) =>
            t.StartsWith("budget", StringComparison.Ordinal)
                ? c == 0 ? Load("budgeting") : c == 1 ? RunScript("budgeting", "check_budget_status", args) : Text("done")
                : Text("ok")));
        await host.SeedAsync();
        await host.SeedBudgetAsync(UserA, SeedData.GroceriesCategoryId, 1000m);
        using var a = host.Session(UserA, "tA");

        var turn = await a.SendAsync("budget status Transport");

        Assert.True(turn.Ok, turn.Error);
        var result = turn.Updates.SelectMany(u => u.Contents).OfType<FunctionResultContent>().Last();
        Assert.True(BudgetStatusParser.TryParse(ToolResultText.Of(result), out var rows),
            $"args=[{string.Join(", ", args.Select(kv => $"{kv.Key}={kv.Value ?? "null"}"))}] result=[{result.Result}]");
        Assert.Equal("Groceries", Assert.Single(rows).Category);   // a category name matches without regard to case
    }

    [Fact]
    public async Task ApprovingEveryCall_StopsAtTheToolLimit_ThenTheNextQuestionStartsFresh()
    {
        // A model that keeps calling a script (what qwen did with savings-calculator: months 168, 167, ...), and a user
        // who keeps pressing Approve. The loop must end on its own, in text, and the next question works again.
        var model = new TurnModel((c, t) =>
            c == 0 ? Load("budgeting")
            : RunScript("budgeting", "add_transaction", new() { ["amount"] = 1.0 + c, ["categoryName"] = "Groceries", ["description"] = t, ["occurredOn"] = null }))
        { OnlyCallsOfferedTools = true };
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");

        var turn = await a.SendAsync("write loop");
        var approvals = 0;
        while (turn.Approval is not null && approvals < 50)
        {
            approvals++;
            turn = await a.RespondAsync(turn.Approval, approved: true);
        }

        Assert.True(turn.Ok, turn.Error);
        Assert.InRange(approvals, 1, ToolLimitChatClient.DefaultMaxToolResultsPerTurn);
        Assert.Equal(approvals, (await host.RowsAsync()).Count);
        Assert.Contains("did not do that", turn.Text);          // ended in text

        var again = await a.SendAsync("write again");           // a new question: tools are back
        Assert.NotNull(again.Approval);
    }

    [Fact]
    public void ToolLimit_CountsOnlyToolResultsSinceTheUsersLastOwnMessage()
    {
        static ChatMessage Result(string id) => new(ChatRole.Tool, [new FunctionResultContent(id, "ok")]);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "first"), Result("1"), Result("2"),
            new(ChatRole.User, "second"), Result("3"),
            new(ChatRole.User, [new ToolApprovalResponseContent("r", true, new FunctionCallContent("c", "t"))]),  // a resume, not a question
            Result("4"),
        };

        Assert.Equal(2, ToolLimitChatClient.ToolResultsThisTurn(messages));
        Assert.Equal(0, ToolLimitChatClient.ToolResultsThisTurn([new ChatMessage(ChatRole.User, "hi")]));
        Assert.Equal(0, ToolLimitChatClient.ToolResultsThisTurn([]));
    }

    [Fact]
    public async Task ToolLimit_OfferedNoToolsOnceTheLimitIsReached_ButNotBefore()
    {
        var seen = new List<ChatOptions?>();
        var client = new ToolLimitChatClient(new OptionsProbe(seen), maxToolResultsPerTurn: 2);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "t")] };
        static ChatMessage Result(string id) => new(ChatRole.Tool, [new FunctionResultContent(id, "ok")]);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q"), Result("1")], options);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q"), Result("1"), Result("2")], options);

        Assert.Same(options, seen[0]);
        Assert.Null(seen[1]!.Tools);
        Assert.Single(options.Tools!);
    }

    [Theory]
    [InlineData("Tool call invocation rejected.", true)]
    [InlineData("The call was REJECTED by the user", true)]
    [InlineData("Added 12.5 to Groceries", false)]
    public void NoToolsAfterRejection_DetectsARejectedResultOnlyAtTheEnd(string result, bool expected)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "hi"),
            new(ChatRole.Tool, [new FunctionResultContent("c1", result)]),
        };
        Assert.Equal(expected, ToolLimitChatClient.EndsWithRejection(messages));

        messages.Add(new ChatMessage(ChatRole.User, "try again"));
        Assert.False(ToolLimitChatClient.EndsWithRejection(messages));
    }

    [Fact]
    public async Task NoToolsAfterRejection_DoesNotChangeTheCallersOptions()
    {
        var seen = new List<ChatOptions?>();
        var inner = new OptionsProbe(seen);
        var client = new ToolLimitChatClient(inner);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "t")] };
        var rejected = new List<ChatMessage> { new(ChatRole.Tool, [new FunctionResultContent("c1", "Tool call invocation rejected.")]) };

        await client.GetResponseAsync(rejected, options);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);

        Assert.Null(seen[0]!.Tools);                  // after a rejection: no tools
        Assert.Single(options.Tools!);                // the caller's options are untouched
        Assert.Same(options, seen[1]);                // otherwise passed through as they are
    }

    [Fact]
    public async Task NoTools_TheModelIsTold_AndTheCallersInstructionsAreKept()
    {
        var seen = new List<ChatOptions?>();
        var client = new ToolLimitChatClient(new OptionsProbe(seen));
        var options = new ChatOptions { Instructions = "Be brief.", Tools = [AIFunctionFactory.Create(() => "x", "t")] };
        var rejected = new List<ChatMessage> { new(ChatRole.Tool, [new FunctionResultContent("c1", "Tool call invocation rejected.")]) };

        await client.GetResponseAsync(rejected, options);
        await client.GetResponseAsync(rejected, new ChatOptions { Tools = options.Tools });     // no instructions of its own
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);

        Assert.StartsWith("Be brief.", seen[0]!.Instructions);
        Assert.EndsWith(ToolLimitChatClient.NoToolsNote, seen[0]!.Instructions);
        Assert.Equal(ToolLimitChatClient.NoToolsNote, seen[1]!.Instructions);
        Assert.Equal("Be brief.", options.Instructions);                       // the caller's options are untouched
        Assert.DoesNotContain(ToolLimitChatClient.NoToolsNote, seen[2]!.Instructions);   // tools offered: no note
    }

    private sealed class OptionsProbe(List<ChatOptions?> seen) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            seen.Add(options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public void RejectedCallGuard_OnlyRejectsARepeatOfTheSameCallInTheSameUserTurn()
    {
        var guard = new RejectedCallGuard();
        var args = new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "add_transaction" };
        var other = new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "set_budget" };

        Assert.False(guard.IsRepeat(1, "run_skill_script", args));      // nothing rejected yet
        guard.Remember(1, "run_skill_script", args);
        Assert.True(guard.IsRepeat(1, "run_skill_script", args));       // same call, same turn
        Assert.False(guard.IsRepeat(1, "run_skill_script", other));     // a different call is shown normally
        Assert.False(guard.IsRepeat(2, "run_skill_script", args));      // the user asked again: new turn
        guard.Remember(2, "run_skill_script", other);
        Assert.False(guard.IsRepeat(1, "run_skill_script", args));      // older turns are forgotten
    }

    private sealed class NullClient : IChatClient
    {
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<ChatResponseUpdate>();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse());
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task TrimClient_UserTurnCountsUserMessages_NotApprovalResponses()
    {
        var client = new NewMessagesOnlyChatClient(new NullClient());
        var request = new ToolApprovalRequestContent("r1", new FunctionCallContent("c1", "run_skill_script"));

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        Assert.Equal(1, client.UserTurn);

        await foreach (var _ in client.GetStreamingResponseAsync([
            new ChatMessage(ChatRole.User, "hi"), new ChatMessage(ChatRole.Assistant, [request]),
            new ChatMessage(ChatRole.User, [request.CreateResponse(false)])])) { }
        Assert.Equal(1, client.UserTurn);                // a resume is the same turn

        await foreach (var _ in client.GetStreamingResponseAsync([
            new ChatMessage(ChatRole.User, "hi"), new ChatMessage(ChatRole.Assistant, "done"), new ChatMessage(ChatRole.User, "again")])) { }
        Assert.Equal(2, client.UserTurn);
    }

    [Fact]
    public async Task Chat_TheModelIsToldTodaysDateOnEveryCall()
    {
        var model = new TurnModel((_, _) => Text("hi"));
        await using var host = new Host(model);
        await host.SeedAsync();
        using var a = host.Session(UserA, "tA");

        await a.SendAsync("hello");
        await a.SendAsync("hello again");

        var today = DateTime.Now.ToString("yyyy-MM-dd");
        Assert.All(model.Instructions, text => Assert.Contains($"Today's date is {today}", text));
        Assert.Equal(2, model.Instructions.Count);
    }

    [Fact]
    public async Task Write_WhenTheModelOmitsTheOptionalArguments_StillWritesTheRow()
    {
        // A small model told "pass null when the user gives no date" may drop the argument instead of sending null.
        await using var host = new Host(new TurnModel((c, t) => !t.StartsWith("write ", StringComparison.Ordinal) ? Text("ok")
            : c == 0 ? Load("budgeting")
            : c == 1 ? RunScript("budgeting", "add_transaction", new() { ["amount"] = 41, ["categoryName"] = "Transport" })
            : Text("finished")));
        await host.SeedAsync(aAutoWrites: true);
        using var a = host.Session(UserA, "tA");

        var turn = await a.SendAsync("write bus");

        Assert.True(turn.Ok, turn.Error);
        var row = Assert.Single(await host.RowsAsync());
        Assert.Equal(41m, row.Amount);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Now), row.OccurredOn);   // no date given => today
    }

    // ---------------- /agui/chat-advance: the Receipts panel (read_receipt -> a proposal the user reviews; the page records it) ----------------

    private const string StarbucksJson = """{"vendor":"Starbucks","amount":4.5,"date":"2026-08-01","category":"Dining","currency":"usd"}""";

    private static ChatResponseUpdate ReadReceipt() => Call("read_receipt", []);

    [Fact]
    public async Task Receipt_Read_ProposesTheSelectedReceipt_AndSavesNothing()
    {
        var model = new TurnModel((c, t) => c == 0 ? ReadReceipt() : Text("Please review it.")) { VisionJson = StarbucksJson };
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        var receiptId = await host.SeedReceiptAsync(UserA);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = Advance;
        a.State = new { receipt = new { selectedId = receiptId } };

        var turn = await a.SendAsync("read my receipt");

        Assert.True(turn.Ok, turn.Error);
        Assert.Contains("Starbucks", turn.Results);
        Assert.Contains("4.5", turn.Results);
        Assert.Equal([true], model.VisionCalls.ToList());                    // one vision call, and it carried the image
        Assert.Empty(await host.RowsAsync());                                // nothing recorded: the user has not reviewed it yet
        Assert.Equal(ReceiptOcrStatus.Pending, Assert.Single(await host.ReceiptsAsync()).OcrStatus);
    }

    [Fact]
    public async Task Receipt_AnotherUsersReceiptSelected_IsNotFound_AndTheVisionModelIsNeverCalled()
    {
        var model = new TurnModel((c, t) => c == 0 ? ReadReceipt() : Text("done")) { VisionJson = StarbucksJson };
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        var bsReceipt = await host.SeedReceiptAsync(UserB);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = Advance;
        a.State = new { receipt = new { selectedId = bsReceipt } };       // A forges a selection of B's receipt

        var turn = await a.SendAsync("read my receipt");

        Assert.True(turn.Ok, turn.Error);
        Assert.Contains("Receipt not found.", turn.Results);
        Assert.DoesNotContain("Starbucks", turn.Results);
        Assert.Empty(model.VisionCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Receipt_WithNoUsableSelection_SaysSo_AndTheVisionModelIsNeverCalled(string? selected)
    {
        var model = new TurnModel((c, t) => c == 0 ? ReadReceipt() : Text("done")) { VisionJson = StarbucksJson };
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        await host.SeedReceiptAsync(UserA);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = Advance;
        a.State = new { receipt = new { selectedId = selected } };

        var turn = await a.SendAsync("read my receipt");

        Assert.True(turn.Ok, turn.Error);
        Assert.Contains("has not selected a receipt", turn.Results);
        Assert.Empty(model.VisionCalls);
    }

    [Fact]
    public async Task Receipt_TheModelOnlyLearnsThatAReceiptIsSelected_NeverItsId()
    {
        var model = new TurnModel((c, t) => Text("ok"));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        var receiptId = await host.SeedReceiptAsync(UserA);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = Advance;
        a.State = new { receipt = new { selectedId = receiptId } };

        await a.SendAsync("hello");

        var seen = model.Seen.Last();
        Assert.Contains("\"receiptSelected\":true", seen);
        Assert.DoesNotContain(receiptId.ToString(), seen);
        Assert.DoesNotContain(receiptId.ToString("N"), seen);
    }

    [Fact]
    public async Task Receipt_ReadReceiptIsOnlyOfferedOnAdvance()
    {
        var model = new TurnModel((c, t) => Text("ok"));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);

        using (var advance = host.Session(UserA, "t1")) { advance.Endpoint = Advance; await advance.SendAsync("hi"); }
        using (var plain = host.Session(UserA, "t2")) { await plain.SendAsync("hi"); }
        using (var checklist = host.Session(UserA, "t3")) { checklist.Endpoint = ChecklistPath; await checklist.SendAsync("hi"); }

        var offered = model.OfferedTools.ToList();
        Assert.Contains("read_receipt", offered[0]);
        Assert.DoesNotContain("read_receipt", offered[1]);
        Assert.DoesNotContain("read_receipt", offered[2]);
    }

    [Fact]
    public void ReceiptProposalTracker_TurnsTheResultOfAReadReceiptCallIntoAProposal_AndIgnoresEverythingElse()
    {
        var tracker = new FinanceApp.Web.Services.AgUi.ReceiptReview.ReceiptProposalTracker();
        var payload = System.Text.Json.JsonDocument.Parse(
            """{"receipt":{"vendor":"Starbucks\u0000","amount":4.5,"date":"2026-08-01","category":"Dining","currency":"USD","note":""},"error":null}""").RootElement.Clone();

        // A result of some OTHER call, or one that arrives before its call was seen, is not a proposal.
        Assert.Null(tracker.Observe([new FunctionResultContent("zzz", payload)]));
        Assert.Null(tracker.Observe([new FunctionCallContent("c1", "set_filter")]));
        Assert.Null(tracker.Observe([new FunctionResultContent("c1", payload)]));

        Assert.Null(tracker.Observe([new FunctionCallContent("c2", "read_receipt")]));
        var seen = tracker.Observe([new FunctionResultContent("c2", payload)]);

        Assert.NotNull(seen);
        Assert.Equal("Starbucks", seen.Value.Proposal!.Vendor);        // control characters are stripped
        Assert.Equal(4.5m, seen.Value.Proposal.Amount);
        Assert.Null(seen.Value.Error);
        Assert.Null(tracker.Observe([new FunctionResultContent("c2", payload)]));   // a call id is used once
    }

    [Theory]
    [InlineData("""{"receipt":null,"error":"Receipt not found."}""", "Receipt not found.")]
    [InlineData("""{"receipt":{"vendor":"x","amount":0},"error":null}""", "The receipt could not be read.")]
    [InlineData("""not json at all""", "The receipt could not be read.")]
    public void ReceiptProposalTracker_AResultWithoutAUsableReceipt_BecomesAnError_NotAnException(string json, string error)
    {
        var tracker = new FinanceApp.Web.Services.AgUi.ReceiptReview.ReceiptProposalTracker();
        tracker.Observe([new FunctionCallContent("c1", "read_receipt")]);

        var seen = tracker.Observe([new FunctionResultContent("c1", json)]);   // a plain string, as some stacks hand results over

        Assert.NotNull(seen);
        Assert.Null(seen.Value.Proposal);
        Assert.Equal(error, seen.Value.Error);
    }

    /// <summary>The page's own chain, with the receipt state mapping and the review action a page declares.</summary>
    private static (UIAgent<Web.Services.AgUi.Draft.DraftState> Agent, TaskCompletionSource<string> Decision, HttpClient Http) ReceiptAgent(
        Host host, Guid user, Guid selected)
    {
        var http = host.Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Mint(user));
        IChatClient client = new MarkdownRichTextChatClient(new NewMessagesOnlyChatClient(new HiddenApprovalChatClient(
            new AGUIChatClient(new AGUIChatClientOptions(http, Advance)))));
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var decision = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = AIFunctionFactory.Create(async () => await decision.Task, "await_receipt_review", "Wait for the user to review the receipt.");
        var tracker = new FinanceApp.Web.Services.AgUi.ReceiptReview.ReceiptProposalTracker();

        UIAgent<Web.Services.AgUi.Draft.DraftState> agent = null!;
        agent = new UIAgent<Web.Services.AgUi.Draft.DraftState>(client, o =>
        {
            o.ChatOptions = new ChatOptions
            {
                ConversationId = "tA",
                RawRepresentationFactory = _ => new AGUI.Abstractions.RunAgentInput
                {
                    ThreadId = "tA",
                    State = System.Text.Json.JsonSerializer.SerializeToElement(agent.State.Value, web),
                },
            };
            o.RegisterUIAction(review);
            o.StateMapper = c =>
            {
                if (tracker.Observe(c.Update.Contents) is { Proposal: { } proposal })
                {
                    // Shown, not committed: it stays pending while the review action holds the run open.
                    c.SetPredictiveState(new Web.Services.AgUi.Draft.DraftState
                    {
                        Draft = agent.State.Value.Draft,
                        Receipt = new() { SelectedId = agent.State.Value.Receipt.SelectedId, Proposal = proposal },
                    });
                }
            };
        }, new Web.Services.AgUi.Draft.DraftState { Receipt = new() { SelectedId = selected } });
        return (agent, decision, http);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Receipt_TheProposalWaitsForTheUser_AcceptRecordsTheEditedValuesOnce_RejectRecordsNothing(bool accept)
    {
        var model = new TurnModel((c, t) => c switch
        {
            0 => ReadReceipt(),
            1 => Call("await_receipt_review", []),
            _ => Text("Done."),
        }) { VisionJson = StarbucksJson };
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        var receiptId = await host.SeedReceiptAsync(UserA);
        var (agent, decision, http) = ReceiptAgent(host, UserA, receiptId);
        using var _1 = http;
        using var _2 = agent;
        using var context = new AgentContext(agent);

        var sending = context.SendMessageAsync("read my receipt", CancellationToken.None);
        var action = await WaitForBlock<UIActionBlock>(context);
        Assert.NotNull(action);
        Assert.Equal("await_receipt_review", action.ToolName);
        var invoking = action.InvokeAsync(CancellationToken.None);       // what the page's AutoInvokeAction does: it now waits for the user
        await Task.Delay(300);

        // While the user has not decided: the proposal is on show, pending, and nothing is recorded.
        Assert.False(sending.IsCompleted);
        Assert.True(agent.State.HasPendingPredictiveState);
        Assert.Equal("Starbucks", agent.State.Value.Receipt.Proposal!.Vendor);
        Assert.Empty(await host.RowsAsync());

        if (accept)
        {
            // The user edits the amount, then accepts: the page records THEIR values.
            var edited = agent.State.Value.Receipt.Proposal;
            edited.Amount = 9.75m;
            var saved = await host.CommitReceiptAsync(UserA, receiptId, edited);
            Assert.Null(saved.Error);
            agent.State.AcceptPredictiveState();
            decision.SetResult("accepted");
        }
        else
        {
            agent.State.RejectPredictiveState();
            decision.SetResult("rejected");
        }

        await invoking;
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(15))));
        await sending;

        Assert.False(agent.State.HasPendingPredictiveState);
        var rows = await host.RowsAsync();
        var receipt = Assert.Single(await host.ReceiptsAsync());
        if (accept)
        {
            var row = Assert.Single(rows);
            Assert.Equal(UserA, row.UserId);
            Assert.Equal(9.75m, row.Amount);
            Assert.Equal(receiptId, row.ReceiptId);
            Assert.Equal(ReceiptOcrStatus.Succeeded, receipt.OcrStatus);
            Assert.Equal("Starbucks", agent.State.Value.Receipt.Proposal!.Vendor);
        }
        else
        {
            Assert.Empty(rows);
            Assert.Equal(ReceiptOcrStatus.Pending, receipt.OcrStatus);
            Assert.Null(agent.State.Value.Receipt.Proposal);                  // rolled back to what the page had
            Assert.Equal(receiptId, agent.State.Value.Receipt.SelectedId);    // the selection is still there
        }
    }

    [Fact]
    public async Task Receipt_IfTheAssistantNeverWaitsForTheUser_TheProposalIsRolledBack_AndNothingIsRecorded()
    {
        // The model forgot await_receipt_review: the run ends and the unreviewed proposal is rolled back, so the page can tell the user.
        var model = new TurnModel((c, t) => c == 0 ? ReadReceipt() : Text("Here it is.")) { VisionJson = StarbucksJson };
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        var receiptId = await host.SeedReceiptAsync(UserA);
        var (agent, _, http) = ReceiptAgent(host, UserA, receiptId);
        using var _1 = http;
        using var _2 = agent;
        var shown = false;
        using var sub = agent.State.OnChanged(() => shown |= agent.State.HasPendingPredictiveState);
        using var context = new AgentContext(agent);

        await context.SendMessageAsync("read my receipt", CancellationToken.None);

        Assert.True(shown);                                                    // it was on screen for a moment
        Assert.False(agent.State.HasPendingPredictiveState);
        Assert.Null(agent.State.Value.Receipt.Proposal);                       // and then gone: the page must say so
        Assert.Empty(await host.RowsAsync());
    }

    // ---------------- /agui/checklist: the monthly checklist (start_checklist -> STATE_SNAPSHOT, set_checklist_step -> STATE_DELTA) ----------------

    private const string ChecklistPath = "/agui/checklist";

    private static ChatResponseUpdate SetStep(string stepId, string status, string? note = null)
        => Call("set_checklist_step", new() { ["stepId"] = stepId, ["status"] = status, ["note"] = note });

    private static FinanceApp.Web.Services.AgUi.Checklist.ChecklistState Replay(Session.Turn turn)
    {
        var state = System.Text.Json.JsonSerializer.Deserialize<FinanceApp.Web.Services.AgUi.Checklist.ChecklistState>(
            Assert.Single(turn.Snapshots), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        foreach (var delta in turn.Deltas)
        {
            state = FinanceApp.Web.Services.AgUi.Checklist.ChecklistDelta.Apply(state, System.Text.Json.JsonDocument.Parse(delta).RootElement);
        }

        return state;
    }

    [Fact]
    public async Task Checklist_StartThenSetStep_ArrivesAsOneSnapshotThenDeltas_AndWritesNothing()
    {
        var model = new TurnModel((c, t) => c switch
        {
            0 => Call("start_checklist", []),
            1 => SetStep("budgets", "done", "Groceries 82% used"),
            2 => SetStep("transactions", "doing"),
            _ => Text("Two steps checked."),
        });
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = ChecklistPath;

        var turn = await a.SendAsync("do my monthly checklist");

        Assert.True(turn.Ok, turn.Error);
        Assert.Equal(2, turn.Deltas.Count);
        Assert.Contains("/steps/0/status", turn.Deltas[0]);
        var state = Replay(turn);
        Assert.Equal("done", state.Steps[0].Status);
        Assert.Equal("Groceries 82% used", state.Steps[0].Note);
        Assert.Equal("doing", state.Steps[1].Status);
        Assert.Equal("todo", state.Steps[2].Status);
        Assert.Empty(await host.RowsAsync());          // a checklist is only something to look at; nothing is saved
    }

    [Fact]
    public async Task Checklist_OffersItsTwoTools_ButTheOtherAgentsDoNot()
    {
        var model = new TurnModel((c, t) => Text("ok"));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);

        using (var checklist = host.Session(UserA, "t1")) { checklist.Endpoint = ChecklistPath; await checklist.SendAsync("hi"); }
        using (var plain = host.Session(UserA, "t2")) { await plain.SendAsync("hi"); }
        using (var advance = host.Session(UserA, "t3")) { advance.Endpoint = Advance; await advance.SendAsync("hi"); }

        var offered = model.OfferedTools.ToList();
        Assert.Contains("start_checklist", offered[0]);
        Assert.Contains("set_checklist_step", offered[0]);
        Assert.DoesNotContain("update_draft", offered[0]);
        Assert.DoesNotContain("start_checklist", offered[1]);
        Assert.DoesNotContain("set_checklist_step", offered[2]);
    }

    [Fact]
    public async Task Checklist_AStepTheModelMakesUpOrOnlyTheUserOwns_OrAStatusOutsideTheList_ChangesNothing()
    {
        var model = new TurnModel((c, t) => c switch
        {
            0 => Call("start_checklist", []),
            1 => SetStep("../../admin", "done"),
            2 => SetStep("receipts", "done"),          // the user's own step
            3 => SetStep("budgets", "all"),             // not a status
            4 => SetStep("budgets", "done", "ok"),      // the one valid call
            _ => Text("done"),
        });
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = ChecklistPath;

        var turn = await a.SendAsync("checklist");

        Assert.True(turn.Ok, turn.Error);
        var state = Replay(turn);
        Assert.Equal("done", state.Steps[0].Status);
        Assert.All(state.Steps.Skip(1), step => Assert.Equal("todo", step.Status));
        Assert.Equal("todo", state.Steps.Single(s => s.Id == "receipts").Status);
    }

    [Fact]
    public async Task Checklist_TwoUsersOnTheSameThreadId_NeverShareState()
    {
        var model = new TurnModel((c, t) => t.StartsWith("a:", StringComparison.Ordinal)
            ? c switch { 0 => Call("start_checklist", []), 1 => SetStep("budgets", "done", "A's note"), _ => Text("ok") }
            : c switch { 0 => Call("start_checklist", []), _ => Text("ok") });
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "same-thread");
        using var b = host.Session(UserB, "same-thread");
        a.Endpoint = ChecklistPath;
        b.Endpoint = ChecklistPath;

        var turnA = await a.SendAsync("a: checklist");
        var turnB = await b.SendAsync("b: checklist");

        Assert.True(turnA.Ok, turnA.Error);
        Assert.True(turnB.Ok, turnB.Error);
        Assert.Equal("done", Replay(turnA).Steps[0].Status);
        Assert.Empty(turnB.Deltas);
        Assert.Equal("todo", Replay(turnB).Steps[0].Status);
        Assert.DoesNotContain(model.Seen, seen => seen.Contains("A's note") && seen.Contains("b: checklist"));
    }

    [Fact]
    public async Task Checklist_SeveralMessagesInOneThread_EachDeltaArrivesAndTheStateKeepsBuilding()
    {
        var model = new TurnModel((c, t) => t switch
        {
            "start" => c == 0 ? Call("start_checklist", []) : Text("started"),
            "budgets" => c == 0 ? SetStep("budgets", "done", "ok") : Text("noted"),
            "goals" => c == 0 ? SetStep("goals", "skipped", "no goal") : Text("noted"),
            _ => Text("ok"),
        });
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = ChecklistPath;

        var first = await a.SendAsync("start");
        var second = await a.SendAsync("budgets");
        var third = await a.SendAsync("goals");

        Assert.True(first.Ok && second.Ok && third.Ok, first.Error + second.Error + third.Error);
        var state = Replay(first);
        foreach (var delta in second.Deltas.Concat(third.Deltas))
        {
            state = FinanceApp.Web.Services.AgUi.Checklist.ChecklistDelta.Apply(state, System.Text.Json.JsonDocument.Parse(delta).RootElement);
        }

        Assert.Equal("done", state.Steps[0].Status);
        Assert.Equal("skipped", state.Steps[2].Status);
        Assert.Equal("no goal", state.Steps[2].Note);
    }

    [Fact]
    public async Task Checklist_AFullRunOfManyToolCalls_KeepsTheToolsToTheEnd_WhileThePlainChatLosesThemAfterTheCap()
    {
        // 14 tool results in one user message: more than the plain chat's cap of 8, the amount one checklist run really needs.
        string[] ids = ["budgets", "transactions", "goals", "fx"];
        var model = new TurnModel((c, t) => c == 0 ? Call("start_checklist", [])
            : c <= 13 ? SetStep(ids[c % 4], "doing", "n" + c)
            : Text("all steps checked"));
        await using var host = new Host(model);
        await host.SeedAsync(aAutoWrites: false);
        using var a = host.Session(UserA, "tA");
        a.Endpoint = ChecklistPath;

        var turn = await a.SendAsync("do my monthly checklist");

        Assert.True(turn.Ok, turn.Error);
        Assert.Equal(13, turn.Deltas.Count);
        // The model still had set_checklist_step on its 14th call (it was not left to write the call out as text).
        Assert.Contains("set_checklist_step", model.OfferedTools.ToList()[13]);

        // The same run on the plain chat loses its tools after 8 results: that is the cap the checklist agent must not share.
        var plainModel = new TurnModel((c, t) => c < 12 ? Load("budgeting") : Text("done"));
        await using var plainHost = new Host(plainModel);
        await plainHost.SeedAsync(aAutoWrites: false);
        using var plain = plainHost.Session(UserA, "tP");
        await plain.SendAsync("many calls");
        Assert.Empty(plainModel.OfferedTools.ToList()[9]);
    }

    [Fact]
    public void ChecklistDelta_ADeltaBeforeAnySnapshot_ChangesNothing_AndOddOperationsAreIgnored()
    {
        var patch = System.Text.Json.JsonDocument.Parse(
            "[{\"op\":\"replace\",\"path\":\"/steps/0/status\",\"value\":\"done\"}]").RootElement;
        var empty = FinanceApp.Web.Services.AgUi.Checklist.ChecklistDelta.Apply(null, patch);
        Assert.Empty(empty.Steps);

        var state = FinanceApp.Web.Services.AgUi.Checklist.ChecklistDefaults.ForMonth(new DateOnly(2026, 11, 16));
        var odd = System.Text.Json.JsonDocument.Parse("""
            [{"op":"remove","path":"/steps/0"},
             {"op":"replace","path":"/steps/99/status","value":"done"},
             {"op":"replace","path":"/steps/0/status","value":"banana"},
             {"op":"replace","path":"/steps/0/id","value":"hacked"},
             {"op":"replace","path":"/month","value":"x"},
             {"op":"replace","path":"/steps/1/status","value":"done"}]
            """).RootElement;

        var next = FinanceApp.Web.Services.AgUi.Checklist.ChecklistDelta.Apply(state, odd);

        Assert.Equal("todo", next.Steps[0].Status);
        Assert.Equal("budgets", next.Steps[0].Id);
        Assert.Equal("2026-11", next.Month);
        Assert.Equal("done", next.Steps[1].Status);          // the one operation that was valid
        Assert.Equal("todo", state.Steps[1].Status);         // the old state is never mutated
    }

    [Fact]
    public void ChecklistTools_ANoteIsBoundedAndStripsControlCharacters()
    {
        var tooLong = new string('x', 500);
        Assert.Equal(FinanceApp.Web.Services.AgUi.Checklist.ChecklistTools.MaxNoteChars,
            FinanceApp.Web.Services.AgUi.Checklist.ChecklistTools.CleanNote(tooLong).Length);
        Assert.Equal("ab", FinanceApp.Web.Services.AgUi.Checklist.ChecklistTools.CleanNote("a\u0000\nb"));
        Assert.Equal("", FinanceApp.Web.Services.AgUi.Checklist.ChecklistTools.CleanNote(null));
    }
}
