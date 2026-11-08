using System.Runtime.CompilerServices;
using FinanceApp.Web.Services.AgUi;
using Microsoft.AspNetCore.Components.AI;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Tests;

/// <summary>
/// /agui-chat renders the model's markdown through the Blazor AI components' own rich-text nodes (so the chat gets the
/// package's user/assistant layout and theme). These tests pin the markdown -> node mapping and the streaming wrapper.
/// </summary>
public sealed class MarkdownRichTextTests
{
    [Fact]
    public void Parse_HeadingParagraphAndInlineStyles()
    {
        var nodes = MarkdownRichTextMapper.Parse("## Title\n\nHello **bold** and *em* and `code` and ~~gone~~.");

        var heading = Assert.IsType<HeadingNode>(nodes[0]);
        Assert.Equal(2, heading.Level);
        Assert.Equal("Title", Assert.IsType<TextNode>(Assert.Single(heading.Children)).Text);

        var paragraph = Assert.IsType<ParagraphNode>(nodes[1]);
        Assert.Contains(paragraph.Children, c => c is StrongNode);
        Assert.Contains(paragraph.Children, c => c is EmphasisNode);
        Assert.Contains(paragraph.Children, c => c is StrikethroughNode);
        Assert.Equal("code", Assert.IsType<InlineCodeNode>(paragraph.Children.Single(c => c is InlineCodeNode)).Code);
        Assert.Equal("bold", Assert.IsType<TextNode>(Assert.Single(paragraph.Children.OfType<StrongNode>().Single().Children)).Text);
    }

    [Fact]
    public void Parse_ListsOrderedBulletAndTasks()
    {
        var nodes = MarkdownRichTextMapper.Parse("1. one\n2. two\n\n- [x] done\n- [ ] todo\n");

        var ordered = Assert.IsType<ListNode>(nodes[0]);
        Assert.True(ordered.Ordered);
        Assert.Equal(1, ordered.Start);
        Assert.Equal(2, ordered.Children.Count);

        var tasks = Assert.IsType<ListNode>(nodes[1]);
        Assert.False(tasks.Ordered);
        Assert.Equal([true, false], tasks.Children.Cast<ListItemNode>().Select(i => i.Checked).ToArray());
    }

    [Fact]
    public void Parse_TableKeepsRowsCellsAndAlignment()
    {
        var nodes = MarkdownRichTextMapper.Parse("| Item | Amount |\n|:-----|-------:|\n| Rent | 500 |\n| Food | 120 |\n");

        var table = Assert.IsType<TableNode>(Assert.Single(nodes));
        Assert.Equal([TableColumnAlignment.Left, TableColumnAlignment.Right], table.Alignment.ToArray());
        Assert.Equal(3, table.Children.Count);
        var row = Assert.IsType<TableRowNode>(table.Children[1]);
        Assert.Equal(2, row.Children.Count);
        Assert.Equal("Rent", Assert.IsType<TextNode>(Assert.Single(Assert.IsType<TableCellNode>(row.Children[0]).Children)).Text);
    }

    [Fact]
    public void Parse_CodeQuoteRuleAndLinks()
    {
        var nodes = MarkdownRichTextMapper.Parse("```py\nprint(1)\n```\n\n> quoted\n\n---\n\n[site](https://example.com \"t\") and https://example.org");

        var code = Assert.IsType<CodeBlockNode>(nodes[0]);
        Assert.Equal("py", code.Language);
        Assert.Equal("print(1)", code.Code);
        Assert.IsType<BlockQuoteNode>(nodes[1]);
        Assert.IsType<ThematicBreakNode>(nodes[2]);

        var links = Assert.IsType<ParagraphNode>(nodes[3]).Children.OfType<LinkNode>().ToList();
        Assert.Equal(["https://example.com", "https://example.org"], links.Select(l => l.Url).ToArray());
    }

    [Fact]
    public void Parse_RawHtmlStaysText_NeverMarkup()
    {
        var nodes = MarkdownRichTextMapper.Parse("<script>alert(1)</script>\n\nhi <b>there</b>");

        static IEnumerable<RichTextNode> All(RichTextNode n) => new[] { n }.Concat(n.Children.SelectMany(All));
        var flat = nodes.SelectMany(All).ToList();
        Assert.DoesNotContain(flat, n => n is HtmlNode);
        Assert.Contains(flat, n => n is TextNode t && t.Text.Contains("alert(1)"));
    }

    [Fact]
    public void Parse_EmptyOrWhitespaceGivesNoNodes()
    {
        Assert.Empty(MarkdownRichTextMapper.Parse(""));
        Assert.Empty(MarkdownRichTextMapper.Parse("   \n"));
    }

    [Fact]
    public async Task Client_StreamedChunksGetGrowingSnapshotsAndKeepTheText()
    {
        var inner = new ScriptedClient(
            Update("m1", ChatRole.Assistant, new TextContent("**Hel")),
            Update("m1", null, new TextContent("lo** world")),
            Update("m1", null, new FunctionCallContent("c1", "run_skill_script")));

        var updates = await Collect(new MarkdownRichTextChatClient(inner));

        var first = Assert.IsType<RichTextContent>(updates[0].Contents[0]);
        Assert.Equal("**Hel", first.Text);
        Assert.IsType<TextContent>(updates[0].Contents[1]);

        var second = Assert.IsType<RichTextContent>(updates[1].Contents[0]);
        Assert.Equal("**Hello** world", second.Text);
        var para = Assert.IsType<ParagraphNode>(Assert.Single(second.Nodes));
        Assert.Contains(para.Children, c => c is StrongNode);
        Assert.Equal("lo** world", Assert.IsType<TextContent>(updates[1].Contents[1]).Text);

        // A function call carries no text, so it is passed through untouched.
        Assert.IsType<FunctionCallContent>(Assert.Single(updates[2].Contents));
    }

    [Fact]
    public async Task Client_SnapshotsAreTrackedPerMessage_AndUserTextIsLeftAlone()
    {
        var inner = new ScriptedClient(
            Update("a", ChatRole.Assistant, new TextContent("one")),
            Update("b", ChatRole.Assistant, new TextContent("two")),
            Update("u", ChatRole.User, new TextContent("mine")));

        var updates = await Collect(new MarkdownRichTextChatClient(inner));

        Assert.Equal("one", Assert.IsType<RichTextContent>(updates[0].Contents[0]).Text);
        Assert.Equal("two", Assert.IsType<RichTextContent>(updates[1].Contents[0]).Text);
        Assert.IsType<TextContent>(Assert.Single(updates[2].Contents));
    }

    private static ChatResponseUpdate Update(string id, ChatRole? role, AIContent content) =>
        new() { MessageId = id, Role = role, Contents = [content] };

    private static async Task<List<ChatResponseUpdate>> Collect(IChatClient client)
    {
        var list = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            list.Add(u);
        }

        return list;
    }

    private sealed class ScriptedClient(params ChatResponseUpdate[] updates) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var u in updates)
            {
                yield return u;
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
