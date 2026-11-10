using Microsoft.AspNetCore.Components.AI;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Tests;

/// <summary>
/// Frontend tools the way the Blazor AI docs show them: <c>UIAgentOptions.RegisterUIAction</c> makes the model's call a
/// <see cref="UIActionBlock"/>, the page runs it with <c>InvokeAsync()</c>, and the result goes back to the agent in the next request.
/// Driven through the real UIAgent / AgentContext with a scripted model (no server).
/// </summary>
public sealed class UiActionTests
{
    private sealed class Probe(params Func<IEnumerable<ChatResponseUpdate>>[] turns) : IChatClient
    {
        private int _next;
        public List<(List<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add((messages.ToList(), options));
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

    private static ChatResponseUpdate Update(params AIContent[] contents) => new(ChatRole.Assistant, [.. contents]);

    private static FunctionCallContent SetFilterCall(string id = "call-1")
        => new(id, "set_filter", new Dictionary<string, object?> { ["category"] = "Transport" });

    private static async Task<T?> WaitFor<T>(Func<T?> find) where T : class
    {
        for (var i = 0; i < 150; i++)
        {
            if (find() is { } found)
            {
                return found;
            }

            await Task.Delay(20);
        }

        return null;
    }

    [Fact]
    public async Task RegisterUIAction_TheModelsCallBecomesAUIActionBlock_ThatRunsOnceAndReturnsItsResult()
    {
        var calls = new List<string>();
        var setFilter = AIFunctionFactory.Create((string category) => { calls.Add(category); return $"filter set to {category}"; }, "set_filter", "Show one category.");
        var model = new Probe(
            () => [Update(SetFilterCall())],
            () => [Update(new TextContent("Showing Transport."))]);
        using var agent = new UIAgent(model, options => options.RegisterUIAction(setFilter));
        using var context = new AgentContext(agent);

        // The turn waits for the page to run the action, so it is not awaited until after InvokeAsync().
        var sending = context.SendMessageAsync("show transport", CancellationToken.None);
        var action = await WaitFor(() => context.Turns.SelectMany(t => t.ResponseBlocks).OfType<UIActionBlock>().FirstOrDefault());

        Assert.NotNull(action);
        Assert.Equal("set_filter", action.ToolName);
        Assert.False(action.IsComplete);
        Assert.Empty(calls);                                   // nothing runs until the page says so

        await action.InvokeAsync(CancellationToken.None);
        await action.InvokeAsync(CancellationToken.None);       // a second call must not run it again

        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.True(action.IsComplete);
        Assert.Equal(["Transport"], calls);

        // The model was asked again, and that request carries the result of the call it made.
        Assert.Equal(2, model.Requests.Count);
        var result = model.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.Equal("call-1", result.CallId);
        Assert.Contains("filter set to Transport", result.Result?.ToString());
    }

    [Fact]
    public async Task RegisterUIAction_TheFunctionIsOfferedToTheModelAsADeclaration_NotRunByTheClientChain()
    {
        var calls = 0;
        var setFilter = AIFunctionFactory.Create((string category) => { calls++; return "ok"; }, "set_filter", "Show one category.");
        var model = new Probe(() => [Update(new TextContent("hello"))]);
        using var agent = new UIAgent(model, options => options.RegisterUIAction(setFilter));
        using var context = new AgentContext(agent);

        await context.SendMessageAsync("hi", CancellationToken.None);

        var tools = Assert.Single(model.Requests).Options!.Tools!;
        Assert.Contains(tools, t => t.Name == "set_filter");
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ATextOnlyAnswer_NeedsNoAction()
    {
        var setFilter = AIFunctionFactory.Create((string category) => "ok", "set_filter", "Show one category.");
        var model = new Probe(() => [Update(new TextContent("hello"))]);
        using var agent = new UIAgent(model, options => options.RegisterUIAction(setFilter));
        using var context = new AgentContext(agent);

        await context.SendMessageAsync("hi", CancellationToken.None);

        Assert.DoesNotContain(context.Turns.SelectMany(t => t.ResponseBlocks), b => b is UIActionBlock);
    }
}
