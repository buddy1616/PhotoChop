using System.IO;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private sealed class TextEditSession(Session session, RichTextBox editor, Window window, LayerArgs? create, Layer? layer, RichText text)
    {
        public Session Session { get; } = session;
        public RichTextBox Editor { get; } = editor;
        public Window Window { get; } = window;
        public LayerArgs? Create { get; } = create;
        public Layer? Layer { get; } = layer;
        public TextWarp? Warp { get; set; } = text.Warp;
        public double Width { get; set; } = text.Width;
        public double Height { get; set; } = text.Height;
        public PointD[][]? Shape { get; } = text.Shape;
        public bool Modified { get; set; }
        public bool LivePreview { get; set; } = true;
        public DispatcherTimer Timer { get; } = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(85) };
        public Document? Draft { get; set; }
        public Document? DraftSource { get; set; }
        public Command? DraftCommand { get; set; }
        public Command? DisplayedCommand { get; set; }
        public Document? DisplayedSource { get; set; }
        public ViewportRender? DisplayedCpuFrame { get; set; }
        public int OutlineVersion { get; set; }
    }

    private TextEditSession? editingText;
    private CharacterStyle textDefaults = new();

    private void BeginTextEdit(LayerArgs? create, Layer? layer)
    {
        FinishTextEdit();
        if (tool != "Text") SetTool("Text");
        if (active?.Engine.Current is not { } doc) return;
        if (layer is not null && !Editable(doc, layer.Id))
        {
            Say("Unlock the text layer to edit it.");
            return;
        }

        CharacterStyle style = layer is null ? textDefaults :
            new(layer.Font, layer.Size, layer.Color);
        var rich = layer?.Typography ?? create?.Typography ?? RichText.FromPlain(layer?.Text ?? "", style,
            layer is { TextBend: not 0 } ? new(TextWarpStyle.Arc, layer.TextBend) : null);
        var flow = new FlowDocument { PagePadding = new Thickness(0), FontFamily = new FontFamily(ResolveEditorFamily(style.Font)),
            FontSize = style.Size, Foreground = Ink(style.Color), TextAlignment = TextAlignment.Left };
        foreach (var item in rich.Paragraphs)
        {
            var p = new Paragraph { Margin = new Thickness(item.Style.LeftIndent, item.Style.SpaceBefore,
                item.Style.RightIndent, item.Style.SpaceAfter), TextIndent = item.Style.FirstLineIndent,
                TextAlignment = Enum.Parse<TextAlignment>(item.Style.Alignment.ToString()),
                LineHeight = item.Style.Leading == 0 ? double.NaN : item.Style.Leading,
                LineStackingStrategy = item.Style.Leading == 0 ? LineStackingStrategy.MaxHeight : LineStackingStrategy.BlockLineHeight };
            foreach (var run in item.Runs) p.Inlines.Add(WriteRun(run.Text, run.Style));
            flow.Blocks.Add(p);
        }
        var editor = new RichTextBox(flow)
        {
            Padding = new Thickness(8), Background = Brushes.Transparent, Foreground = Ink(style.Color), CaretBrush = Brushes.DeepSkyBlue,
            AcceptsReturn = true, IsInactiveSelectionHighlightEnabled = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FocusVisualStyle = null, IsUndoEnabled = true
        };
        var window = new Window
        {
            Owner = EditorOwner, Title = layer is null ? "New Text Layer" : $"Edit Text · {layer.Name}",
            Width = 730, Height = 380, MinWidth = 590, MinHeight = 230,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (active.View.MovingText is not null) ClearTextMovePreview(active);
        var edit = new TextEditSession(active, editor, window, create, layer, rich);
        editingText = edit;
        var layout = new DockPanel { Margin = new Thickness(10), Background = new SolidColorBrush(Color.FromRgb(37, 40, 48)) };
        var actions = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        DockPanel.SetDock(actions, System.Windows.Controls.Dock.Bottom);
        layout.Children.Add(actions);
        var live = new CheckBox { Content = "Live preview", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        live.Click += (_, _) =>
        {
            edit.LivePreview = live.IsChecked == true;
            RefreshTextPreview(edit);
        };
        actions.Children.Add(live);
        foreach (var button in new[] { Button("Cancel", () => FinishTextEdit(cancel: true)), Button("Apply", () => FinishTextEdit()) })
        {
            DockPanel.SetDock(button, System.Windows.Controls.Dock.Right);
            actions.Children.Add(button);
        }
        var formatting = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        AddTypographyTools(formatting);
        formatting.Children.Add(Button("Layer Effects…", () =>
        {
            string? id = edit.Layer?.Id ?? edit.Create?.Id;
            FinishTextEdit();
            if (id is not null && ActiveLayer()?.Id == id) Rename(returnToText: true);
        }, "Apply the text edit and open Layer Properties"));
        if (layer is not null) formatting.Children.Add(LayerDataButton(window, layer.Id));
        DockPanel.SetDock(formatting, System.Windows.Controls.Dock.Top);
        layout.Children.Add(formatting);
        var typography = new TabControl { Width = 270, Margin = new Thickness(8, 0, 0, 0) };
        typography.Items.Add(new TabItem { Header = "Character", Content = BuildCharacterTypography() });
        typography.Items.Add(new TabItem { Header = "Paragraph", Content = BuildParagraphTypography() });
        DockPanel.SetDock(typography, System.Windows.Controls.Dock.Right);
        layout.Children.Add(typography);
        layout.Children.Add(editor);
        window.Content = layout;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(editingText, edit)) FinishTextEdit(cancel: true, windowClosed: true);
        };
        edit.Timer.Tick += (_, _) => RefreshTextPreview(edit);
        editor.TextChanged += (_, _) => TextEditChanged(edit);
        editor.SelectionChanged += (_, _) => syncTypographyToolbar?.Invoke();
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; FinishTextEdit(cancel: true); }
            else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            { e.Handled = true; FinishTextEdit(); }
        };
        SetTextEditOutline(edit, doc, rich);
        RefreshTools();
        window.Show();
        editor.Focus();
        editor.CaretPosition = flow.ContentEnd;
        Say("Edit text in the separate window. Numpad Enter or Ctrl+Enter applies. Esc cancels.");
    }

    private void TextEditorKeyMessage(ref MSG message, ref bool handled)
    {
        const int KeyDown = 0x0100;
        const int ReturnKey = 0x0D;
        const long ExtendedKey = 1L << 24;
        if (handled || message.message != KeyDown || message.wParam.ToInt64() != ReturnKey ||
            (message.lParam.ToInt64() & ExtendedKey) == 0 ||
            editingText?.Editor.IsKeyboardFocusWithin != true) return;
        handled = true;
        FinishTextEdit();
    }

    private static Command? TextEditCommand(TextEditSession edit, RichText rich, CharacterStyle fallback)
    {
        var style = rich.Paragraphs.SelectMany(p => p.Runs).FirstOrDefault()?.Style ?? fallback;
        if (edit.Create is { } create && rich.PlainText.Length > 0)
            return Command.Of("layer.create", create with { Text = rich.PlainText, Font = style.Font, Size = style.Size,
                Color = style.Color, Typography = rich });
        return edit.Layer is { } layer
            ? Command.Of("layer.text", new TextArgs(rich.PlainText, style.Font, style.Size, style.Color, Typography: rich), layer.Id)
            : null;
    }

    private static void TextEditChanged(TextEditSession edit)
    {
        edit.Modified = true;
        if (edit.LivePreview && !edit.Timer.IsEnabled) edit.Timer.Start();
    }

    private async void SetTextEditOutline(TextEditSession edit, Document original, RichText rich)
    {
        int version = ++edit.OutlineVersion;
        var target = edit.Draft ?? original;
        string? id = edit.Create?.Id ?? edit.Layer?.Id;
        var layer = target.AllLayers().FirstOrDefault(item => item.Id == id);
        PointD[][] outline = [];
        if (layer is not null)
        {
            if (edit.Draft is null && rich is { Width: > 0, Height: > 0 })
                layer = layer with { Typography = rich };
            try
            {
                outline = layer.Pixels is null && layer.Typography is not { Width: > 0, Height: > 0 }
                    ? await Task.Run(() => renderer.TextEditOutline(target, layer))
                    : renderer.TextEditOutline(target, layer);
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
            {
                System.Diagnostics.Debug.WriteLine(error.Message);
            }
        }
        else if (edit.Create is { CanvasAlignedText: true, Transform: { } position } && rich.Width > 0 && rich.Height > 0)
        {
            outline = (rich.Shape ?? SkiaRenderer.TextRectangle(rich.Width, rich.Height)).Select(ring =>
                ring.Select(point => new PointD(point.X + position.X, point.Y + position.Y)).ToArray()).ToArray();
        }
        if (!ReferenceEquals(editingText, edit) || edit.OutlineVersion != version) return;
        edit.Session.View.TextEditOutline = outline;
        edit.Session.View.InvalidateVisual();
    }

    private void RefreshTextPreview(TextEditSession edit, TextWarp? temporaryWarp = null)
    {
        edit.Timer.Stop();
        if (!ReferenceEquals(editingText, edit) || !ReferenceEquals(active, edit.Session) ||
            edit.Session.Engine.Current is not { } source) return;
        var text = ReadRichText(edit);
        if (temporaryWarp is not null) text = text with { Warp = temporaryWarp };
        var command = edit.LivePreview && (edit.Modified || temporaryWarp is not null)
            ? TextEditCommand(edit, text, textDefaults) : null;
        edit.Draft = null;
        edit.DraftCommand = null;
        edit.DraftSource = source;
        if (command is not null)
        {
            try
            {
                edit.Draft = edit.Session.Engine.Preview(source, command);
                edit.DraftCommand = command;
            }
            catch (InvalidDataException error) { Say(error.Message); }
        }
        SetTextEditOutline(edit, source, text);
        UpdateCanvas();
    }

    private void FinishTextEdit(bool cancel = false, bool windowClosed = false)
    {
        if (editingText is not { } edit) return;
        var command = !cancel && edit.Modified && ReferenceEquals(active, edit.Session)
            ? TextEditCommand(edit, ReadRichText(edit), textDefaults) : null;
        edit.Timer.Stop();
        editingText = null;
        edit.Session.View.TextEditOutline = null;
        edit.Session.View.InvalidateVisual();
        syncTypographyToolbar = null;
        if (!windowClosed) edit.Window.Close();
        if (command is not null)
        {
            bool matchesPreview = ReferenceEquals(edit.DisplayedSource, edit.Session.Engine.Current) &&
                edit.DisplayedCommand is { } displayed && displayed.Name == command.Name && displayed.Target == command.Target &&
                displayed.Args.GetRawText() == command.Args.GetRawText();
            edit.Session.KeepTextFrame = matchesPreview;
            var exactFrame = matchesPreview && timelinePlaying is null && edit.Session.TimelineTween is null
                ? edit.DisplayedCpuFrame : null;
            Run(command.Name, command.Args, command.Target, edit.Create?.Id ?? edit.Layer?.Id, beforeRefresh: session =>
            {
                if (exactFrame is null) return;
                session.Rendered = session.Engine.Current;
                session.RenderedVisual = session.Rendered is { } rendered
                    ? AnimationTimeline.WithAudioTime(rendered, KeyPlaybackTime(session, rendered)) : null;
                session.Frame = exactFrame.Bitmap;
                session.Composite = exactFrame.Pixels;
                session.RenderBackend = exactFrame.Backend;
                renderer.Diagnostics?.Count("Committed text preview reuse");
            });
        }
        else
        {
            if (edit.Draft is not null || edit.DisplayedCommand is not null) UpdateCanvas();
            RefreshTools();
        }
    }

    private static Brush Ink(string hex) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
    private static Run WriteRun(string content, CharacterStyle s)
    {
        var ink = (SolidColorBrush)Ink(s.Color);
        var color = ink.Color;
        var backdrop = .2126 * color.R + .7152 * color.G + .0722 * color.B < 105 ? Brushes.Gainsboro : null;
        var run = new Run(content) { Tag = s, FontFamily = new FontFamily(ResolveEditorFamily(s.Font)), FontSize = s.Size,
            FontWeight = FontWeight.FromOpenTypeWeight(s.FauxBold ? Math.Max(700, s.Weight) : s.Weight),
            FontStyle = s.Italic || s.FauxItalic ? FontStyles.Italic : FontStyles.Normal,
            Foreground = ink, Background = backdrop, BaselineAlignment = s.Script switch
            {
                TextScript.Superscript => BaselineAlignment.Superscript, TextScript.Subscript => BaselineAlignment.Subscript, _ => BaselineAlignment.Baseline
            } };
        var lines = new TextDecorationCollection();
        if (s.Underline) lines.Add(TextDecorations.Underline[0]);
        if (s.Strike) lines.Add(TextDecorations.Strikethrough[0]);
        run.TextDecorations = lines;
        return run;
    }

    private static CharacterStyle ReadRun(Run run)
    {
        var baseline = run.Tag as CharacterStyle ?? new();
        return baseline with { Font = run.FontFamily.Source, Size = Math.Clamp(FiniteTextMetric(run.FontSize, baseline.Size), 1, 512),
            Color = run.Foreground is SolidColorBrush ink ? ink.Color.ToString() : baseline.Color,
            Weight = baseline.FauxBold && run.FontWeight.ToOpenTypeWeight() == Math.Max(700, baseline.Weight)
                ? baseline.Weight : Math.Clamp(run.FontWeight.ToOpenTypeWeight(), 100, 950),
            Italic = baseline.FauxItalic ? baseline.Italic : run.FontStyle != FontStyles.Normal,
            Underline = run.TextDecorations?.Any(line => line.Location == TextDecorationLocation.Underline) == true,
            Strike = run.TextDecorations?.Any(line => line.Location == TextDecorationLocation.Strikethrough) == true,
            Script = run.BaselineAlignment switch
            {
                BaselineAlignment.Subscript => TextScript.Subscript, BaselineAlignment.Superscript => TextScript.Superscript, _ => TextScript.Normal
            } };
    }

    private static IEnumerable<Inline> TextInlines(InlineCollection items)
    {
        foreach (var inline in items)
            if (inline is Span span)
                foreach (var item in TextInlines(span.Inlines)) yield return item;
            else yield return inline;
    }

    private static double FiniteTextMetric(double value, double fallback = 0) => double.IsFinite(value) ? value : fallback;

    private static RichText ReadRichText(TextEditSession edit)
    {
        var paragraphs = new List<TextParagraph>();
        foreach (var p in edit.Editor.Document.Blocks.OfType<Paragraph>())
        {
            var settings = new ParagraphStyle(Enum.Parse<TextAlignmentMode>(p.TextAlignment.ToString()), FiniteTextMetric(p.LineHeight),
                FiniteTextMetric(p.Margin.Left), FiniteTextMetric(p.Margin.Right), FiniteTextMetric(p.TextIndent),
                FiniteTextMetric(p.Margin.Top), FiniteTextMetric(p.Margin.Bottom));
            var runs = new List<TextRun>();
            void AddParagraph() { paragraphs.Add(new(runs.ToArray(), settings)); runs.Clear(); }
            foreach (var inline in TextInlines(p.Inlines))
            {
                if (inline is LineBreak) { AddParagraph(); continue; }
                if (inline is not Run run) continue;
                CharacterStyle style = ReadRun(run);
                if (runs.LastOrDefault() is { } previous && previous.Style == style)
                    runs[^1] = previous with { Text = previous.Text + run.Text };
                else runs.Add(new(run.Text, style));
            }
            AddParagraph();
        }
        return new(paragraphs.Count == 0 ? [new([], new())] : paragraphs.ToArray(), edit.Warp, edit.Width, edit.Height, edit.Shape);
    }

    private CharacterStyle CurrentTextStyle()
    {
        if (editingText?.Editor.Selection.Start is { } point)
        {
            if (point.Parent is Run run) return ReadRun(run);
            if (point.GetAdjacentElement(LogicalDirection.Forward) is Run next) return ReadRun(next);
            if (point.GetAdjacentElement(LogicalDirection.Backward) is Run previous) return ReadRun(previous);
        }
        return textDefaults;
    }

    private void SetTextProperty(DependencyProperty property, object value, Func<CharacterStyle, CharacterStyle> update,
        bool applyToAllWhenNoSelection = false)
    {
        textDefaults = update(textDefaults);
        if (editingText is not { } edit) return;
        var editor = edit.Editor;
        if (!editor.Selection.IsEmpty) SetCustomTextStyle(update);
        else if (applyToAllWhenNoSelection && new TextRange(editor.Document.ContentStart, editor.Document.ContentEnd).Text.TrimEnd('\r', '\n').Length > 0)
        {
            int offset = editor.Document.ContentStart.GetOffsetToPosition(editor.CaretPosition);
            editor.SelectAll();
            SetCustomTextStyle(update);
            var caret = editor.Document.ContentStart.GetPositionAtOffset(offset) ?? editor.Document.ContentEnd;
            editor.Selection.Select(caret, caret);
        }
        else editor.Selection.ApplyPropertyValue(property, value);
        TextEditChanged(edit);
    }

    private void SetCustomTextStyle(Func<CharacterStyle, CharacterStyle> update)
    {
        textDefaults = update(textDefaults);
        if (editingText is not { } edit) return;
        var selection = edit.Editor.Selection;
        if (selection.IsEmpty)
        {
            if (selection.Start.Parent is Run run) run.Tag = update(ReadRun(run));
            TextEditChanged(edit);
            return;
        }
        var affected = edit.Editor.Document.Blocks.OfType<Paragraph>().SelectMany(p => TextInlines(p.Inlines)).OfType<Run>()
            .Where(run => run.ContentEnd.CompareTo(selection.Start) > 0 && run.ContentStart.CompareTo(selection.End) < 0)
            .Select(run => (Run: run, Start: Math.Max(0, run.ContentStart.GetOffsetToPosition(selection.Start)),
                End: Math.Min(run.Text.Length, run.ContentStart.GetOffsetToPosition(selection.End))))
            .ToArray();
        Run? first = null, last = null;
        foreach (var item in affected)
        {
            if (item.End <= item.Start) continue;
            var run = item.Run;
            var container = run.Parent is Span span ? span.Inlines : ((Paragraph)run.Parent).Inlines;
            var style = ReadRun(run);
            if (item.Start > 0) container.InsertBefore(run, WriteRun(run.Text[..item.Start], style));
            var changed = WriteRun(run.Text[item.Start..item.End], update(style));
            container.InsertBefore(run, changed);
            if (item.End < run.Text.Length) container.InsertBefore(run, WriteRun(run.Text[item.End..], style));
            container.Remove(run);
            first ??= changed;
            last = changed;
        }
        if (first is not null && last is not null) selection.Select(first.ContentStart, last.ContentEnd);
        TextEditChanged(edit);
    }
}
