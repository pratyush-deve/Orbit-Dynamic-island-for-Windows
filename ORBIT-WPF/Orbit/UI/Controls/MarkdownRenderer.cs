using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using FontFamily = System.Windows.Media.FontFamily;
using Button = System.Windows.Controls.Button;
using Panel = System.Windows.Controls.Panel;
using Orientation = System.Windows.Controls.Orientation;
using Clipboard = System.Windows.Clipboard;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Cursors = System.Windows.Input.Cursors;

namespace Orbit.UI.Controls;

/// <summary>
/// Lightweight, high-performance WPF Markdown renderer tailored for ORBIT's pitch-black theme.
/// Renders structured markdown, inline formatting, lists, headers, and syntax-highlighted code blocks with copy actions.
/// </summary>
public static class MarkdownRenderer
{
    private static readonly SolidColorBrush TextPrimaryBrush = new((Color)ColorConverter.ConvertFromString("#F3EFF9"));
    private static readonly SolidColorBrush TextSecondaryBrush = new((Color)ColorConverter.ConvertFromString("#CAC4D0"));
    private static readonly SolidColorBrush TextMutedBrush = new((Color)ColorConverter.ConvertFromString("#9E98A8"));
    private static readonly SolidColorBrush AccentPurpleBrush = new((Color)ColorConverter.ConvertFromString("#D0BCFF"));
    private static readonly SolidColorBrush CodeKeywordBrush = new((Color)ColorConverter.ConvertFromString("#C77DFF"));
    private static readonly SolidColorBrush CodeStringBrush = new((Color)ColorConverter.ConvertFromString("#34D399"));
    private static readonly SolidColorBrush CodeCommentBrush = new((Color)ColorConverter.ConvertFromString("#8C8696"));
    private static readonly SolidColorBrush CodeNumberBrush = new((Color)ColorConverter.ConvertFromString("#F59E0B"));
    private static readonly SolidColorBrush CodeBgBrush = new((Color)ColorConverter.ConvertFromString("#15121B"));
    private static readonly SolidColorBrush CodeHeaderBgBrush = new((Color)ColorConverter.ConvertFromString("#211C2B"));
    private static readonly SolidColorBrush CodeBorderBrush = new((Color)ColorConverter.ConvertFromString("#3A3345"));
    private static readonly SolidColorBrush InlineCodeBgBrush = new((Color)ColorConverter.ConvertFromString("#2E273A"));
    private static readonly SolidColorBrush InlineCodeBorderBrush = new((Color)ColorConverter.ConvertFromString("#483F57"));

    private static readonly FontFamily DefaultFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily MonoFont = new("Cascadia Code, Consolas, Courier New");

