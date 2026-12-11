using Spectre.Console;

namespace Sherlock.CLI.Rendering;

/// <summary>The one semantic palette for the REPL and TUI (Tokyo Slate). Spectre markup escapes interpolated values
/// only by doubling brackets, so these hex values are safe in <c>$"[{Palette.Muted}]…[/]"</c>, interpolated or not.</summary>
public static class Palette
{
    /// <summary>Primary text and plain values.</summary>
    public const string Text = "#E6EDF3";
    /// <summary>Secondary text: units, separators, hints.</summary>
    public const string Muted = "#7D8590";
    /// <summary>Section headings.</summary>
    public const string Heading = "#58A6FF";
    /// <summary>Type, method, and other identifier names.</summary>
    public const string Name = "#79C0FF";
    public const string Address = "#E3B341";
    /// <summary>The headline metric (retained/allocated bytes), the brand, and success.</summary>
    public const string Hot = "#3FB950";
    public const string Warning = "#D29922";
    public const string Error = "#F85149";
    public const string Magenta = "#BC8CFF";
    public const string Background = "#0D1117";
    public const string Border = "#2B3645";
    public const string SelectionBackground = "#1B3A4B";
    public const string SelectionForeground = "#F0F6FC";
}

/// <summary>Spectre/Cellar helpers over <see cref="Palette"/>.</summary>
public static class Theme
{
    public static Color MutedColor { get; } = Color.FromHex(Palette.Muted);
    public static Color SectionColor { get; } = Color.FromHex(Palette.Heading);
    /// <summary>The shared borderless result table.</summary>
    public static Table Table(bool expand = false)
    {
        var table = new Table().Border(TableBorder.None);
        return expand ? table.Expand() : table;
    }

    public static void ApplyCellar()
    {
        Cellar.Theming.Theme.Current = new Cellar.Theming.Theme
        {
            Name = "Sherlock",
            Foreground = Cellar.Primitives.Color.Hex(Palette.Text),
            Background = Cellar.Primitives.Color.Hex(Palette.Background),
            // Accent marks names (types, methods, links) as in the REPL; Info marks headings.
            Accent = Cellar.Primitives.Color.Hex(Palette.Name),
            Secondary = Cellar.Primitives.Color.Hex(Palette.Address),
            Muted = Cellar.Primitives.Color.Hex(Palette.Muted),
            Border = Cellar.Primitives.Color.Hex(Palette.Border),
            SelectionForeground = Cellar.Primitives.Color.Hex(Palette.SelectionForeground),
            SelectionBackground = Cellar.Primitives.Color.Hex(Palette.SelectionBackground),
            Success = Cellar.Primitives.Color.Hex(Palette.Hot),
            Warning = Cellar.Primitives.Color.Hex(Palette.Warning),
            Error = Cellar.Primitives.Color.Hex(Palette.Error),
            Info = Cellar.Primitives.Color.Hex(Palette.Heading),
        };
    }

    public static Cellar.Primitives.Color[] ChartColors() =>
    [
        Cellar.Primitives.Color.Hex(Palette.Name),
        Cellar.Primitives.Color.Hex(Palette.Hot),
        Cellar.Primitives.Color.Hex(Palette.Address),
        Cellar.Primitives.Color.Hex(Palette.Magenta),
        Cellar.Primitives.Color.Hex(Palette.Warning),
        Cellar.Primitives.Color.Hex(Palette.Heading),
    ];
}
