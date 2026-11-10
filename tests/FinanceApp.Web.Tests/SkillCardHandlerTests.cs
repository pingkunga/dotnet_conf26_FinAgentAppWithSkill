using Microsoft.AspNetCore.Components.AI;
using Microsoft.Extensions.AI;
using FinanceApp.Web.Services.AgUi;

namespace FinanceApp.Web.Tests;

/// <summary>
/// The skill calls that an <see cref="ISkillCardAdapter"/> accepts become <see cref="SkillCardBlock"/>s through one
/// <see cref="SkillCardHandler"/> registered with <c>UIAgentOptions.AddBlockHandler</c>, whether the call just runs or waits for
/// approval. Driven through the real UIAgent / AgentContext with a scripted model.
/// </summary>
public sealed class SkillCardHandlerTests
{
    private const string BudgetResult = "Groceries: $5.00 / $1,000.00 (1%)";
    private const string MonthsResult = "Months needed to reach 840000.00: 168 (balance then: 840000.00)";

    private static readonly string[] MonthsArgs = ["0", "5000", "0", "840000"];

    private static readonly ISkillCardAdapter[] Adapters = [new BudgetStatusAdapter(), new SavingsProjectionAdapter()];

    private static void Handlers(UIAgentOptions options) => options.AddBlockHandler(new SkillCardHandler(Adapters));

    /// <summary>A model that answers each request with the next scripted list of updates.</summary>
    private sealed class ScriptedClient(params Func<IEnumerable<ChatResponseUpdate>>[] turns) : IChatClient
    {
        private int _next;
        public int Calls => _next;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in turns[Math.Min(_next++, turns.Length - 1)]())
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

