using System;
using System.Globalization;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;
using Yomori.Services;
using MarkdownBlock = Markdig.Syntax.Block;

namespace Yomori.Views.Controls;

internal sealed class ReleaseNotesRenderer(string notes, Style borderStyle, Style codeStyle)
{
    private readonly FontFamily _codeFont = new("Cascadia Mono, Consolas");

    internal UIElement Render()
    {
        var content = RenderBlocks(ReleaseNotesMarkdown.Parse(notes));
        return content.Children.Count > 0 ? content : PlainText(notes);
    }

    internal static TextBlock PlainText(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        LineHeight = 22,
    };

    private StackPanel RenderBlocks(ContainerBlock container, bool bold = false)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var block in container)
        {
            if (block is not (LinkReferenceDefinition or LinkReferenceDefinitionGroup))
            {
                panel.Children.Add(RenderBlock(block, bold));
            }
        }

        return panel;
    }

    private UIElement RenderBlock(MarkdownBlock block, bool bold)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = RenderText(heading, bold: true);
                title.FontSize = heading.Level <= 2 ? 18 : 16;
                AutomationProperties.SetHeadingLevel(title, (AutomationHeadingLevel)heading.Level);
                return title;
            case ParagraphBlock paragraph:
                return RenderText(paragraph, bold);
            case CodeBlock code:
                var text = PlainText(code.Lines.ToString());
                text.FontFamily = _codeFont;
                return new Border { Style = codeStyle, Child = text };
            case ListBlock list:
                return RenderList(list);
            case QuoteBlock quote:
                return new Border
                {
                    Style = borderStyle,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 0, 0, 0),
                    Child = RenderBlocks(quote),
                };
            case ThematicBreakBlock:
                return new Border { Style = borderStyle, BorderThickness = new Thickness(0, 1, 0, 0) };
            case Table table:
                return RenderTable(table);
            default:
                // 保留未识别块的源码，供阅读和复制。
                return PlainText(block.Span.IsEmpty ? string.Empty : notes.Substring(block.Span.Start, block.Span.Length));
        }
    }

    private StackPanel RenderList(ListBlock list)
    {
        var panel = new StackPanel { Spacing = list.IsLoose ? 8 : 3 };
        var number = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 1;
        foreach (var block in list)
        {
            if (block is not ListItemBlock item)
            {
                continue;
            }

            var row = new Grid { ColumnSpacing = 7 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(PlainText(list.IsOrdered ? $"{number++}." : "•"));
            var content = RenderBlocks(item);
            Grid.SetColumn(content, 1);
            row.Children.Add(content);
            panel.Children.Add(row);
        }

        return panel;
    }

    private UIElement RenderTable(Table table)
    {
        var columns = ReleaseNotesMarkdown.GetTableColumnCount(table);
        if (columns == 0)
        {
            return PlainText(notes.Substring(table.Span.Start, table.Span.Length));
        }

        var minimumWidth = 120d * columns;
        var grid = new Grid { Width = minimumWidth };
        for (var i = 0; i < columns; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
        }

        foreach (var block in table)
        {
            if (block is not TableRow row)
            {
                continue;
            }

            var rowIndex = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var columnIndex = 0;
            foreach (var cellBlock in row)
            {
                if (cellBlock is not TableCell cell || columnIndex == columns)
                {
                    continue;
                }

                var border = new Border
                {
                    Style = borderStyle,
                    BorderThickness = new Thickness(columnIndex == 0 ? 1 : 0, rowIndex == 0 ? 1 : 0, 1, 1),
                    Padding = new Thickness(8, 5, 8, 5),
                    Child = RenderBlocks(cell, row.IsHeader),
                };
                Grid.SetRow(border, rowIndex);
                Grid.SetColumn(border, columnIndex++);
                grid.Children.Add(border);
            }
        }

        var scroll = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            ZoomMode = ZoomMode.Disabled,
            Content = grid,
        };
        scroll.SizeChanged += (_, args) => grid.Width = Math.Max(minimumWidth, args.NewSize.Width);
        return scroll;
    }

    private TextBlock RenderText(LeafBlock leaf, bool bold)
    {
        var text = PlainText(string.Empty);
        if (bold)
        {
            text.FontWeight = FontWeights.SemiBold;
        }

        if (leaf.Inline is { } inline)
        {
            AppendInlines(text.Inlines, inline);
        }
        else
        {
            text.Text = leaf.Lines.ToString();
        }

        return text;
    }

    private void AppendInlines(InlineCollection target, ContainerInline source, bool allowLinks = true)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new Run { Text = literal.Content.ToString() });
                    break;
                case HtmlEntityInline entity:
                    target.Add(new Run { Text = entity.Transcoded.ToString() });
                    break;
                case CodeInline code:
                    target.Add(new Run { Text = code.Content, FontFamily = _codeFont });
                    break;
                case LineBreakInline lineBreak:
                    target.Add(lineBreak.IsHard ? new LineBreak() : new Run { Text = " " });
                    break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterChar == '~')
                    {
                        span.TextDecorations = TextDecorations.Strikethrough;
                    }
                    else if (emphasis.DelimiterCount == 2)
                    {
                        span.FontWeight = FontWeights.Bold;
                    }
                    else
                    {
                        span.FontStyle = FontStyle.Italic;
                    }

                    AppendInlines(span.Inlines, emphasis, allowLinks);
                    target.Add(span);
                    break;
                case LinkInline link:
                    var uri = allowLinks && !link.IsImage
                        ? ReleaseNotesMarkdown.GetWebLink(link.GetDynamicUrl?.Invoke() ?? link.Url) : null;
                    if (uri is null)
                    {
                        AppendInlines(target, link, allowLinks: false);
                        break;
                    }

                    var hyperlink = new Hyperlink { NavigateUri = uri };
                    AppendInlines(hyperlink.Inlines, link, allowLinks: false);
                    target.Add(hyperlink);
                    break;
                case AutolinkInline autoLink:
                    var label = new Run { Text = autoLink.Url };
                    if (allowLinks && ReleaseNotesMarkdown.GetWebLink(autoLink.Url) is { } address)
                    {
                        var autoHyperlink = new Hyperlink { NavigateUri = address };
                        autoHyperlink.Inlines.Add(label);
                        target.Add(autoHyperlink);
                    }
                    else
                    {
                        target.Add(label);
                    }

                    break;
                case ContainerInline nested:
                    AppendInlines(target, nested, allowLinks);
                    break;
                default:
                    if (!inline.Span.IsEmpty)
                    {
                        target.Add(new Run { Text = notes.Substring(inline.Span.Start, inline.Span.Length) });
                    }

                    break;
            }
        }
    }
}
