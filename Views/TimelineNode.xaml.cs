using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

internal sealed record HistoryRow(HistoryPage Page, TimelineGroup Group, string Day = "", bool Child = false, bool Last = false)
{
    internal TimelineEvent Item => Group.Events[0];
    internal string Key => Group.Id;
    internal string Clock => (Item.Run?.Estimated == true ? "约 " : "") + Item.Time.LocalDateTime.ToString("HH:mm:ss");
}

public sealed partial class TimelineNode : UserControl
{
    private bool _binding;
    private HistoryRow? _row;
    internal HistoryRow? Row => _row;
    internal void FocusHeader() => HistoryPage.Descendants<ToggleButton>(Card).FirstOrDefault()?.Focus(FocusState.Programmatic);

    public TimelineNode()
    {
        InitializeComponent();
        DataContextChanged += (_, args) => Bind(args.NewValue as HistoryRow);
        ActualThemeChanged += (_, _) =>
        {
            if (_row != null) Draw(_row, Card.IsExpanded);
        };
    }

    private void Bind(HistoryRow? row)
    {
        if (_row == row) return;
        _binding = true;
        _row = row;
        if (row?.Child != true)
            while (Axis.Children.Count > 1) Axis.Children.RemoveAt(Axis.Children.Count - 1);
        Card.Content = null;
        Card.IsExpanded = false;
        if (row != null)
        {
            var e = row.Item;
            var group = row.Group;
            var multiple = group.Multiple;
            var current = e.Type == EventType.Combination && e.Target?.Current == true;
            Day.Text = row.Day;
            Day.Visibility = row.Day == "" ? Visibility.Collapsed : Visibility.Visible;
            Title.Text = group.Title;
            Badge.Visibility = Active.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
            Summary.Text = group.Summary;
            if (!multiple && e.Run != null && e.Warning)
            {
                var parts = e.Summary.Split(" · ", 2);
                if (parts[0] != e.Title) Title.Text += " · " + parts[0];
                Summary.Text = parts.Length > 1 ? parts[1] : "";
            }
            Summary.Visibility = Summary.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Clock.Text = multiple ? $"{group.Events[^1].Run!.Start.LocalDateTime:HH:mm} – {e.Time.LocalDateTime:HH:mm}" : row.Clock;
            Card.Margin = row.Child ? new Thickness(-1, 0, -1, 0) : new Thickness(36, 0, 8, 6);
            Card.CornerRadius = new CornerRadius(row.Child ? 0 : 7);
            Above.Visibility = row.Day == "" ? Visibility.Visible : Visibility.Collapsed;
            var success = e.Run?.Result == RunResult.Success;
            Success.Visibility = success ? Visibility.Visible : Visibility.Collapsed;
            Failure.Visibility = e.Warning ? Visibility.Visible : Visibility.Collapsed;
            Neutral.Visibility = !current && !e.Warning && !success ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(Card, $"{row.Day} {Clock.Text} {Title.Text} {(current ? "当前组合" : "")} {Summary.Text}");
            Card.IsExpanded = row.Page.IsOpen(row.Key);
            if (Card.IsExpanded) Fill(row);
            Draw(row, Card.IsExpanded);
        }
        _binding = false;
    }

    private void Draw(HistoryRow row, bool expanded)
    {
        var group = row.Group.Multiple;
        var size = group ? 16 : row.Child ? 9 : 12;
        Point.Width = Point.Height = size;
        Point.Margin = new Thickness(0, -size / 2d, 0, 0);
        foreach (var dot in new[] { Success, Failure, Neutral })
        {
            dot.StrokeThickness = group ? 2.5 : 1;
            dot.Fill = group && expanded || row.Item.Run?.Result == RunResult.Unknown ? null : dot.Stroke;
        }
        Below.Visibility = row.Last && !(group && expanded) ? Visibility.Collapsed : Visibility.Visible;
        for (var i = 1; i < Axis.Children.Count; i++)
            Axis.Children[i].Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        MeasureMarker();
    }

    private void HeadingChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 300;
        Grid.SetColumn(Clock, compact ? 0 : 1);
        Grid.SetRow(Clock, compact ? 1 : 0);
        MeasureMarker();
    }

    private void Measured(object sender, SizeChangedEventArgs args) => MeasureMarker();

    // Markers share the outer axis. Measure each native header and content independently
    // so wrapping, a second expansion or a DPI change shifts only the following events.
    private void MeasureMarker()
    {
        if (_row == null || Card.ActualHeight == 0) return;
        var header = HistoryPage.Descendants<ToggleButton>(Card).FirstOrDefault();
        var height = header?.ActualHeight ?? Heading.ActualHeight + 20;
        if (height <= 0) return;
        var y = Math.Round(height / 2);
        Marker.RowDefinitions[0].Height = new GridLength(y);
        Marker.Height = _row.Group.Multiple && Card.IsExpanded ? height :
            Card.ActualHeight + Card.Margin.Bottom;
    }

    private void Expanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (_binding || _row is not { } row) return;
        row.Page.Toggle(this, row.Key, true);
        Fill(row);
        Draw(row, true);
    }

    private void CollapsedCard(Expander sender, ExpanderCollapsedEventArgs args)
    {
        if (_binding || _row is not { } row || sender.IsExpanded) return;
        row.Page.Toggle(this, row.Key, false);
        Draw(row, false);
    }

    private void Fill(HistoryRow row)
    {
        if (Card.Content != null) return;
        if (!row.Group.Multiple)
        {
            Card.Content = row.Page.Detail(row);
            return;
        }

        var panel = new StackPanel();
        var entries = row.Group.Events;
        var index = 0;
        void Append()
        {
            var end = Math.Min(entries.Count, Math.Max(index + 24, row.Page.Displayed(row.Key)));
            row.Page.RememberCount(row.Key, end);
            while (index < end)
            {
                var entry = entries[index++];
                var child = new TimelineNode
                {
                    DataContext = new HistoryRow(row.Page, new([entry]), Child: true, Last: row.Last && index == entries.Count)
                };
                child.Axis.Children.Remove(child.Marker);
                Axis.Children.Add(child.Marker);
                panel.Children.Add(child);
            }
            if (index == entries.Count) return;
            var more = new Button { Content = $"继续显示 · 剩余 {entries.Count - index} 次", Margin = new Thickness(16, 6, 0, 6) };
            more.Click += (_, _) => { panel.Children.Remove(more); Append(); };
            panel.Children.Add(more);
        }
        Append();
        Card.Content = panel;
    }
}
