using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Explorer.App.Views;

/// <summary>One heading of a Markdown document, for the outline beside the preview.</summary>
public sealed class MarkdownHeading
{
    public MarkdownHeading(int level, string text, string slug, Block block)
    {
        Level = level;
        Text = text;
        Slug = slug;
        Block = block;
    }

    /// <summary>1 for <c>#</c> through 6 for <c>######</c>.</summary>
    public int Level { get; }

    /// <summary>The heading as plain text, markup removed.</summary>
    public string Text { get; }

    /// <summary>GitHub-style anchor, so <c>[x](#some-heading)</c> links can jump to it.</summary>
    public string Slug { get; }

    /// <summary>The paragraph the heading was drawn as.</summary>
    public Block Block { get; }

    /// <summary>Outline indent: the shallowest level in the document sits flush left.</summary>
    public Thickness Indent { get; internal set; }

    /// <summary>Top-level headings read a little heavier in the outline.</summary>
    public FontWeight Weight => Level <= 1 ? FontWeights.SemiBold : FontWeights.Normal;
}

/// <summary>A rendered Markdown file: the document and its headings in order.</summary>
public sealed record MarkdownResult(FlowDocument Document, IReadOnlyList<MarkdownHeading> Headings);

/// <summary>
/// Turns Markdown into a WPF <see cref="FlowDocument"/>, keeping a list of the headings.
/// </summary>
/// <remarks>
/// <para>
/// Drawn by the app rather than by a preview handler because the outline has to scroll the
/// document to a heading, and a handler's window belongs to another process that offers no
/// way to do that. It also means Markdown looks the same on a PC without PowerToys, and
/// follows the app's light and dark palette.
/// </para>
/// <para>
/// Covers what README-style files use: ATX and setext headings, paragraphs, emphasis,
/// strikethrough, inline and fenced code, block quotes, nested bullet / numbered / task
/// lists, GitHub tables, rules, links, autolinks and local images. Raw HTML is shown as
/// text and reference-style links are left as written; neither is common in the files
/// this is for. Colours are resource references, so a theme switch repaints it.
/// </para>
/// </remarks>
public static class MarkdownRenderer
{
    private const string MonoFont = "Cascadia Mono, Consolas, Malgun Gothic";

