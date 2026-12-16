using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;
using Windows.System;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage
{
    private HomeDay[] _days = [];
    private int _skipped, _dayIndex = 29;
    private readonly List<Button> _cells = [];

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || Mode.SelectedIndex == -1) return;
        _home.Crashes = Mode.SelectedIndex == 1;
        Save();
        DrawCalendar();
    }

    private static string DateText(HomeDay day) => day.Date.ToString("MM 月 dd 日") + " · 周" +
        "日一二三四五六"[(int)day.Date.DayOfWeek];
    private static string Summary(HomeDay day) => day.Runs.Length == 0 ? "无记录" :
        $"{day.Time} · {day.Crashes} 次崩溃" + (day.StartupFailures == 0 ? "" : $" · 启动失败 {day.StartupFailures} 次");

    private void DrawCalendar()
    {
        Matrix.Children.Clear();
        Matrix.ColumnDefinitions.Clear();
        Matrix.RowDefinitions.Clear();
        _cells.Clear();
        if (_home.Style == 2) return;
        bool crash = _home.Crashes;
        Unit.Text = crash ? "次崩溃" : "天活跃";
        DayList.IsEnabled = _days.Length > 0;
        if (_days.Length == 0)
        {
            Total.Text = "—";
            Duration.Text = _context.State.Client.Exists ? "正在读取记录…" : "暂无记录";
            return;
        }
        Total.Text = (crash ? _days.Sum(d => d.Crashes) : _days.Count(d => d.Active)).ToString();
        Duration.Text = crash ? $"启动失败 {_days.Sum(d => d.StartupFailures)} 次" :
            HomeDay.Format(TimeSpan.FromTicks(_days.Sum(d => d.Duration.Ticks)));
        var offset = ((int)_days[0].Date.DayOfWeek + 6) % 7;
        for (int col = 0; col <= 1 + (offset + 29) / 7; col++)
            Matrix.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(col == 0 ? 22 : 18) });
        for (int row = 0; row < 7; row++)
        {
            Matrix.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
            var text = Label("一二三四五六日"[row].ToString(), 11);
            Grid.SetRow(text, row);
            Matrix.Children.Add(text);
        }
        uint[] colors = crash ? [0x526680, 0x87d5b5, 0xffc77d, 0xff9758, 0xf56048, 0xd73548, 0xffdf70] :
            [0x526680, 0xa5f0cf, 0x56d9ac, 0x25b785, 0x108663];
        foreach (var day in _days)
        {
            var index = _cells.Count;
            var cell = Btn("", () => _ = ShowDay(day), subtle: true, hint: DateText(day) + "\n" + Summary(day));
            cell.Width = cell.Height = cell.MinWidth = cell.MinHeight = 18;
            cell.Padding = new Thickness(0);
            cell.BorderThickness = new Thickness(0);
            cell.Content = new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(index == 29 ? 1.5 : 0),
                BorderBrush = Color(0xffffff),
                Background = Color(colors[day.Level(crash)])
            };
            cell.IsTabStop = index == _dayIndex;
            cell.KeyDown += DayKey;
            Grid.SetRow(cell, (offset + index) % 7);
            Grid.SetColumn(cell, 1 + (offset + index) / 7);
            Matrix.Children.Add(cell);
            _cells.Add(cell);
        }
    }

    private void DayKey(object sender, KeyRoutedEventArgs e)
    {
        int i = _cells.IndexOf((Button)sender);
        var dest = e.Key switch
        {
            VirtualKey.Up => i - 1,
            VirtualKey.Down => i + 1,
            VirtualKey.Left => i - 7,
            VirtualKey.Right => i + 7,
            VirtualKey.Home => 0,
            VirtualKey.End => 29,
            _ => -100
        };
        if (dest == -100) return;
        e.Handled = true;
        _dayIndex = Math.Clamp(dest, 0, 29);
        foreach (var cell in _cells) cell.IsTabStop = cell == _cells[_dayIndex];
        _cells[_dayIndex].Focus(FocusState.Keyboard);
    }

    private async void DaysClicked(object sender, RoutedEventArgs e) => await ShowDays();
    private async Task ShowDays()
    {
        while (IsLoaded)
        {
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(Wrapped("按本地日期统计日志中的运行时长，含菜单和挂机。无记录不代表未游玩。崩溃日历中，黄色表示当天有启动失败、没有运行崩溃。"
                + (_skipped == 0 ? "" : $" 有 {_skipped} 项未能读取。")));
            var dialog = Dialog("最近 30 天", panel);
            HomeDay? selected = null;
            foreach (var day in _days.Reverse())
            {
                var item = Btn("", () => { selected = day; dialog.Hide(); }, subtle: true);
                item.HorizontalAlignment = item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                var text = Wrapped(Summary(day));
                text.FontSize = 13;
                var line = new Grid { ColumnSpacing = 12 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition());
                line.Children.Add(Label(DateText(day), 13));
                Grid.SetColumn(text, 1);
                line.Children.Add(text);
                item.Content = line;
                item.MinHeight = 40;
                panel.Children.Add(item);
            }
            await dialog.ShowAsync();
            if (selected == null || !IsLoaded || !await ShowDay(selected, true)) break;
        }
    }

    private async Task<bool> ShowDay(HomeDay day, bool back = false)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Wrapped(Summary(day)));
        foreach (var run in day.Runs)
        {
            panel.Children.Add(Label($"{run.Start.LocalDateTime:MM/dd HH:mm} – {run.End.LocalDateTime:MM/dd HH:mm} · {run.Label}", 14, true));
            panel.Children.Add(Wrapped(run.Summary + (run.Estimated ? "（时间估算）" : "")));
            foreach (var source in run.Sources.Where(s => s.StartsWith("crash-reports/") || s.StartsWith("hs_err_pid")))
                panel.Children.Add(Btn("定位报告", () => OpenPath(source, true)));
        }
        var dialog = Dialog(DateText(day), panel, back ? "返回日期列表" : "");
        dialog.SecondaryButtonText = "历史与恢复";
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary) AppServices.Navigate("history");
        return result == ContentDialogResult.Primary;
    }
}
