using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// A description as Mac text: the rendering drawn from <see cref="MarkdownRendering"/>'s runs, and
/// the markdown being typed styled from <see cref="MarkdownHighlight"/>'s.
/// </summary>
/// <remarks>
/// What each run says and how it's styled is decided in the shared code, for both clients alike; all
/// that's left here is to say it in AppKit's terms, as the Windows app says it in a rich text
/// document. The sizes, the colours that are quiet and the indents are the Windows panel's, in
/// points rather than pixels.
/// </remarks>
internal static class MarkdownText
{
    /// <summary>How far one level of nesting indents a list.</summary>
    private const float IndentWidth = 16;

    /// <summary>The air under a paragraph, which makes a description read as thoughts rather than a wall.</summary>
    private const float ParagraphSpacing = 6;

    /// <summary>How much larger each heading is than body text, as the Windows editor draws them.</summary>
    private static readonly float[] HeadingScale = [0.5f, 0.25f, 0.1f, 0.1f, 0.05f, 0.05f];

    private static nfloat Body => NSFont.SystemFontSize;

    /// <summary>
    /// The rendering, ready to put in a text view.
    /// </summary>
    /// <remarks>
    /// A line ending is one character here, as the rendering counts it, so an offset into this text
    /// is an offset into the rendering, and <see cref="MarkdownRendering.SourceAt"/> finds the
    /// markdown behind it.
    /// </remarks>
    /// <param name="rendering">The description as it reads</param>
    /// <param name="inert">Drawn quietly throughout, for a description that can't be typed into</param>
    public static NSAttributedString Rendered(MarkdownRendering rendering, bool inert)
    {
        var text = new NSMutableAttributedString();

        foreach (var run in rendering.Runs)
        {
            var words = run.Text.ReplaceLineEndings("\n") + (run.EndsLine ? "\n" : string.Empty);
            if (words.Length == 0)
                continue;

            text.Append(new NSAttributedString(words, RenderedAttributes(run, inert)));
        }

        return text;
    }

    /// <summary>
    /// Styles the markdown in a text view as it stands, leaving the characters as they are.
    /// </summary>
    /// <remarks>
    /// Attributes alone, changed on the storage directly, which a text view doesn't take as an edit:
    /// its undo goes on undoing what was typed rather than the styling, which on Windows is why the
    /// rich edit control's own undo had to be switched off.
    /// </remarks>
    /// <param name="storage">The text view's storage</param>
    public static void Highlight(NSTextStorage storage)
    {
        var markdown = storage.Value;

        storage.BeginEditing();
        try
        {
            storage.SetAttributes(HighlightAttributes(MarkdownStyle.Text), new NSRange(0, storage.Length));

            foreach (var run in MarkdownHighlight.Runs(markdown))
            {
                if (run.Style != MarkdownStyle.Text && run.Length > 0)
                    storage.SetAttributes(HighlightAttributes(run.Style), new NSRange(run.Start, run.Length));
            }
        }
        finally
        {
            storage.EndEditing();
        }
    }

    /// <summary>What the markdown being typed is drawn as, for one style.</summary>
    public static NSDictionary HighlightAttributes(MarkdownStyle style)
    {
        var heading = style is >= MarkdownStyle.Heading1 and <= MarkdownStyle.Heading6;
        var size = heading ? Body * (1 + HeadingScale[style - MarkdownStyle.Heading1]) : Body;

        var font = Font(
            size,
            bold: heading || style == MarkdownStyle.Strong,
            italic: style is MarkdownStyle.Emphasis or MarkdownStyle.Quote,
            fixedWidth: style == MarkdownStyle.Code);

        var colour = style switch
        {
            MarkdownStyle.LinkText => NSColor.Link,
            MarkdownStyle.Marker or MarkdownStyle.Url or MarkdownStyle.Code or MarkdownStyle.Rule or MarkdownStyle.Quote => NSColor.SecondaryLabel,
            _ => NSColor.Label,
        };

        var attributes = new NSMutableDictionary
        {
            [NSStringAttributeKey.Font] = font,
            [NSStringAttributeKey.ForegroundColor] = colour,
        };

        if (style == MarkdownStyle.Struck)
            attributes[NSStringAttributeKey.StrikethroughStyle] = NSNumber.FromInt32((int)NSUnderlineStyle.Single);

        return attributes;
    }

    private static NSDictionary RenderedAttributes(RenderedRun run, bool inert)
    {
        var style = run.Style;

        // Links keep their colour when the rest goes quiet: a finished task's description is still
        // worth following out of, as on Windows.
        var colour = run.Link is not null ? NSColor.Link
            : inert || style.Muted ? NSColor.SecondaryLabel
            : NSColor.Label;

        var paragraph = new NSMutableParagraphStyle
        {
            FirstLineHeadIndent = style.Indent * IndentWidth,
            HeadIndent = (style.Indent + (style.Hanging ? 1 : 0)) * IndentWidth,
            ParagraphSpacing = style.Tight ? 0 : ParagraphSpacing,
        };

        var attributes = new NSMutableDictionary
        {
            [NSStringAttributeKey.Font] = Font(Body * (1 + style.Larger), style.Bold, style.Italic, style.Fixed),
            [NSStringAttributeKey.ForegroundColor] = colour,
            [NSStringAttributeKey.ParagraphStyle] = paragraph,
        };

        if (style.Strike)
            attributes[NSStringAttributeKey.StrikethroughStyle] = NSNumber.FromInt32((int)NSUnderlineStyle.Single);

        // Only a link the rendering would follow: one to a file or a script is drawn as plain text,
        // and has none.
        if (run.Link is { } link && NSUrl.FromString(link) is { } url)
            attributes[NSStringAttributeKey.Link] = url;

        return attributes;
    }

    private static NSFont Font(nfloat size, bool bold, bool italic, bool fixedWidth)
    {
        var font = (fixedWidth
            ? NSFont.MonospacedSystemFont(size, bold ? NSFontWeight.Bold : NSFontWeight.Regular)
            : bold ? NSFont.BoldSystemFontOfSize(size) : NSFont.SystemFontOfSize(size))!;

        return italic ? NSFontManager.SharedFontManager.ConvertFont(font, NSFontTraitMask.Italic) ?? font : font;
    }
}
