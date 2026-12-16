using System.Numerics;
using ImGuiNET;

namespace VSDirector.Gui;

/// <summary>
/// Shared, immediate-mode drawing primitives for Creation, Replay, and Path timelines.
/// This class owns pixels only. Timeline data, hit testing, pointer state, and edits remain
/// in their existing workspace implementations.
/// </summary>
internal static class DirectorTimelineRenderer
{
    internal static void Fill(ImDrawListPtr draw, Vector2 min, Vector2 max, uint color, float rounding = 0)
        => draw.AddRectFilled(min, max, color, rounding);

    internal static void Line(ImDrawListPtr draw, Vector2 start, Vector2 end, uint color, float thickness = 1)
        => draw.AddLine(start, end, color, thickness);

    internal static void Text(ImDrawListPtr draw, Vector2 position, uint color, string text)
        => draw.AddText(position, color, text);

    internal static void DrawPlayhead(ImDrawListPtr draw, float x, float top, float bottom, float scale)
    {
        draw.AddTriangleFilled(new(x - 5 * scale, top), new(x + 5 * scale, top),
            new(x, top + 8 * scale), DirectorImGuiTheme.Accent);
        draw.AddLine(new(x, top), new(x, bottom), DirectorImGuiTheme.Accent, 2 * scale);
    }

    internal static void DrawPlayheadLine(ImDrawListPtr draw, float x, float top, float bottom, float scale)
        => draw.AddLine(new(x, top), new(x, bottom), DirectorImGuiTheme.Accent, 2 * scale);

    internal static void DrawClip(ImDrawListPtr draw, Vector2 min, Vector2 max, uint fill,
        bool selected, string label, float rounding = 3)
    {
        draw.AddRectFilled(min, max, fill, rounding);
        if (selected) draw.AddRect(min, max, 0xffffffff, rounding);
        if (string.IsNullOrEmpty(label)) return;
        draw.PushClipRect(min, max, true);
        draw.AddText(min + new Vector2(4, 3), 0xffffffff, label);
        draw.PopClipRect();
    }

    internal static void DrawKeyframe(ImDrawListPtr draw, Vector2 center, string icon, bool selected, float scale)
    {
        string glyph = DirectorImGuiIcons.Get(icon);
        if (glyph.Length == 0) glyph = DirectorImGuiIcons.Get("square-rotated-filled");
        float fontSize = icon == "square-rotated-filled" || glyph.Length == 0 ? 24 * scale : ImGui.GetFontSize();
        Vector2 size = ImGui.CalcTextSize(glyph) * (fontSize / ImGui.GetFontSize());
        if (selected && icon != "square-rotated-filled")
            draw.AddRectFilled(center - size * .5f, center + size * .5f, DirectorImGuiTheme.Selected, 2 * scale);
        draw.AddText(ImGui.GetFont(), fontSize, center - size * .5f,
            selected ? DirectorImGuiTheme.Accent : Color(222, 224, 230), glyph);
    }

