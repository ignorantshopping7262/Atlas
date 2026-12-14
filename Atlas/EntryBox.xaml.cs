using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Atlas;

public partial class EntryBox : UserControl
{
    private const int MaxInputLength = 2000;
    private readonly Dictionary<string, Border> chips = new(StringComparer.OrdinalIgnoreCase);
    internal event Action? EntriesChanged;
    internal event Action<string>? Feedback;

    public EntryBox()
    {
        InitializeComponent();
        DataObject.AddPastingHandler(Query, PasteEntries);
    }

    internal string[] Values => chips.Keys
        .Concat(SearchTerms.Split(Query.Text).Where(SearchTerms.IsEntry))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal bool HasInvalidDraft => SearchTerms.Split(Query.Text).Any(value => !SearchTerms.IsEntry(value));

    internal void FocusInput() => Query.Focus();

    internal void Restore(string input)
    {
        chips.Clear();
        Chips.Children.Clear();
        ChipScroll.Visibility = Visibility.Collapsed;
        var terms = SearchTerms.Split(input).Where(SearchTerms.IsEntry).ToArray();
        Query.Text = terms.Length == 1 ? terms[0] : "";
        if (terms.Length > 1) AddBatch(input);
        else EntriesChanged?.Invoke();
    }

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (Placeholder is not null) Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EntriesChanged?.Invoke();
    }

    private void QueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(Query.Text)) return;
            if (!HasInvalidDraft || SearchTerms.Split(Query.Text).Count() > 1)
            {
                var input = Query.Text;
                Query.Clear();
                AddBatch(input);
            }
            else Feedback?.Invoke("Enter a valid name, username or email.");
        }
        else if (e.Key == Key.Back && Query.Text.Length == 0 && chips.Count > 0)
        {
            e.Handled = true;
            Remove(chips.Keys.Last());
        }
    }

    private void PasteEntries(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text
            || text.IndexOfAny([',', ';', '\r', '\n']) < 0) return;

        e.CancelCommand();
        var draft = Query.Text.Remove(Query.SelectionStart, Query.SelectionLength);
        Query.Clear();
        AddBatch(draft + "," + text);
    }

    private void AddBatch(string input)
    {
        var rejected = 0;
        var atLimit = false;
        var duplicate = false;
        var occupied = chips.Keys.Sum(term => term.Length + 1);
        foreach (var term in SearchTerms.Split(input))
        {
            if (!SearchTerms.IsEntry(term)) { rejected++; continue; }
            if (chips.ContainsKey(term)) { duplicate = true; continue; }
            if (occupied + term.Length + 1 > MaxInputLength) { atLimit = true; continue; }
            AddChip(term);
            occupied += term.Length + 1;
        }
        EntriesChanged?.Invoke();
        if (atLimit) Feedback?.Invoke("Entry limit reached.");
        else if (rejected > 0) Feedback?.Invoke(rejected == 1 ? "One invalid entry was skipped." : $"{rejected:N0} invalid entries were skipped.");
        else if (duplicate) Feedback?.Invoke("Duplicate entries were skipped.");
        Dispatcher.InvokeAsync(ChipScroll.ScrollToBottom, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void AddChip(string term)
    {
        var label = new TextBlock { Text = term, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 210, ToolTip = term, Margin = new(0, 0, 5, 0) };
        var remove = new Button
        {
            Style = (Style)FindResource("ChromeButton"), Width = 24, MinHeight = 24,
            Content = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L7,7 M7,0 L0,7"), Stroke = (Brush)FindResource("Accent"), StrokeThickness = 1.3 },
            ToolTip = "Remove entry"
        };
        AutomationProperties.SetName(remove, $"Remove {term}");
        remove.Click += (_, _) => { FocusInput(); Remove(term); };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(label);
        panel.Children.Add(remove);
        var move = new TranslateTransform { Y = 4 };
        var chip = new Border
        {
            Background = (Brush)FindResource("ChipFill"), BorderBrush = (Brush)FindResource("ChipLine"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Margin = new(0, 0, 6, 5),
            Padding = new(9, 0, 2, 0), Child = panel, RenderTransform = move
        };
        chips.Add(term, chip);
        ChipScroll.Visibility = Visibility.Visible;
        Chips.Children.Add(chip);
        if (SystemParameters.ClientAreaAnimation)
        {
            chip.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(4, 0, TimeSpan.FromMilliseconds(160))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        }
        move.Y = 0;
    }

    private void Remove(string term)
    {
        if (!chips.Remove(term, out var chip)) return;
        EntriesChanged?.Invoke();
        chip.IsEnabled = false;
        chip.IsHitTestVisible = false;
        if (!SystemParameters.ClientAreaAnimation) { Finish(); return; }
        var fade = new DoubleAnimation(chip.Opacity, 0, TimeSpan.FromMilliseconds(135));
        fade.Completed += (_, _) => Finish();
        chip.BeginAnimation(OpacityProperty, fade);

        void Finish()
        {
            Chips.Children.Remove(chip);
            if (Chips.Children.Count == 0) ChipScroll.Visibility = Visibility.Collapsed;
        }
    }
}
