using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Components.AI;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// Turns the markdown a model writes into the <see cref="RichTextNode"/> tree that the Blazor AI components render
/// (with their own <c>sc-ai-rich-text__*</c> styles, so the chat follows the app theme). The package ships no markdown
/// parser, so this maps Markdig's syntax tree onto those nodes.
/// </summary>
/// <remarks>
/// <c>DisableHtml()</c> is load-bearing: raw HTML in a model response stays plain text and is never turned into markup.
/// Anything the mapper does not know is rendered as its text content rather than dropped.
/// </remarks>
public static class MarkdownRichTextMapper
{
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();

    public static IReadOnlyList<RichTextNode> Parse(string markdown)
    {
        var document = Markdown.Parse(markdown ?? "", Pipeline);
        var nodes = new List<RichTextNode>();
        foreach (var block in document)
        {
            AddBlock(block, nodes);
        }

        return nodes;
    }

    private static void AddBlock(Block block, List<RichTextNode> into)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var node = new HeadingNode(Math.Clamp(heading.Level, 1, 6));
                AddInlines(heading.Inline, node);
                into.Add(node);
                break;
            }
            case ParagraphBlock paragraph:
            {
                var node = new ParagraphNode();
                AddInlines(paragraph.Inline, node);
                into.Add(node);
                break;
            }
            case FencedCodeBlock fenced:
                into.Add(new CodeBlockNode(CodeText(fenced), string.IsNullOrWhiteSpace(fenced.Info) ? "" : fenced.Info!));
                break;
            case CodeBlock code:
                into.Add(new CodeBlockNode(CodeText(code), ""));
                break;
            case QuoteBlock quote:
            {
                var node = new BlockQuoteNode();
                AddBlocks(quote, node);
                into.Add(node);
                break;
            }
            case ListBlock list:
                into.Add(MapList(list));
                break;
            case ThematicBreakBlock:
                into.Add(new ThematicBreakNode());
                break;
            case Table table:
                into.Add(MapTable(table));
                break;
            case LeafBlock leaf:
            {
                // Unknown leaf (e.g. an HTML block): keep the text, never the markup.
                var node = new ParagraphNode();
                node.AddChild(new TextNode(leaf.Lines.ToString()));
                into.Add(node);
                break;
            }
            case ContainerBlock container:
                foreach (var child in container)
                {
                    AddBlock(child, into);
                }

                break;
        }
    }

    private static void AddBlocks(ContainerBlock container, RichTextNode parent)
    {
        var children = new List<RichTextNode>();
        foreach (var child in container)
        {
            AddBlock(child, children);
        }

        foreach (var child in children)
        {
            parent.AddChild(child);
        }
    }

    private static string CodeText(LeafBlock block) => block.Lines.ToString().TrimEnd('\r', '\n');

    private static ListNode MapList(ListBlock list)
    {
        int? start = null;
        if (list.IsOrdered && int.TryParse(list.OrderedStart, out var parsed))
        {
            start = parsed;
        }

        var node = new ListNode(list.IsOrdered, start);
        foreach (var child in list)
        {
            if (child is not ListItemBlock item)
            {
                continue;
            }

            var itemNode = new ListItemNode();
            foreach (var part in item)
            {
                if (part is ParagraphBlock paragraph && paragraph.Inline?.FirstChild is TaskList task)
                {
                    itemNode.Checked = task.Checked;
                }
            }

            AddBlocks(item, itemNode);
            node.AddChild(itemNode);
        }

        return node;
    }

    private static TableNode MapTable(Table table)
    {
        var node = new TableNode
        {
            Alignment = table.ColumnDefinitions
                .Select(c => c.Alignment switch
                {
                    TableColumnAlign.Left => TableColumnAlignment.Left,
                    TableColumnAlign.Center => TableColumnAlignment.Center,
                    TableColumnAlign.Right => TableColumnAlignment.Right,
                    _ => TableColumnAlignment.None,
                })
                .ToList(),
        };

        foreach (var rowBlock in table)
        {
            if (rowBlock is not TableRow row)
            {
                continue;
            }

            var rowNode = new TableRowNode();
            foreach (var cellBlock in row)
            {
                if (cellBlock is not TableCell cell)
                {
                    continue;
                }

                var cellNode = new TableCellNode();
                foreach (var part in cell)
                {
                    if (part is ParagraphBlock paragraph)
                    {
                        AddInlines(paragraph.Inline, cellNode);
                    }
                }

                rowNode.AddChild(cellNode);
            }

            node.AddChild(rowNode);
        }

        return node;
    }

    private static void AddInlines(ContainerInline? container, RichTextNode parent)
    {
        if (container is null)
        {
            return;
        }

        for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            AddInline(inline, parent);
        }
    }

    private static void AddInline(Inline inline, RichTextNode parent)
    {
        switch (inline)
        {
            case LiteralInline literal:
                parent.AddChild(new TextNode(literal.Content.ToString()));
                break;
            case CodeInline code:
                parent.AddChild(new InlineCodeNode(code.Content));
                break;
            case LineBreakInline lineBreak:
                parent.AddChild(lineBreak.IsHard ? new LineBreakNode() : new TextNode(" "));
                break;
            case HtmlEntityInline entity:
                parent.AddChild(new TextNode(entity.Transcoded.ToString()));
                break;
            case HtmlInline html:
                parent.AddChild(new TextNode(html.Tag));
                break;
            case TaskList:
                break; // already recorded as ListItemNode.Checked
            case EmphasisInline emphasis:
            {
                RichTextNode node = emphasis.DelimiterChar switch
                {
                    '~' => new StrikethroughNode(),
                    _ when emphasis.DelimiterCount >= 2 => new StrongNode(),
                    _ => new EmphasisNode(),
                };

                // Other delimiters (==marked==, ++inserted++) have no node: keep the text, drop the style.
                if (emphasis.DelimiterChar is '*' or '_' or '~')
                {
                    AddInlines(emphasis, node);
                    parent.AddChild(node);
                }
                else
                {
                    AddInlines(emphasis, parent);
                }

                break;
            }
            case LinkInline link when link.IsImage:
            {
                parent.AddChild(new ImageNode(link.Url ?? "", PlainText(link), link.Title ?? ""));
                break;
            }
            case LinkInline link:
            {
                var node = new LinkNode(link.Url ?? "", link.Title ?? "");
                AddInlines(link, node);
                parent.AddChild(node);
                break;
            }
            case AutolinkInline auto:
            {
                var node = new LinkNode(auto.Url, "");
                node.AddChild(new TextNode(auto.Url));
                parent.AddChild(node);
                break;
            }
            case ContainerInline other:
                AddInlines(other, parent);
                break;
        }
    }

    private static string PlainText(ContainerInline container)
    {
        var text = new System.Text.StringBuilder();
        for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    text.Append(literal.Content.ToString());
                    break;
                case CodeInline code:
                    text.Append(code.Content);
                    break;
                case ContainerInline nested:
                    text.Append(PlainText(nested));
                    break;
            }
        }

        return text.ToString();
    }
}