    /// <summary>Draws the shared Replay/Path shape vocabulary. Tooltip and pointer behavior stay with the caller.</summary>
    internal static (Vector2 Min, Vector2 Max, Vector2 TextSize) DrawShape(ImDrawListPtr draw,
        Vector2 origin, float scale, string classes, string text, string icon, double x, double y,
        double width, double height)
    {
        // Shape commands are assembled by several legacy timeline views. Keep the
        // renderer resilient to nullable labels from older replay/path data.
        classes ??= string.Empty;
        text ??= string.Empty;
        icon ??= string.Empty;
        Vector2 min = origin + new Vector2((float)x, (float)y) * scale;
        Vector2 max = min + new Vector2((float)width, (float)height) * scale;
        uint fill = ShapeColor(classes);
        bool selected = classes.Contains("selected", StringComparison.Ordinal);
        bool textOnly = classes.Contains("timeline-track-name", StringComparison.Ordinal)
            || classes.Contains("timeline-track-icon", StringComparison.Ordinal)
            || classes.Contains("timeline-ruler-label", StringComparison.Ordinal)
            || classes.Contains("timeline-interval-label", StringComparison.Ordinal);
        if (classes.Contains("timeline-key", StringComparison.Ordinal))
        {
            Vector2 center = (min + max) * .5f;
            uint color = selected ? DirectorImGuiTheme.Accent : Color(222, 224, 230);
            string glyph = DirectorImGuiIcons.Get(icon);
            bool diamond = icon == "square-rotated-filled" || glyph.Length == 0;
            if (diamond) glyph = DirectorImGuiIcons.Get("square-rotated-filled");
            if (glyph.Length > 0)
            {
                float fontSize = diamond ? 24 * scale : ImGui.GetFontSize();
                Vector2 glyphSize = ImGui.CalcTextSize(glyph) * (fontSize / ImGui.GetFontSize());
                if (selected && !diamond) draw.AddRectFilled(min, max, DirectorImGuiTheme.Selected, 2 * scale);
                draw.AddText(ImGui.GetFont(), fontSize, center - glyphSize * .5f, color, glyph);
            }
        }
        else if (!textOnly)
        {
            draw.AddRectFilled(min, max, fill);
            if (classes.Contains("timeline-row", StringComparison.Ordinal))
                draw.AddLine(new(min.X, max.Y), max, DirectorImGuiTheme.Border);
            else if (selected) draw.AddRect(min, max, DirectorImGuiTheme.Accent, 0, ImDrawFlags.None, 1.5f * scale);
        }
        string resolvedIcon = DirectorImGuiIcons.Get(icon);
        string resolvedText = resolvedIcon.Length > 0 ? resolvedIcon : text;
        // This ImGui.NET build throws while converting an empty span to UTF-8.
        Vector2 size = resolvedText.Length == 0 ? Vector2.Zero : ImGui.CalcTextSize(resolvedText);
        if (resolvedText.Length > 0 && (textOnly || !string.IsNullOrWhiteSpace(text)))
        {
            Vector2 position = min + new Vector2(4 * scale, MathF.Max(0, (max.Y - min.Y - size.Y) * .5f));
            if (resolvedIcon.Length > 0) position.X = min.X + (max.X - min.X - size.X) * .5f;
            draw.PushClipRect(min, max, true);
            draw.AddText(position, classes.Contains("timeline-ruler-label", StringComparison.Ordinal)
                ? DirectorImGuiTheme.Muted : DirectorImGuiTheme.Text, resolvedText);
            draw.PopClipRect();
        }
        return (min, max, size);
    }

    private static uint ShapeColor(string classes)
    {
        if (classes.Contains("timeline-ruler", StringComparison.Ordinal)) return DirectorImGuiTheme.Panel;
        if (classes.Contains("timeline-label-bg", StringComparison.Ordinal)) return DirectorImGuiTheme.Background;
        if (classes.Contains("timeline-row", StringComparison.Ordinal))
            return classes.Contains("selected", StringComparison.Ordinal) ? DirectorImGuiTheme.Selected
                : classes.Contains("alternate", StringComparison.Ordinal) ? Color(39, 37, 45) : Color(32, 32, 40);
        if (classes.Contains("timeline-interval", StringComparison.Ordinal))
            return classes.Contains("selected", StringComparison.Ordinal) ? Color(0, 104, 203) : Color(40, 69, 104);
        if (classes.Contains("timeline-export", StringComparison.Ordinal)) return Color(50, 94, 73, 150);
        if (classes.Contains("timeline-reorder", StringComparison.Ordinal)) return DirectorImGuiTheme.Accent;
        if (classes.Contains("timeline-tick", StringComparison.Ordinal)) return classes.Contains("major", StringComparison.Ordinal)
            ? Color(132, 132, 145) : DirectorImGuiTheme.Border;
        return DirectorImGuiTheme.Panel;
    }

    private static uint Color(byte r, byte g, byte b, byte a = 255)
        => (uint)(r | (g << 8) | (b << 16) | (a << 24));
}