    private static readonly Regex AtxHeading = new(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$", RegexOptions.Compiled);
    private static readonly Regex SetextUnderline = new(@"^ {0,3}(=+|-+)[ \t]*$", RegexOptions.Compiled);
    private static readonly Regex Rule = new(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.Compiled);
    private static readonly Regex Fence = new(@"^ {0,3}(`{3,}|~{3,})(.*)$", RegexOptions.Compiled);
    private static readonly Regex ListMarker = new(@"^( *)([-*+]|\d{1,9}[.)])(?:[ \t]+(.*))?$", RegexOptions.Compiled);
    private static readonly Regex TableSeparator = new(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$", RegexOptions.Compiled);
    private static readonly Regex Quote = new(@"^ {0,3}> ?(.*)$", RegexOptions.Compiled);
    private static readonly Regex TaskBox = new(@"^\[([ xX])\][ \t]+(.*)$", RegexOptions.Compiled);

    private static readonly Regex InlineToken = new(
        @"(?<code>(?<ticks>`+)(?<ctext>.+?)\k<ticks>)" +
        @"|(?<img>!\[(?<ialt>[^\]]*)\]\((?<isrc>[^)\s]+)(?:\s+""[^""]*"")?\))" +
        @"|(?<link>\[(?<ltext>(?:[^\[\]]|\[[^\]]*\])*)\]\((?<lhref>[^)\s]+)(?:\s+""[^""]*"")?\))" +
        @"|(?<auto><(?<aurl>(?:https?|mailto):[^>\s]+)>)" +
        @"|(?<bold>\*\*(?<b1>(?=\S).+?(?<=\S))\*\*|__(?<b2>(?=\S).+?(?<=\S))__)" +
        @"|(?<strike>~~(?<s>(?=\S).+?(?<=\S))~~)" +
        @"|(?<ital>\*(?<i1>(?=[^\s*]).*?(?<=[^\s*]))\*|(?<![\p{L}\p{N}])_(?<i2>(?=[^\s_]).*?(?<=[^\s_]))_(?![\p{L}\p{N}]))" +
        @"|(?<url>\bhttps?://[^\s<>()]+[^\s<>().,;:!?""'])" +
        @"|(?<esc>\\(?<e>[\\`*_{}\[\]()#+\-.!|~>]))",
        RegexOptions.Compiled);

    /// <summary>Renders <paramref name="markdown"/>. Must run on the UI thread.</summary>
    /// <param name="baseDirectory">Folder relative image and file links resolve against.</param>
    public static MarkdownResult Render(string markdown, string? baseDirectory)
    {
        var document = new FlowDocument
        {
            FontSize = 14,
            PagePadding = new Thickness(28, 18, 28, 28),
            TextAlignment = TextAlignment.Left,
            IsHyphenationEnabled = false,
            LineHeight = double.NaN,
        };
        document.SetResourceReference(FlowDocument.FontFamilyProperty, "AppFontFamily");
        document.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");

        var context = new RenderContext(baseDirectory);
        string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var block in ParseBlocks(lines, context, topLevel: true)) document.Blocks.Add(block);

        int shallowest = 6;
        foreach (var heading in context.Headings) shallowest = Math.Min(shallowest, heading.Level);
        foreach (var heading in context.Headings) heading.Indent = new Thickness((heading.Level - shallowest) * 14, 0, 0, 0);

        return new MarkdownResult(document, context.Headings);
    }

    private sealed class RenderContext(string? baseDirectory)
    {
        public string? BaseDirectory { get; } = baseDirectory;
        public List<MarkdownHeading> Headings { get; } = [];
        public Dictionary<string, int> Slugs { get; } = new(StringComparer.Ordinal);
    }

    // ---------------------------------------------------------------- blocks

    private static List<Block> ParseBlocks(IReadOnlyList<string> lines, RenderContext context, bool topLevel)
    {
        var blocks = new List<Block>();
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(MakeParagraph(paragraph, context));
            paragraph.Clear();
        }

        int i = 0;
        while (i < lines.Count)
        {
            string line = lines[i];

            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                i++;
                continue;
            }

            // A setext underline turns the paragraph above it into a heading.
            if (paragraph.Count > 0 && SetextUnderline.Match(line) is { Success: true } setext &&
                !(setext.Groups[1].Value[0] == '-' && paragraph.Count == 0))
            {
                int level = setext.Groups[1].Value[0] == '=' ? 1 : 2;
                blocks.Add(MakeHeading(level, string.Join(" ", paragraph).Trim(), context, topLevel));
                paragraph.Clear();
                i++;
                continue;
            }

            if (Fence.Match(line) is { Success: true } fence)
            {
                FlushParagraph();
                string marker = fence.Groups[1].Value;
                var code = new List<string>();
                i++;
                while (i < lines.Count && !IsClosingFence(lines[i], marker))
                {
                    code.Add(lines[i]);
                    i++;
                }

                i++;   // the closing fence, or the end of the file
                blocks.Add(MakeCodeBlock(code));
                continue;
            }

            if (AtxHeading.Match(line) is { Success: true } atx)
            {
                FlushParagraph();
                blocks.Add(MakeHeading(atx.Groups[1].Value.Length, atx.Groups[2].Value, context, topLevel));
                i++;
                continue;
            }

            if (Rule.IsMatch(line))
            {
                FlushParagraph();
                blocks.Add(MakeRule());
                i++;
                continue;
            }

            if (Quote.IsMatch(line))
            {
                FlushParagraph();
                var quoted = new List<string>();
                while (i < lines.Count && !string.IsNullOrWhiteSpace(lines[i]))
                {
                    var match = Quote.Match(lines[i]);
                    quoted.Add(match.Success ? match.Groups[1].Value : lines[i]);   // lazy continuation
                    i++;
                }

                blocks.Add(MakeQuote(ParseBlocks(quoted, context, topLevel: false)));
                continue;
            }

            if (ListMarker.Match(line) is { Success: true } && (paragraph.Count == 0 || StartsListInParagraph(line)))
            {
                FlushParagraph();
                blocks.Add(ParseList(lines, ref i, context));
                continue;
            }

            if (line.Contains('|') && i + 1 < lines.Count && TableSeparator.IsMatch(lines[i + 1]) && lines[i + 1].Contains('-'))
            {
                FlushParagraph();
                blocks.Add(ParseTable(lines, ref i, context));
                continue;
            }

            // Indented code: four spaces, not continuing a paragraph.
            if (paragraph.Count == 0 && (line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t')))
            {
                var code = new List<string>();
                while (i < lines.Count && (lines[i].StartsWith("    ", StringComparison.Ordinal) ||
                                           lines[i].StartsWith('\t') || string.IsNullOrWhiteSpace(lines[i])))
                {
                    code.Add(lines[i].StartsWith('\t') ? lines[i][1..] : lines[i].Length >= 4 ? lines[i][4..] : string.Empty);
                    i++;
                }

                while (code.Count > 0 && string.IsNullOrWhiteSpace(code[^1])) code.RemoveAt(code.Count - 1);
                blocks.Add(MakeCodeBlock(code));
                continue;
            }

            paragraph.Add(line);
            i++;
        }

        FlushParagraph();
        return blocks;
    }

    /// <summary>Inside a paragraph only a bullet or "1." starts a list, as in CommonMark.</summary>
    private static bool StartsListInParagraph(string line)
    {
        var match = ListMarker.Match(line);
        if (!match.Success || match.Groups[3].Value.Length == 0) return false;
        string marker = match.Groups[2].Value;
        return !char.IsDigit(marker[0]) || marker.StartsWith("1", StringComparison.Ordinal) && marker.Length == 2;
    }

    private static bool IsClosingFence(string line, string opening)
    {
        string trimmed = line.Trim();
        return trimmed.Length >= opening.Length && trimmed[0] == opening[0] &&
               trimmed.TrimEnd(opening[0]).Length == 0;
    }

    private static Block ParseList(IReadOnlyList<string> lines, ref int i, RenderContext context)
    {
        var first = ListMarker.Match(lines[i]);
        int indent = first.Groups[1].Value.Length;
        bool ordered = char.IsDigit(first.Groups[2].Value[0]);

        var list = new List
        {
            MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 4, 0, 8),
            Padding = new Thickness(26, 0, 0, 0),
        };
        if (ordered && int.TryParse(first.Groups[2].Value.TrimEnd('.', ')'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int start))
            list.StartIndex = Math.Max(1, start);

        while (i < lines.Count)
        {
            var marker = ListMarker.Match(lines[i]);
            if (!marker.Success || marker.Groups[1].Value.Length != indent ||
                char.IsDigit(marker.Groups[2].Value[0]) != ordered)
            {
                break;
            }

            // The item's own text, then every line indented under it (its continuation and
            // any nested list), de-indented so the nested part parses on its own.
            int contentIndent = marker.Groups[1].Value.Length + marker.Groups[2].Value.Length + 1;
            var itemLines = new List<string> { marker.Groups[3].Value };
            i++;

            bool blankSeen = false;
            while (i < lines.Count)
            {
                string next = lines[i];
                if (string.IsNullOrWhiteSpace(next))
                {
                    blankSeen = true;
                    itemLines.Add(string.Empty);
                    i++;
                    continue;
                }

                int leading = next.Length - next.TrimStart(' ').Length;
                bool nestedOrContinuation = leading > indent;
                bool lazy = !blankSeen && leading <= indent && !ListMarker.IsMatch(next) &&
                            !AtxHeading.IsMatch(next) && !Fence.IsMatch(next) && !Quote.IsMatch(next);

                if (!nestedOrContinuation && !lazy) break;

                itemLines.Add(nestedOrContinuation ? next[Math.Min(leading, Math.Max(contentIndent, indent + 2))..] : next);
                blankSeen = false;
                i++;
            }

            while (itemLines.Count > 1 && itemLines[^1].Length == 0) itemLines.RemoveAt(itemLines.Count - 1);

            var item = new ListItem();
            var task = TaskBox.Match(itemLines[0]);
            if (task.Success) itemLines[0] = task.Groups[2].Value;

            var blocks = ParseBlocks(itemLines, context, topLevel: false);
            foreach (var block in blocks)
            {
                // List paragraphs sit tight, as GitHub draws them.
                if (block is Paragraph p) p.Margin = new Thickness(0, 1, 0, 1);
                item.Blocks.Add(block);
            }

            if (task.Success)
            {
                if (item.Blocks.FirstBlock is not Paragraph head)
                {
                    head = new Paragraph { Margin = new Thickness(0, 1, 0, 1) };
                    item.Blocks.InsertBefore(item.Blocks.FirstBlock, head);
                }

                bool done = task.Groups[1].Value is "x" or "X";
                head.Inlines.InsertBefore(head.Inlines.FirstInline, new Run(done ? "☑ " : "☐ "));
                list.MarkerStyle = TextMarkerStyle.None;
            }

            if (item.Blocks.Count == 0) item.Blocks.Add(new Paragraph());
            list.ListItems.Add(item);
        }

        return list;
    }

    private static Block ParseTable(IReadOnlyList<string> lines, ref int i, RenderContext context)
    {
        string[] header = SplitRow(lines[i]);
        string[] alignSpec = SplitRow(lines[i + 1]);
        i += 2;

        var rows = new List<string[]>();
        while (i < lines.Count && !string.IsNullOrWhiteSpace(lines[i]) && lines[i].Contains('|'))
        {
            rows.Add(SplitRow(lines[i]));
            i++;
        }

        int columns = header.Length;
        var alignments = new TextAlignment[columns];
        for (int c = 0; c < columns; c++)
        {
            string spec = c < alignSpec.Length ? alignSpec[c].Trim() : string.Empty;
            alignments[c] = spec.StartsWith(':') && spec.EndsWith(':') ? TextAlignment.Center
                : spec.EndsWith(':') ? TextAlignment.Right
                : TextAlignment.Left;
        }

        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 6, 0, 12) };
        table.SetResourceReference(Table.BorderBrushProperty, "CardStrokeBrush");
        table.BorderThickness = new Thickness(1, 1, 0, 0);
        for (int c = 0; c < columns; c++) table.Columns.Add(new TableColumn());