    private static FunctionCallContent Budget(string id = "call-1")
        => new(id, "run_skill_script", new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "check_budget_status" });

    private static FunctionCallContent Months(string id = "call-1")
        => new(id, "run_skill_script", new Dictionary<string, object?>
        {
            ["skillName"] = "savings-calculator",
            ["scriptName"] = "scripts/months-to-target.py",
            ["arguments"] = MonthsArgs,
        });

    private static ChatResponseUpdate Update(params AIContent[] contents) => new(ChatRole.Assistant, [.. contents]);

    // What a string result looks like after the AG-UI protocol: quoted JSON.
    private static FunctionResultContent Result(string id, string text) => new(id, System.Text.Json.JsonSerializer.Serialize(text));

    private static async Task<List<ContentBlock>> RunAsync(ScriptedClient client)
    {
        using var agent = new UIAgent(client, Handlers);
        var blocks = new List<ContentBlock>();
        await foreach (var block in agent.SendMessageAsync(new ChatMessage(ChatRole.User, "go")))
        {
            blocks.Add(block);
        }

        return blocks;
    }

    [Fact]
    public async Task AutoApprove_BudgetCall_BecomesASkillCardBlock_WithAProgressCard()
    {
        var blocks = await RunAsync(new ScriptedClient(() => [Update(Budget()), Update(Result("call-1", BudgetResult))]));

        var block = Assert.Single(blocks.OfType<SkillCardBlock>());
        Assert.True(block.HasResult);
        var row = Assert.Single(Assert.IsType<ProgressModel>(block.Card).Rows);
        Assert.Equal("Groceries", row.Label);
        Assert.DoesNotContain(blocks, b => b is FunctionInvocationContentBlock and not SkillCardBlock);   // no second, plain block for the same call
    }

    [Fact]
    public async Task AutoApprove_MonthsToTargetCall_BecomesASkillCardBlock_WithAChartCard()
    {
        var blocks = await RunAsync(new ScriptedClient(() => [Update(Months()), Update(Result("call-1", MonthsResult))]));

        var block = Assert.Single(blocks.OfType<SkillCardBlock>());
        Assert.True(block.HasResult);
        var chart = Assert.IsType<LineChartModel>(block.Card);
        Assert.Contains("168 months", chart.Summary);
        Assert.Equal(["Balance", "Target"], chart.Series.Select(s => s.Name));
    }

    [Fact]
    public async Task OtherCalls_KeepTheirPlainBlock()
    {
        var other = new FunctionCallContent("call-9", "load_skill", new Dictionary<string, object?> { ["skillName"] = "budgeting" });
        var otherScript = new FunctionCallContent("call-8", "run_skill_script", new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "add_transaction" });

        var blocks = await RunAsync(new ScriptedClient(() =>
        [
            Update(other), Update(Result("call-9", "text")),
            Update(otherScript), Update(Result("call-8", "ok")),
        ]));

        var plain = blocks.OfType<FunctionInvocationContentBlock>().ToList();
        Assert.Equal(2, plain.Count);
        Assert.All(plain, b => Assert.False(b is SkillCardBlock));
        Assert.All(plain, b => Assert.True(b.HasResult));
    }

    [Fact]
    public async Task AResultThatDoesNotFit_GivesTheTypedBlockButNoCard()
    {
        var blocks = await RunAsync(new ScriptedClient(() => [Update(Budget()), Update(Result("call-1", "No budgets set for 2026-11."))]));

        var block = Assert.Single(blocks.OfType<SkillCardBlock>());
        Assert.True(block.HasResult);
        Assert.Null(block.Card);        // the page shows the plain chip for it
    }

    [Fact]
    public async Task TwoCallsInARow_EachGetItsOwnBlockAndCard()
    {
        var blocks = await RunAsync(new ScriptedClient(() =>
        [
            Update(Budget("call-1")), Update(Result("call-1", BudgetResult)),
            Update(Budget("call-2")), Update(Result("call-2", BudgetResult)),
        ]));

        var typed = blocks.OfType<SkillCardBlock>().ToList();
        Assert.Equal(2, typed.Count);
        Assert.All(typed, b => Assert.NotNull(b.Card));
    }

    [Fact]
    public async Task ACallThatNeverGetsAResult_DoesNotStopTheNextOneFromBeingDrawn()
    {
        // A call whose result never arrives (rejected, say) followed by a new one in the same stream.
        var blocks = await RunAsync(new ScriptedClient(() =>
        [
            Update(Budget("call-1")),
            Update(Budget("call-2")), Update(Result("call-2", BudgetResult)),
        ]));

        var typed = blocks.OfType<SkillCardBlock>().ToList();
        Assert.Contains(typed, b => b.Call!.CallId == "call-2" && b.Card is not null);
    }

    [Fact]
    public async Task Approval_TheCardBlockIsTheInnerBlock_AndTheResultComesBackInANewTypedBlock()
    {
        var request = new ToolApprovalRequestContent("req-1", Budget());
        var client = new ScriptedClient(
            () => [Update(request)],
            () => [Update(Budget()), Update(Result("call-1", BudgetResult))]);   // what the server sends once the call has run
        using var agent = new UIAgent(client, Handlers);
        using var context = new AgentContext(agent);

        // The turn does not finish until the user decides, so it is not awaited before approving.
        var sending = context.SendMessageAsync("go", CancellationToken.None);
        FunctionApprovalBlock? approval = null;
        for (var i = 0; i < 100 && approval is null; i++)
        {
            approval = context.Turns.SelectMany(t => t.ResponseBlocks).OfType<FunctionApprovalBlock>().FirstOrDefault();
            await Task.Delay(20);
        }

        Assert.NotNull(approval);
        Assert.IsType<SkillCardBlock>(approval.InnerBlock);
        Assert.Equal(ApprovalStatus.Pending, approval.Status);

        approval.Approve();
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(10))));

        Assert.False(approval.HasResult);     // the approval card never carries the result: it arrives as its own block
        var drawn = context.Turns.SelectMany(t => t.ResponseBlocks).OfType<SkillCardBlock>().Single(b => b.HasResult);
        Assert.NotNull(drawn.Card);
        Assert.Equal(2, client.Calls);
    }

    /// <summary>A skill the page has never heard of: its adapter alone is enough for a card (no handler or page change).</summary>
    private sealed class DietAdapter : ISkillCardAdapter
    {
        public bool Accepts(FunctionCallContent call) => ScriptCall.TryRead(call.Arguments, out var c) && c.Is("diet", "calories");

        public CardModel? Read(FunctionCallContent call, string? resultText)
            => resultText is null ? null : new ProgressModel("Calories", [new ProgressRow("Today", resultText, 40m, CardLevel.Ok)]);
    }

    [Fact]
    public async Task ANewSkill_NeedsOnlyAnAdapter_ToGetACard()
    {
        var call = new FunctionCallContent("call-1", "run_skill_script", new Dictionary<string, object?> { ["skillName"] = "diet", ["scriptName"] = "calories" });
        var client = new ScriptedClient(() => [Update(call), Update(Result("call-1", "800 / 2000 kcal"))]);
        using var agent = new UIAgent(client, options => options.AddBlockHandler(new SkillCardHandler([.. Adapters, new DietAdapter()])));

        var blocks = new List<ContentBlock>();
        await foreach (var block in agent.SendMessageAsync(new ChatMessage(ChatRole.User, "go")))
        {
            blocks.Add(block);
        }

        var card = Assert.IsType<ProgressModel>(Assert.Single(blocks.OfType<SkillCardBlock>()).Card);
        Assert.Equal("800 / 2000 kcal", Assert.Single(card.Rows).Detail);
    }

    [Fact]
    public void Adapters_AcceptOnlyTheirOwnCall_AndGiveNoCardForAResultThatDoesNotFit()
    {
        var budget = new BudgetStatusAdapter();
        var savings = new SavingsProjectionAdapter();

        Assert.True(budget.Accepts(Budget()));
        Assert.False(budget.Accepts(Months()));
        Assert.True(savings.Accepts(Months()));
        Assert.False(savings.Accepts(Budget()));

        Assert.IsType<ProgressModel>(budget.Read(Budget(), BudgetResult));
        Assert.Null(budget.Read(Budget(), "No budgets set."));
        Assert.IsType<LineChartModel>(savings.Read(Months(), MonthsResult));
        Assert.Null(savings.Read(Months(), "Error: the target is not reached."));
    }
}
