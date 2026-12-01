using System.Text;

namespace Vega.PluginSdk;

/// <summary>Utilities for Terraria chat markup, independent of the native renderer.</summary>
public static class ChatText
{
    /// <summary>
    /// Removes balanced native chat markup while preserving nested textual payloads and ordinary brackets.
    /// Item and glyph icons have no textual payload; they are removed unless explicitly retained.
    /// Escaped brackets, unknown tags and incomplete markup are preserved.
    /// </summary>
    public static string StripTags(string text, bool preserveItemIcons = false, bool preserveGlyphIcons = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains('[')) return text;
        // Record erased ranges only after their matching bracket is seen. An explicit
        // stack avoids recursion and works even for deeply nested user input.
        var open = new Stack<(int Start, int HeaderEnd, TagKind Kind)>();
        int[]? skip = null;
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\') { escaped = !escaped; continue; }
            if (!escaped && c == '[')
            {
                var (end, kind) = Header(text, i + 1);
                open.Push((i, end, kind));
            }
            else if (!escaped && c == ']' && open.TryPop(out var tag))
            {
                if (tag.Kind == TagKind.Text)
                {
                    skip ??= new int[text.Length];
                    skip[tag.Start] = tag.HeaderEnd;
                    skip[i] = i + 1;
                }
                else if (tag.Kind == TagKind.Item && !preserveItemIcons || tag.Kind == TagKind.Glyph && !preserveGlyphIcons)
                {
                    skip ??= new int[text.Length];
                    skip[tag.Start] = i + 1;
                }
            }
            escaped = false;
        }
        if (skip is null) return text;
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            if (skip[i] > i) i = skip[i];
            else result.Append(text[i++]);
        }
        return result.ToString();
    }

    private static (int End, TagKind Kind) Header(string text, int start)
    {
        int i = start;
        while (i < text.Length && i - start < 10 && char.IsAsciiLetter(text[i])) i++;
        var name = text.AsSpan(start, i - start);
        TagKind kind = name.Equals("i", StringComparison.OrdinalIgnoreCase) || name.Equals("item", StringComparison.OrdinalIgnoreCase) ? TagKind.Item
            : name.Equals("g", StringComparison.OrdinalIgnoreCase) || name.Equals("glyph", StringComparison.OrdinalIgnoreCase) ? TagKind.Glyph
            : name.Equals("c", StringComparison.OrdinalIgnoreCase) || name.Equals("color", StringComparison.OrdinalIgnoreCase) ||
              name.Equals("n", StringComparison.OrdinalIgnoreCase) || name.Equals("name", StringComparison.OrdinalIgnoreCase) ||
              name.Equals("a", StringComparison.OrdinalIgnoreCase) || name.Equals("achievement", StringComparison.OrdinalIgnoreCase) ? TagKind.Text : TagKind.None;
        if (kind == TagKind.None || i >= text.Length) return default;
        if (text[i] == '/')
        {
            int options = ++i;
            while (i < text.Length && i - options < 64 && text[i] is not (':' or '[' or ']' or '\r' or '\n')) i++;
        }
        return i < text.Length && text[i] == ':' ? (i + 1, kind) : default;
    }

    private enum TagKind { None, Text, Item, Glyph }
}