        var group = new TableRowGroup();
        group.Rows.Add(MakeRow(header, alignments, context, isHeader: true));
        foreach (var row in rows) group.Rows.Add(MakeRow(row, alignments, context, isHeader: false));
        table.RowGroups.Add(group);
        return table;
    }

    private static TableRow MakeRow(string[] cells, TextAlignment[] alignments, RenderContext context, bool isHeader)
    {
        var row = new TableRow();
        if (isHeader) row.SetResourceReference(TableRow.BackgroundProperty, "SubtleHoverBrush");

        for (int c = 0; c < alignments.Length; c++)
        {
            var paragraph = new Paragraph { Margin = new Thickness(0), TextAlignment = alignments[c] };
            AddInlines(paragraph.Inlines, c < cells.Length ? cells[c].Trim() : string.Empty, context);
            if (isHeader) paragraph.FontWeight = FontWeights.SemiBold;

            var cell = new TableCell(paragraph)
            {
                Padding = new Thickness(10, 5, 10, 5),
                BorderThickness = new Thickness(0, 0, 1, 1),
            };
            cell.SetResourceReference(TableCell.BorderBrushProperty, "CardStrokeBrush");
            row.Cells.Add(cell);
        }

        return row;
    }

    /// <summary>Splits a table row on pipes that are not escaped and not inside code.</summary>
    private static string[] SplitRow(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal)) trimmed = trimmed[..^1];

        var cells = new List<string>();
        var current = new StringBuilder();
        bool inCode = false;
        for (int k = 0; k < trimmed.Length; k++)
        {
            char ch = trimmed[k];
            if (ch == '\\' && k + 1 < trimmed.Length && trimmed[k + 1] == '|')
            {
                current.Append('|');
                k++;
            }
            else if (ch == '`')
            {
                inCode = !inCode;
                current.Append(ch);
            }
            else if (ch == '|' && !inCode)
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        cells.Add(current.ToString());
        return cells.ToArray();
    }

    // ---------------------------------------------------------------- block builders

    private static Block MakeHeading(int level, string markdown, RenderContext context, bool topLevel)
    {
        double size = level switch { 1 => 26, 2 => 21, 3 => 17.5, 4 => 15.5, _ => 14 };
        var paragraph = new Paragraph
        {
            FontSize = size,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, level <= 2 ? 22 : 16, 0, level <= 2 ? 10 : 6),
        };

        if (level <= 2)
        {
            // The rule under h1 and h2 that GitHub draws.
            paragraph.Padding = new Thickness(0, 0, 0, 6);
            paragraph.BorderThickness = new Thickness(0, 0, 0, 1);
            paragraph.SetResourceReference(Paragraph.BorderBrushProperty, "CardStrokeBrush");
        }

        if (level == 6) paragraph.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");

        AddInlines(paragraph.Inlines, markdown.Trim(), context);

        string text = PlainText(markdown).Trim();
        string slug = UniqueSlug(Slugify(text), context);

        // Only the document's own headings go in the outline, not ones inside a quote or a
        // list item, which GitHub does not number either.
        if (topLevel && text.Length > 0) context.Headings.Add(new MarkdownHeading(level, text, slug, paragraph));
        paragraph.Tag = slug;
        return paragraph;
    }

    private static Paragraph MakeParagraph(List<string> lines, RenderContext context)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 10), LineHeight = 22 };

        for (int k = 0; k < lines.Count; k++)
        {
            string line = lines[k];

            // Two trailing spaces or a backslash end a line hard; otherwise lines join with
            // a space, as GitHub renders them.
            bool hard = line.EndsWith("  ", StringComparison.Ordinal) || line.EndsWith('\\');
            string content = line.TrimEnd();
            if (content.EndsWith('\\')) content = content[..^1];
            if (k > 0) content = content.TrimStart();

            AddInlines(paragraph.Inlines, content, context);

            if (k < lines.Count - 1)
            {
                if (hard) paragraph.Inlines.Add(new LineBreak());
                else paragraph.Inlines.Add(new Run(" "));
            }
        }

        return paragraph;
    }

    private static Block MakeCodeBlock(List<string> lines)
    {
        var paragraph = new Paragraph
        {
            FontFamily = new FontFamily(MonoFont),
            FontSize = 13,
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 4, 0, 12),
            LineHeight = 19,
        };
        paragraph.SetResourceReference(Paragraph.BackgroundProperty, "SubtleHoverBrush");

        for (int k = 0; k < lines.Count; k++)
        {
            paragraph.Inlines.Add(new Run(lines[k].Replace("\t", "    ")));
            if (k < lines.Count - 1) paragraph.Inlines.Add(new LineBreak());
        }

        return paragraph;
    }

    private static Block MakeQuote(List<Block> inner)
    {
        var section = new Section
        {
            Padding = new Thickness(14, 2, 0, 2),
            Margin = new Thickness(0, 4, 0, 12),
            BorderThickness = new Thickness(3, 0, 0, 0),
        };
        section.SetResourceReference(Section.BorderBrushProperty, "CardStrokeBrush");
        section.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
        foreach (var block in inner) section.Blocks.Add(block);
        if (section.Blocks.LastBlock is Paragraph last) last.Margin = new Thickness(0);
        return section;
    }

    private static Block MakeRule()
    {
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 10, 0, 14),
            BorderThickness = new Thickness(0, 0, 0, 2),
            FontSize = 1,
        };
        paragraph.SetResourceReference(Paragraph.BorderBrushProperty, "CardStrokeBrush");
        return paragraph;
    }

    // ---------------------------------------------------------------- inlines

    private static void AddInlines(InlineCollection target, string text, RenderContext context)
    {
        int position = 0;
        foreach (Match match in InlineToken.Matches(text))
        {
            if (match.Index < position) continue;
            if (match.Index > position) target.Add(new Run(text[position..match.Index]));
            position = match.Index + match.Length;

            if (match.Groups["code"].Success)
            {
                var run = new Run(match.Groups["ctext"].Value.Trim())
                {
                    FontFamily = new FontFamily(MonoFont),
                    FontSize = 12.5,
                };
                run.SetResourceReference(TextElement.BackgroundProperty, "SubtleHoverBrush");
                target.Add(run);
            }
            else if (match.Groups["img"].Success)
            {
                target.Add(MakeImage(match.Groups["ialt"].Value, match.Groups["isrc"].Value, context));
            }
            else if (match.Groups["link"].Success)
            {
                var link = MakeLink(match.Groups["lhref"].Value, context);
                AddInlines(link.Inlines, match.Groups["ltext"].Value, context);
                target.Add(link);
            }
            else if (match.Groups["auto"].Success || match.Groups["url"].Success)
            {
                string url = match.Groups["auto"].Success ? match.Groups["aurl"].Value : match.Groups["url"].Value;
                var link = MakeLink(url, context);
                link.Inlines.Add(new Run(url));
                target.Add(link);
            }
            else if (match.Groups["bold"].Success)
            {
                var bold = new Bold();
                AddInlines(bold.Inlines, match.Groups["b1"].Success ? match.Groups["b1"].Value : match.Groups["b2"].Value, context);
                target.Add(bold);
            }
            else if (match.Groups["strike"].Success)
            {
                var span = new Span { TextDecorations = TextDecorations.Strikethrough };
                AddInlines(span.Inlines, match.Groups["s"].Value, context);
                target.Add(span);
            }
            else if (match.Groups["ital"].Success)
            {
                var italic = new Italic();
                AddInlines(italic.Inlines, match.Groups["i1"].Success ? match.Groups["i1"].Value : match.Groups["i2"].Value, context);
                target.Add(italic);
            }
            else if (match.Groups["esc"].Success)
            {
                target.Add(new Run(match.Groups["e"].Value));
            }
        }

        if (position < text.Length) target.Add(new Run(text[position..]));
    }

    private static Hyperlink MakeLink(string href, RenderContext context)
    {
        var link = new Hyperlink { Tag = href, Cursor = System.Windows.Input.Cursors.Hand };
        link.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");

        // Hyperlink only navigates by itself inside a navigation host; the preview handles
        // the click: an anchor scrolls to its heading, anything else opens with the shell.
        if (Uri.TryCreate(ResolveTarget(href, context), UriKind.Absolute, out var uri)) link.NavigateUri = uri;
        return link;
    }

    /// <summary>A link target as something the shell can open: URL, or full file path.</summary>
    private static string ResolveTarget(string href, RenderContext context) =>
        ResolveTarget(href, context.BaseDirectory);

    internal static string ResolveTarget(string href, string? baseDirectory)
    {
        if (href.StartsWith('#')) return href;
        if (Uri.TryCreate(href, UriKind.Absolute, out var absolute) && !absolute.IsFile) return href;
        if (baseDirectory is null) return href;

        try
        {
            string path = Uri.UnescapeDataString(href.Split('#')[0]).Replace('/', '\\');
            return Path.GetFullPath(Path.Combine(baseDirectory, path));
        }
        catch (Exception)
        {
            return href;
        }
    }

    private static Inline MakeImage(string alt, string src, RenderContext context)
    {
        string target = ResolveTarget(src, context);

        // Local pictures only: a preview must not reach out to the network.
        if (!target.StartsWith("http", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(target);
                bitmap.DecodePixelWidth = 1600;
                bitmap.EndInit();
                bitmap.Freeze();

                var image = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    MaxWidth = Math.Min(bitmap.PixelWidth, 900),
                    ToolTip = alt.Length > 0 ? alt : null,
                };
                return new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Bottom };
            }
            catch (Exception)
            {
                // Fall through to the alt text.
            }
        }

        var placeholder = new Run("[" + (alt.Length > 0 ? alt : Path.GetFileName(src)) + "]");
        placeholder.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
        return placeholder;
    }

    // ---------------------------------------------------------------- text helpers

    /// <summary>The visible text of inline Markdown: what the outline shows.</summary>
    private static string PlainText(string markdown) =>
        InlineToken.Replace(markdown, match =>
            match.Groups["code"].Success ? match.Groups["ctext"].Value.Trim() :
            match.Groups["img"].Success ? match.Groups["ialt"].Value :
            match.Groups["link"].Success ? PlainText(match.Groups["ltext"].Value) :
            match.Groups["auto"].Success ? match.Groups["aurl"].Value :
            match.Groups["bold"].Success ? PlainText(match.Groups["b1"].Success ? match.Groups["b1"].Value : match.Groups["b2"].Value) :
            match.Groups["strike"].Success ? PlainText(match.Groups["s"].Value) :
            match.Groups["ital"].Success ? PlainText(match.Groups["i1"].Success ? match.Groups["i1"].Value : match.Groups["i2"].Value) :
            match.Groups["esc"].Success ? match.Groups["e"].Value :
            match.Value);

    /// <summary>GitHub's anchor rule: lower case, spaces to hyphens, punctuation dropped.</summary>
    internal static string Slugify(string text)
    {
        var slug = new StringBuilder(text.Length);
        foreach (char ch in text.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') slug.Append(ch);
            else if (ch == ' ') slug.Append('-');
        }

        return slug.ToString();
    }

    private static string UniqueSlug(string slug, RenderContext context)
    {
        if (!context.Slugs.TryGetValue(slug, out int seen))
        {
            context.Slugs[slug] = 1;
            return slug;
        }

        context.Slugs[slug] = seen + 1;
        return $"{slug}-{seen}";
    }
}
