using System.Runtime.CompilerServices;
using FinanceApp.Core;
using FinanceApp.Core.Abstractions;
using FinanceApp.Web.Services;
using FinanceApp.Web.Services.AgUi;
using FinanceApp.Web.Services.AgUi.Persistence;
using Microsoft.AspNetCore.Components.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Tests;

/// <summary>
/// The saved chat of the persistence chat page: a finished exchange is written when the conversation is Idle, comes back through
/// <c>AgentContext.RestoreAsync</c> BEFORE anything subscribes (which is how MessageList sees it), and never crosses users.
/// A scripted fake model and EF InMemory: nothing here runs the real model or Postgres.
/// </summary>
public class ConversationPersistenceTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private sealed class Accessor(Guid? userId) : ICurrentUserAccessor
    {
        public Guid? UserId { get; } = userId;
    }

    private static DbContextOptions<FinanceDbContext> Options(string name)
        => new DbContextOptionsBuilder<FinanceDbContext>().UseInMemoryDatabase(name).Options;

    private static UserDbContextFactory Factory(DbContextOptions<FinanceDbContext> options, Guid user)
        => new(options, new Accessor(user));

    private static async Task<List<long>> SeqsAsync(DbContextOptions<FinanceDbContext> options, Guid user)
    {
        await using var db = new FinanceDbContext(options, new FixedCurrentUserAccessor(user));
        return await db.ConversationUpdates.OrderBy(u => u.Seq).Select(u => u.Seq).ToListAsync();
    }

    private static async Task<List<string>> JsonAsync(DbContextOptions<FinanceDbContext> options, Guid user)
    {
        await using var db = new FinanceDbContext(options, new FixedCurrentUserAccessor(user));
        return await db.ConversationUpdates.OrderBy(u => u.Seq).Select(u => u.Json).ToListAsync();
    }

    /// <summary>Streams: text, a tool call, its result, more text. Counts the requests it gets.</summary>
    private sealed class ScriptedClient : IChatClient
    {
        public int Calls;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Checking your **budget**. ") { MessageId = "m1" };
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("c1", "get_budget", new Dictionary<string, object?> { ["month"] = 11 })]) { MessageId = "m1" };
            yield return new ChatResponseUpdate(ChatRole.Tool, [new FunctionResultContent("c1", "spent 500 of 1000")]);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "You have used half.") { MessageId = "m2" };
            await Task.CompletedTask;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>First request: text and an approval request. Second request (after the decision): the result and a closing text.</summary>
    private sealed class ApprovalClient : IChatClient
    {
        public int Calls;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Calls++ == 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "I will add it. ") { MessageId = "m1" };
                var call = new FunctionCallContent("c1", "add_transaction", new Dictionary<string, object?> { ["amount"] = 5 });
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new ToolApprovalRequestContent("r1", call)]) { MessageId = "m1" };
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Tool, [new FunctionResultContent("c1", "saved")]);
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.") { MessageId = "m2" };
            }

            await Task.CompletedTask;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingClient : IChatClient
    {
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Starting. ") { MessageId = "m1" };
            await Task.CompletedTask;
            throw new InvalidOperationException("model failed");
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A page in miniature: thread + agent + context, saving bound; optionally restored first (as the page does before drawing).</summary>
    private sealed class Chat : IDisposable
    {
        private readonly IDisposable _save;

        public required DbConversationThread Thread { get; init; }

        public required UIAgent Agent { get; init; }

        public required AgentContext Context { get; init; }

        public static async Task<Chat> OpenAsync(DbContextOptions<FinanceDbContext> options, Guid user, string threadId, IChatClient model, bool markdown = false)
        {
            var thread = await DbConversationThread.LoadAsync(Factory(options, user), threadId);
            IChatClient client = markdown ? new MarkdownRichTextChatClient(model) : model;
            var agent = new UIAgent(client, o => o.Thread = thread);
            var context = new AgentContext(agent);
            await ConversationBinding.RestoreAsync(context, thread);
            var chat = new Chat(ConversationBinding.Bind(context, thread)) { Thread = thread, Agent = agent, Context = context };
            return chat;
        }

        private Chat(IDisposable save) => _save = save;

        public void Dispose()
        {
            _save.Dispose();
            Context.Dispose();
            Agent.Dispose();
        }
    }

    private static IEnumerable<ContentBlock> Blocks(AgentContext context) => context.Turns.SelectMany(t => t.ResponseBlocks);

    private static async Task<FunctionApprovalBlock> WaitForApprovalAsync(AgentContext context)
    {
        for (var i = 0; i < 200; i++)
        {
            if (Blocks(context).OfType<FunctionApprovalBlock>().FirstOrDefault() is { } found)
            {
                return found;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("no approval block appeared");
    }

    [Fact]
    public async Task AFinishedExchange_IsSaved_AndComesBackBeforeAnythingSubscribes()
    {
        var options = Options(nameof(AFinishedExchange_IsSaved_AndComesBackBeforeAnythingSubscribes));
        using (var first = await Chat.OpenAsync(options, UserA, "t1", new ScriptedClient(), markdown: true))
        {
            await first.Context.SendMessageAsync("budget?");
        }

        Assert.NotEmpty(await SeqsAsync(options, UserA));
        // The snapshots (RichTextContent) are derived from the text and are not stored.
        Assert.DoesNotContain(await JsonAsync(options, UserA), json => json.Contains("RichText", StringComparison.Ordinal));

        // A new circuit: nothing is live, the saved chat is put into the context first (this is the moment MessageList looks at Turns).
        var model = new ScriptedClient();
        using var second = await Chat.OpenAsync(options, UserA, "t1", model, markdown: true);

        Assert.True(second.Thread.HasHistory);
        var turn = Assert.Single(second.Context.Turns);
        var blocks = turn.ResponseBlocks.ToList();
        Assert.Contains(blocks, b => b is RichContentBlock r && r.RawText.Contains("Checking your", StringComparison.Ordinal));
        Assert.Contains(blocks, b => b is FunctionInvocationContentBlock f && f.ToolName == "get_budget" && f.HasResult);
        Assert.Equal(0, model.Calls);   // putting a chat back never calls the model
    }

    [Fact]
    public async Task NothingIsWritten_WhileAnApprovalWaits_ThenTheWholeExchangeIsSaved()
    {
        var options = Options(nameof(NothingIsWritten_WhileAnApprovalWaits_ThenTheWholeExchangeIsSaved));
        using var chat = await Chat.OpenAsync(options, UserA, "t1", new ApprovalClient());

        var sending = chat.Context.SendMessageAsync("add 5");
        var approval = await WaitForApprovalAsync(chat.Context);

        Assert.Empty(await SeqsAsync(options, UserA));   // the turn before the decision is complete, but the exchange is not

        approval.Approve();
        await sending;

        Assert.NotEmpty(await SeqsAsync(options, UserA));
    }

    [Fact]
    public async Task ARestoredApproval_ShowsTheAnswerGiven_WithoutCallingTheModel()
    {
        var options = Options(nameof(ARestoredApproval_ShowsTheAnswerGiven_WithoutCallingTheModel));
        using (var first = await Chat.OpenAsync(options, UserA, "t1", new ApprovalClient()))
        {
            var sending = first.Context.SendMessageAsync("add 5");
            (await WaitForApprovalAsync(first.Context)).Approve();
            await sending;
        }

        var model = new ApprovalClient();
        using var second = await Chat.OpenAsync(options, UserA, "t1", model);

        var approval = Assert.Single(Blocks(second.Context).OfType<FunctionApprovalBlock>());
        Assert.Equal(ApprovalStatus.Approved, approval.Status);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task ARestoredApproval_WithNoStoredAnswer_StaysPending()
    {
        var options = Options(nameof(ARestoredApproval_WithNoStoredAnswer_StaysPending));
        var factory = Factory(options, UserA);
        var thread = DbConversationThread.CreateEmpty(factory, "t1");
        thread.AppendUserMessage(new ChatMessage(ChatRole.User, "add 5"));
        var call = new FunctionCallContent("c1", "add_transaction", new Dictionary<string, object?> { ["amount"] = 5 });
        thread.AppendUpdate(new ChatResponseUpdate(ChatRole.Assistant, [new ToolApprovalRequestContent("r1", call)]) { MessageId = "m1" });
        thread.CompleteTurn();
        thread.CompleteExchange();

        using var chat = await Chat.OpenAsync(options, UserA, "t1", new ApprovalClient());

        Assert.Equal(ApprovalStatus.Pending, Assert.Single(Blocks(chat.Context).OfType<FunctionApprovalBlock>()).Status);
    }

    [Fact]
    public async Task AFailedRun_LeavesNothingSaved()
    {
        var options = Options(nameof(AFailedRun_LeavesNothingSaved));
        using (var chat = await Chat.OpenAsync(options, UserA, "t1", new ThrowingClient()))
        {
            try
            {
                await chat.Context.SendMessageAsync("hello");
            }
            catch (InvalidOperationException)
            {
                // the run's error is reported through the status; whether it also throws is not what this test is about
            }

            Assert.Equal(ConversationStatus.Error, chat.Context.Status);
        }

        Assert.Empty(await SeqsAsync(options, UserA));
        Assert.False((await DbConversationThread.LoadAsync(Factory(options, UserA), "t1")).HasHistory);
    }

    [Fact]
    public async Task AnotherUser_WithTheSameThreadId_GetsNothing()
    {
        var options = Options(nameof(AnotherUser_WithTheSameThreadId_GetsNothing));
        using (var first = await Chat.OpenAsync(options, UserA, "shared-id", new ScriptedClient()))
        {
            await first.Context.SendMessageAsync("budget?");
        }

        var other = await DbConversationThread.LoadAsync(Factory(options, UserB), "shared-id");

        Assert.False(other.HasHistory);
        Assert.Empty(other.GetUpdates());
        Assert.Empty(await SeqsAsync(options, UserB));
    }

    [Fact]
    public async Task ASecondExchange_ContinuesTheSequence()
    {
        var options = Options(nameof(ASecondExchange_ContinuesTheSequence));
        using (var first = await Chat.OpenAsync(options, UserA, "t1", new ScriptedClient()))
        {
            await first.Context.SendMessageAsync("one");
        }

        var afterOne = await SeqsAsync(options, UserA);

        using (var second = await Chat.OpenAsync(options, UserA, "t1", new ScriptedClient()))
        {
            await second.Context.SendMessageAsync("two");
        }

        var afterTwo = await SeqsAsync(options, UserA);
        Assert.True(afterTwo.Count > afterOne.Count);
        Assert.Equal(Enumerable.Range(0, afterTwo.Count).Select(i => (long)i), afterTwo);   // no gaps, no repeats
    }

    [Fact]
    public async Task TheStore_KeepsOneCurrentChatPerUser_AndNewChatReplacesIt()
    {
        var options = Options(nameof(TheStore_KeepsOneCurrentChatPerUser_AndNewChatReplacesIt));
        var storeA = new ConversationStore(Factory(options, UserA));
        var storeB = new ConversationStore(Factory(options, UserB));

        var first = await storeA.GetOrCreateCurrentThreadIdAsync();
        Assert.Equal(first, await storeA.GetOrCreateCurrentThreadIdAsync());

        var next = await storeA.StartNewAsync();
        Assert.NotEqual(first, next);
        Assert.Equal(next, await storeA.GetOrCreateCurrentThreadIdAsync());

        Assert.NotEqual(next, await storeB.GetOrCreateCurrentThreadIdAsync());   // the other user has a chat of their own
    }

    [Fact]
    public async Task NewChat_LeavesTheEarlierChatInTheDatabase()
    {
        var options = Options(nameof(NewChat_LeavesTheEarlierChatInTheDatabase));
        var store = new ConversationStore(Factory(options, UserA));
        var firstId = await store.GetOrCreateCurrentThreadIdAsync();
        using (var chat = await Chat.OpenAsync(options, UserA, firstId, new ScriptedClient()))
        {
            await chat.Context.SendMessageAsync("budget?");
        }

        var secondId = await store.StartNewAsync();

        Assert.True((await DbConversationThread.LoadAsync(Factory(options, UserA), firstId)).HasHistory);
        Assert.False((await DbConversationThread.LoadAsync(Factory(options, UserA), secondId)).HasHistory);
    }

    [Fact]
    public void TheTranscript_IsTextOnly_AndKeepsTheNewMessages()
    {
        var call = new FunctionCallContent("c1", "get_budget", new Dictionary<string, object?>());
        var transcript = NewMessagesOnlyChatClient.BuildTranscript(
        [
            new ChatMessage(ChatRole.User, "budget?"),
            new ChatMessage(ChatRole.Assistant, [new TextContent("Checking. "), call]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "500")]),
            new ChatMessage(ChatRole.Assistant, "Half used."),
            new ChatMessage(ChatRole.User, "and transport?"),
        ]);

        Assert.Equal(["budget?", "Checking. ", "Half used.", "and transport?"], transcript.Select(m => m.Text));
        Assert.All(transcript, m => Assert.All(m.Contents, c => Assert.IsType<TextContent>(c)));
    }

    [Fact]
    public void TheTranscript_IsCapped_ButTheNewMessageIsAlwaysSent()
    {
        var history = new List<ChatMessage>();
        for (var i = 0; i < 40; i++)
        {
            history.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i}"));
        }

        history.Add(new ChatMessage(ChatRole.User, "the new one"));

        var transcript = NewMessagesOnlyChatClient.BuildTranscript(history);

        Assert.Equal(NewMessagesOnlyChatClient.MaxTranscriptMessages + 1, transcript.Count);
        Assert.Equal("the new one", transcript[^1].Text);
        Assert.Equal("message 16", transcript[0].Text);   // the latest 24 of the 40 earlier messages
    }
}
