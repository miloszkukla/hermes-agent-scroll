using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Hermes.Desktop.Views;

/// <summary>Render the transcript as selectable native text. Never resolve external images or HTML.</summary>
public sealed class MarkdownView : StackPanel
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml().UsePipeTables().UseAutoLinks().UseTaskLists().Build();

    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Markdown));

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != MarkdownProperty) return;
        Children.Clear();
        var text = Markdown;
        if (string.IsNullOrEmpty(text)) return;
        Spacing = 10;
        if (text.Length < 100_000)
        {
            try
            {
                var document = Markdig.Markdown.Parse(text, Pipeline);
                if (document.Descendants().Take(2501).Count() <= 2500 && document.Descendants<Block>().Take(501).Count() <= 500)
                {
                    RenderBlocks(document, this);
                    if (Children.Count > 0) return;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Children.Clear();
            }
        }
        Children.Add(Plain(text));
    }

    private static SelectableTextBlock Plain(string? text = null, string style = "Chat")
    {
        var block = new SelectableTextBlock
        {
            Text = text, TextWrapping = style == "Code" ? TextWrapping.NoWrap : TextWrapping.Wrap
        };
        block.Bind(TextBlock.FontFamilyProperty, new DynamicResourceExtension(style == "Code" ? "MonoFont" : "ChatFont"));
        block.Bind(TextBlock.FontSizeProperty, new DynamicResourceExtension(style + "TextSize"));
        block.Bind(TextBlock.LineHeightProperty, new DynamicResourceExtension(style + "LineHeight"));
        return block;
    }

    private static void RenderBlocks(ContainerBlock document, StackPanel target)
    {
        foreach (var block in document)
        {
            switch (block)
            {
                case Table table:
                    target.Children.Add(RenderTable(table));
                    break;
                case CodeBlock code:
                    target.Children.Add(Code(code.Lines.ToString(), (code as FencedCodeBlock)?.Info));
                    break;
                case ListBlock list:
                    var number = int.TryParse(list.OrderedStart, out int start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var content = new StackPanel { Spacing = 6 };
                        RenderBlocks(item, content);
                        var row = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8 };
                        row.Children.Add(Plain(list.IsOrdered ? $"{number++}." : "•"));
                        Grid.SetColumn(content, 1);
                        row.Children.Add(content);
                        target.Children.Add(row);
                    }
                    break;
                case QuoteBlock quote:
                    var nested = new StackPanel { Spacing = 8 };
                    RenderBlocks(quote, nested);
                    var border = new Border { Child = nested, Padding = new(12, 0), BorderThickness = new(3, 0, 0, 0) };
                    border.Bind(Border.BorderBrushProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AccentInk"));
                    target.Children.Add(border);
                    break;
                case LeafBlock leaf when leaf.Inline != null:
                    var label = leaf is HeadingBlock h ? Plain(style: "Heading" + Math.Clamp(h.Level, 1, 3)) : Plain();
                    if (leaf is HeadingBlock) label.FontWeight = FontWeight.SemiBold;
                    Format(leaf.Inline, label.Inlines!);
                    target.Children.Add(label);
                    break;
                case ThematicBreakBlock:
                    target.Children.Add(new Separator());
                    break;
                case LeafBlock raw:
                    target.Children.Add(Plain(raw.Lines.ToString()));
                    break;
            }
        }
    }

    private static void Format(ContainerInline container, InlineCollection output)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    output.Add(new Run(literal.Content.ToString()));
                    break;
                case CodeInline code:
                    var run = new Run(code.Content) { FontFamily = Ui.Font("MonoFont") };
                    run.Bind(TextElement.FontSizeProperty, new DynamicResourceExtension("ChatTextSize"));
                    run.Bind(TextElement.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Surface"));
                    output.Add(run);
                    break;
                case LineBreakInline:
                    output.Add(new LineBreak());
                    break;
                case HtmlEntityInline entity:
                    output.Add(new Run(entity.Transcoded.ToString()));
                    break;
                case HtmlInline html:
                    output.Add(new Run(html.Tag));
                    break;
                case AutolinkInline auto:
                    output.Add(new Run(auto.Url));
                    ExternalLink(auto.Url, output);
                    break;
                case TaskList task:
                    output.Add(new Run(task.Checked ? "☑ " : "☐ "));
                    break;
                case ContainerInline child:
                    Span span = child switch
                    {
                        EmphasisInline { DelimiterCount: 2 } => new Bold(),
                        EmphasisInline => new Italic(),
                        _ => new Span()
                    };
                    Format(child, span.Inlines);
                    output.Add(span);
                    if (child is LinkInline { Url: { Length: > 0 } url } link)
                    {
                        if (link.IsImage || !ExternalLink(url, output))
                        {
                            var address = new Run($" ({url})");
                            address.Bind(TextElement.FontSizeProperty, new DynamicResourceExtension("ChatCaptionSize"));
                            output.Add(address);
                        }
                    }
                    break;
            }
        }
    }

    internal static Uri? LinkTarget(string value)
    {
        if (value.Length > 4096 || value.Any(c => char.IsControl(c) || c == '\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Host.Length == 0) return null;
        return uri;
    }

    private static bool ExternalLink(string value, InlineCollection output)
    {
        var uri = LinkTarget(value);
        if (uri == null) return false;
        var button = Ui.Button("↗", (s, _) =>
        {
            if (s is Button source && TopLevel.GetTopLevel(source) is MainWindow owner)
                owner.Run(() => owner.OpenExternalAsync(uri));
        }, "compact");
        button.Padding = new Thickness(3, 0);
        button.MinHeight = 16;
        button.FontSize = 13;
        button.Bind(Button.ForegroundProperty, new DynamicResourceExtension("AccentInk"));
        Avalonia.Automation.AutomationProperties.SetName(button, "Review link to " + uri.IdnHost);
        ToolTip.SetTip(button, uri.AbsoluteUri);
        output.Add(new InlineUIContainer(button));
        return true;
    }

    private static ScrollViewer RenderTable(Table table)
    {
        var grid = new Grid();
        int columns = table.OfType<TableRow>().Select(r => r.Count).DefaultIfEmpty().Max();
        if (columns is < 1 or > 20) throw new InvalidDataException("Display this table as source.");
        for (int i = 0; i < columns; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        foreach (var row in table.OfType<TableRow>())
        {
            int index = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            int col = 0;
            foreach (var cell in row.OfType<TableCell>())
            {
                var content = new StackPanel { MaxWidth = 340 };
                RenderBlocks(cell, content);
                var block = new Border
                {
                    Padding = new(12, 6), Child = content, MinWidth = 85,
                    BorderThickness = new(col == 0 ? 1 : 0, index == 0 ? 1 : 0, 1, 1)
                };
                block.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Stroke"));
                if (row.IsHeader)
                {
                    block.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
                    foreach (var label in content.Children.OfType<TextBlock>()) label.FontWeight = FontWeight.SemiBold;
                }
                Grid.SetColumn(block, col++);
                Grid.SetRow(block, index);
                grid.Children.Add(block);
            }
        }
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = grid
        };
    }

    private static Border Code(string value, string? language)
    {
        var panel = new StackPanel { Spacing = 6 };
        var copy = Ui.Button("Copy", async (s, _) =>
        {
            if (s is Button button) await Ui.CopyAsync(button, value);
        }, "compact");
        var header = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        var title = Ui.Label(string.IsNullOrWhiteSpace(language) ? "CODE" : language.ToUpperInvariant(), "signal");
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        panel.Children.Add(header);
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = 500, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = Plain(value, "Code")
        });
        var result = new Border { Padding = new Thickness(14, 8, 14, 14), CornerRadius = new(6), Child = panel };
        result.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Code"));
        return result;
    }
}