    private static readonly HashSet<string> CodeKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch", "char",
        "checked", "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach",
        "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace",
        "new", "null", "object", "operator", "out", "override", "params", "private", "protected", "public",
        "readonly", "record", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
        "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
        "unsafe", "ushort", "using", "virtual", "void", "volatile", "while", "yield", "var", "def", "import",
        "from", "function", "let", "select", "where", "fn", "pub", "impl", "mut"
    };

    /// <summary>
    /// Renders raw markdown into a composite WPF StackPanel.
    /// </summary>
    public static StackPanel RenderMarkdown(string markdown)
    {
        var root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return root;
        }

        string normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        int i = 0;
        while (i < lines.Length)
        {
            string line = lines[i];

            // 1. Fenced Code Block: ```lang
            if (line.TrimStart().StartsWith("```"))
            {
                string fence = line.TrimStart();
                string lang = fence.Length > 3 ? fence.Substring(3).Trim() : "CODE";
                if (string.IsNullOrEmpty(lang)) lang = "CODE";

                var codeLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```"))
                {
                    codeLines.Add(lines[i]);
                    i++;
                }
                // Skip the closing fence
                if (i < lines.Length) i++;

                string fullCode = string.Join("\n", codeLines);
                root.Children.Add(CreateCodeBlockElement(lang, fullCode));
                continue;
            }

            // 2. Headings (# H1, ## H2, ### H3)
            if (line.StartsWith("### "))
            {
                root.Children.Add(CreateHeadingElement(line.Substring(4).Trim(), 12.0, FontWeights.SemiBold, TextPrimaryBrush, new Thickness(0, 6, 0, 2)));
                i++;
                continue;
            }
            if (line.StartsWith("## "))
            {
                root.Children.Add(CreateHeadingElement(line.Substring(3).Trim(), 13.0, FontWeights.Bold, TextPrimaryBrush, new Thickness(0, 8, 0, 3)));
                i++;
                continue;
            }
            if (line.StartsWith("# "))
            {
                root.Children.Add(CreateHeadingElement(line.Substring(2).Trim(), 14.5, FontWeights.Bold, TextPrimaryBrush, new Thickness(0, 10, 0, 4)));
                i++;
                continue;
            }

            // 3. Horizontal Rule (--- or ***)
            string trimmed = line.Trim();
            if (trimmed is "---" or "***" or "___")
            {
                root.Children.Add(new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#383244")),
                    Margin = new Thickness(0, 6, 0, 6),
                    HorizontalAlignment = HorizontalAlignment.Stretch
                });
                i++;
                continue;
            }

            // 4. Bullet Lists (- , * , + )
            if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || trimmed.StartsWith("+ "))
            {
                string itemText = trimmed.Substring(2).Trim();
                root.Children.Add(CreateListItemElement(itemText, isNumbered: false, number: 0));
                i++;
                continue;
            }

            // 5. Numbered Lists (1. , 2. )
            var matchNum = Regex.Match(trimmed, @"^(\d+)\.\s+(.*)$");
            if (matchNum.Success)
            {
                int num = int.Parse(matchNum.Groups[1].Value);
                string itemText = matchNum.Groups[2].Value.Trim();
                root.Children.Add(CreateListItemElement(itemText, isNumbered: true, number: num));
                i++;
                continue;
            }

            // 6. Empty Line (Spacing)
            if (string.IsNullOrWhiteSpace(line))
            {
                root.Children.Add(new FrameworkElement { Height = 4 });
                i++;
                continue;
            }

            // 7. Regular Paragraph
            var paragraphBlock = CreateParagraphElement(line);
            root.Children.Add(paragraphBlock);
            i++;
        }

        return root;
    }

    private static FrameworkElement CreateHeadingElement(string text, double fontSize, FontWeight weight, Brush brush, Thickness margin)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = brush,
            Margin = margin,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = DefaultFont
        };
        PopulateInlines(tb, text);
        return tb;
    }

    private static FrameworkElement CreateListItemElement(string text, bool isNumbered, int number)
    {
        var grid = new Grid
        {
            Margin = new Thickness(4, 1.5, 0, 1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(isNumbered ? 20 : 14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (isNumbered)
        {
            var numBlock = new TextBlock
            {
                Text = $"{number}.",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentPurpleBrush,
                FontFamily = DefaultFont,
                VerticalAlignment = VerticalAlignment.Top
            };
            Grid.SetColumn(numBlock, 0);
            grid.Children.Add(numBlock);
        }
        else
        {
            var bullet = new Ellipse
            {
                Width = 4,
                Height = 4,
                Fill = AccentPurpleBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(2, 6, 0, 0)
            };
            Grid.SetColumn(bullet, 0);
            grid.Children.Add(bullet);
        }

        var textBlock = new TextBlock
        {
            FontSize = 11.5,
            LineHeight = 17,
            Foreground = TextPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = DefaultFont
        };
        PopulateInlines(textBlock, text);

        Grid.SetColumn(textBlock, 1);
        grid.Children.Add(textBlock);

        return grid;
    }

    private static FrameworkElement CreateParagraphElement(string text)
    {
        var tb = new TextBlock
        {
            FontSize = 11.5,
            LineHeight = 17.5,
            Foreground = TextPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = DefaultFont,
            Margin = new Thickness(0, 1.5, 0, 1.5)
        };
        PopulateInlines(tb, text);
        return tb;
    }

    private static FrameworkElement CreateCodeBlockElement(string language, string code)
    {
        var container = new Border
        {
            Background = CodeBgBrush,
            BorderBrush = CodeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 4, 0, 6),
            SnapsToDevicePixels = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var stack = new StackPanel { Orientation = Orientation.Vertical };

        // Code block header: language badge on left, copy button on right
        var header = new Grid
        {
            Background = CodeHeaderBgBrush,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var langBadge = new TextBlock
        {
            Text = language.ToUpperInvariant(),
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = AccentPurpleBrush,
            FontFamily = MonoFont,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Grid.SetColumn(langBadge, 0);
        header.Children.Add(langBadge);

        // Copy button with feedback
        var btnCopy = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };

        var copyStack = new StackPanel { Orientation = Orientation.Horizontal };
        var copyIcon = new Path
        {
            Data = Geometry.Parse("M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z"),
            Fill = TextMutedBrush,
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        var copyText = new TextBlock
        {
            Text = "Copy code",
            FontSize = 9.5,
            FontWeight = FontWeights.Medium,
            Foreground = TextMutedBrush,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = DefaultFont
        };

        copyStack.Children.Add(copyIcon);
        copyStack.Children.Add(copyText);
        btnCopy.Content = copyStack;

        btnCopy.Click += (s, e) =>
        {
            try
            {
                Clipboard.SetText(code);
                copyIcon.Data = Geometry.Parse("M9,16.17 L4.83,12 L3.41,13.41 L9,19 L21,7 L19.59,5.59 Z");
                copyIcon.Fill = CodeStringBrush;
                copyText.Text = "Copied!";
                copyText.Foreground = CodeStringBrush;

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
                timer.Tick += (ts, te) =>
                {
                    timer.Stop();
                    copyIcon.Data = Geometry.Parse("M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z");
                    copyIcon.Fill = TextMutedBrush;
                    copyText.Text = "Copy code";
                    copyText.Foreground = TextMutedBrush;
                };
                timer.Start();
            }
            catch { }
        };

        Grid.SetColumn(btnCopy, 1);
        header.Children.Add(btnCopy);
        stack.Children.Add(header);

        // Code content text block with subtle syntax highlighting
        var codeTextBlock = new TextBlock
        {
            FontFamily = MonoFont,
            FontSize = 10.5,
            LineHeight = 16,
            Margin = new Thickness(10, 8, 10, 10),
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextPrimaryBrush
        };

        ApplySyntaxHighlighting(codeTextBlock, code);

        stack.Children.Add(codeTextBlock);
        container.Child = stack;

        return container;
    }

    /// <summary>
    /// Applies token-based syntax coloring to code text inlines.
    /// </summary>
    public static void ApplySyntaxHighlighting(TextBlock textBlock, string code)
    {
        textBlock.Inlines.Clear();
        if (string.IsNullOrEmpty(code)) return;

        // Regex tokenizes comments, strings, numbers, words, and whitespace/punctuation
        string pattern = @"(//[^\n]*|#[^\n]*)|(""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*')|(\b\d+(?:\.\d+)?\b)|(\b[a-zA-Z_][a-zA-Z0-9_]*\b)|(\r\n|\n|\r)|([^\s\w]+|\s+)";
        var matches = Regex.Matches(code, pattern);

        foreach (Match m in matches)
        {
            string val = m.Value;

            if (m.Groups[1].Success) // Comment
            {
                textBlock.Inlines.Add(new Run(val)
                {
                    Foreground = CodeCommentBrush,
                    FontStyle = FontStyles.Italic
                });
            }
            else if (m.Groups[2].Success) // String
            {
                textBlock.Inlines.Add(new Run(val)
                {
                    Foreground = CodeStringBrush
                });
            }
            else if (m.Groups[3].Success) // Number
            {
                textBlock.Inlines.Add(new Run(val)
                {
                    Foreground = CodeNumberBrush
                });
            }
            else if (m.Groups[4].Success) // Word / Identifier
            {
                if (CodeKeywords.Contains(val))
                {
                    textBlock.Inlines.Add(new Run(val)
                    {
                        Foreground = CodeKeywordBrush,
                        FontWeight = FontWeights.SemiBold
                    });
                }
                else
                {
                    textBlock.Inlines.Add(new Run(val)
                    {
                        Foreground = TextPrimaryBrush
                    });
                }
            }
            else if (m.Groups[5].Success) // Line break
            {
                textBlock.Inlines.Add(new LineBreak());
            }
            else // Punctuation & spaces
            {
                textBlock.Inlines.Add(new Run(val)
                {
                    Foreground = TextSecondaryBrush
                });
            }
        }
    }

    /// <summary>
    /// Parses inline bold (**text**), italic (*text*), and inline code (`code`).
    /// </summary>
    public static void PopulateInlines(TextBlock textBlock, string text)
    {
        textBlock.Inlines.Clear();
        if (string.IsNullOrEmpty(text)) return;

        // Pattern matches:
        // Group 1: `inline code`
        // Group 2: **bold** or __bold__
        // Group 3: *italic* or _italic_
        // Group 4: [link text](url)
        string inlinePattern = @"(`([^`]+)`)|(\*\*([^*]+)\*\*|__([^_]+)__)|(\*([^*]+)\*|_([^_]+)_)|(\[([^\]]+)\]\(([^)]+)\))";
        int lastIndex = 0;

        foreach (Match m in Regex.Matches(text, inlinePattern))
        {
            if (m.Index > lastIndex)
            {
                textBlock.Inlines.Add(new Run(text.Substring(lastIndex, m.Index - lastIndex)));
            }

            if (m.Groups[1].Success) // Inline Code `...`
            {
                string codeText = m.Groups[2].Value;
                var inlineCodeBorder = new Border
                {
                    Background = InlineCodeBgBrush,
                    BorderBrush = InlineCodeBorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(2, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = codeText,
                        FontFamily = MonoFont,
                        FontSize = 10.5,
                        Foreground = AccentPurpleBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                textBlock.Inlines.Add(new InlineUIContainer(inlineCodeBorder)
                {
                    BaselineAlignment = BaselineAlignment.Center
                });
            }
            else if (m.Groups[3].Success) // Bold
            {
                string boldText = !string.IsNullOrEmpty(m.Groups[4].Value) ? m.Groups[4].Value : m.Groups[5].Value;
                textBlock.Inlines.Add(new Bold(new Run(boldText))
                {
                    Foreground = Brushes.White
                });
            }
            else if (m.Groups[6].Success) // Italic
            {
                string italicText = !string.IsNullOrEmpty(m.Groups[7].Value) ? m.Groups[7].Value : m.Groups[8].Value;
                textBlock.Inlines.Add(new Italic(new Run(italicText))
                {
                    Foreground = TextSecondaryBrush
                });
            }
            else if (m.Groups[9].Success) // Hyperlink [text](url)
            {
                string linkText = m.Groups[10].Value;
                string url = m.Groups[11].Value;
                var run = new Run(linkText)
                {
                    Foreground = AccentPurpleBrush,
                    TextDecorations = TextDecorations.Underline
                };
                textBlock.Inlines.Add(run);
            }

            lastIndex = m.Index + m.Length;
        }

        if (lastIndex < text.Length)
        {
            textBlock.Inlines.Add(new Run(text.Substring(lastIndex)));
        }
    }
}
