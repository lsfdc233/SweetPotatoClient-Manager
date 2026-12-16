using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SweetPotatoManager.Services;
using Windows.Foundation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage
{
    private static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private ContentDialog Dialog(string title, FrameworkElement content, string accept = "") => new()
    {
        Title = title,
        XamlRoot = XamlRoot,
        RequestedTheme = ActualTheme,
        PrimaryButtonText = accept,
        CloseButtonText = accept == "" ? "关闭" : "取消",
        Content = new ScrollViewer { Content = content, MaxHeight = Math.Clamp(ActualHeight - 190, 160, 550), Padding = new Thickness(0, 0, 10, 0) }
    };

    private void SurfaceChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_loaded || Math.Abs(e.PreviousSize.Width - e.NewSize.Width) < 1) return;
        SizeHome();
        DrawTiles();
    }

    private void SizeHome()
    {
        var width = Surface.ActualWidth;
        var pad = width < 640 ? 12 : 24;
        Surface.Padding = new Thickness(pad, 16, pad, 32);
        var area = width - pad * 2;
        var compact = _home.Style == 2;
        var wide = area >= 568;
        var bar = compact && wide;
        var (columns, unit) = HomeSettings.GridSize(area);
        double inset = Math.Max(0, (area - columns * (unit + 12) + 12) / 2);
        Hero.Margin = TileBar.Margin = new Thickness(inset, 0, inset, 0);
        Hero.MinHeight = compact ? 0 : _home.Style == 1 ? (wide ? 342 : 490) : 0;
        HeroBody.VerticalAlignment = _home.Style == 1 ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        var side = area >= 630 ? 24 : 12;
        HeroBody.Padding = new Thickness(side, compact ? 12 : 20, side, compact ? 12 : 20);
        Grid.SetRow(Calendar, wide ? 0 : 3);
        Grid.SetColumn(Calendar, wide ? 1 : 0);
        Grid.SetRowSpan(Calendar, wide ? 3 : 1);
        Calendar.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Calendar.Margin = new Thickness(0, wide ? 0 : 16, 0, 0);
        Calendar.Width = wide ? 284 : double.NaN;
        Greeting.FontSize = compact || area < 630 ? 18 : 24;
        AvatarFrame.Height = AvatarFrame.Width = compact ? 42 : 52;
        Grid.SetColumn(Actions, bar ? 1 : 0);
        Grid.SetRow(Actions, bar ? 0 : 2);
        Grid.SetRowSpan(Actions, bar ? 2 : 1);
        Grid.SetColumnSpan(Actions, 1);
        StatusLine.Margin = new Thickness(2, bar ? 2 : 12, 0, bar ? 0 : 12);
        Play.MinWidth = area >= 630 ? 124 : 98;
        Actions.Orientation = area < 300 ? Orientation.Vertical : Orientation.Horizontal;
        Replay.Visibility = area < 285 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static LinearGradientBrush Overlay(int shade)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        brush.GradientStops.Add(new GradientStop { Color = Color(0x061836, (byte)(108 + shade * 1.22)).Color, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Color(0x0c2050, (byte)(72 + shade)).Color, Offset = .28 });
        brush.GradientStops.Add(new GradientStop { Color = Color(0x142e60, (byte)(shade * .35)).Color, Offset = .65 });
        brush.GradientStops.Add(new GradientStop { Color = Color(0x122850, (byte)(shade * .55)).Color, Offset = 1 });
        return brush;
    }

    private static async Task<BitmapImage> BackgroundImage(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 25_000_000) throw new IOException("图片超过 25 MB。");
        using var stream = input.AsRandomAccessStream();
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var width = decoder.OrientedPixelWidth;
        var height = decoder.OrientedPixelHeight;
        if ((long)width * height > 64_000_000) throw new IOException("图片尺寸过大。");
        var image = new BitmapImage();
        if (width >= height && width > 1920) image.DecodePixelWidth = 1920;
        if (height > width && height > 1920) image.DecodePixelHeight = 1920;
        stream.Seek(0);
        await image.SetSourceAsync(stream);
        return image;
    }

    private string? _backgroundPath;

    // Decode before switching the brush. A cold file URI can otherwise leave the first frame blank.
    private async Task LoadLandscape(string requested)
    {
        _backgroundPath = requested;
        foreach (var file in new[] { requested, Asset("HomeLandscape") }.Distinct())
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            try
            {
                var image = await BackgroundImage(file);
                if (_backgroundPath != requested) return;
                Landscape.ImageSource = image;
                if (_welcome?.Background is ImageBrush backdrop) backdrop.ImageSource = image;
                return;
            }
            catch (Exception ex)
            {
                if (_backgroundPath != requested) return;
                _context.AddLog("加载首页背景失败：" + ex.Message);
                if (file == requested) Warn("自定义背景不可用，已回退到默认背景。");
            }
        }
    }

    private void ApplyStyle()
    {
        if (_backgroundPath != _home.Background) _ = LoadLandscape(_home.Background);
        Shade.Fill = Overlay(_home.Shade);
        SizeHome();
        Sync();
        DrawCalendar();
        DrawTiles();
    }

    private async void EditCard(object sender, RoutedEventArgs e)
    {
        var selection = _home.Copy();
        var panel = new StackPanel { Spacing = 12, Width = Math.Min(416, Math.Max(232, ActualWidth - 72)) };
        var preview = new Grid { CornerRadius = new CornerRadius(9) };
        var overlay = new Grid { Padding = new Thickness(14) };
        var sample = Label(Greeting.Text, 17, true);
        sample.Foreground = Color(0xffffff);
        overlay.Children.Add(sample);
        preview.Children.Add(overlay);
        panel.Children.Add(new Grid { Height = 150, Children = { preview } });
        panel.Children.Add(Label("卡片样式", 14, true));
        var choices = new RadioButtons { MaxColumns = 3 };
        foreach (var name in new[] { "标准式", "沉浸式", "紧凑式" }) choices.Items.Add(name);
        choices.SelectedIndex = selection.Style;
        panel.Children.Add(choices);
        var hint = Wrapped("");
        var previewBrush = new ImageBrush { ImageSource = Landscape.ImageSource, Stretch = Stretch.UniformToFill };
        preview.Background = previewBrush;
        var reset = Btn("恢复默认背景", () => selection.Background = "", subtle: true);
        reset.Click += (_, _) =>
        {
            previewBrush.ImageSource = new BitmapImage(new Uri(Asset("HomeLandscape")));
            Preview();
        };
        var choose = Btn("选择背景图", Pick, "\uE91B");
        panel.Children.Add(Pair(choose, reset));
        panel.Children.Add(hint);
        var slider = new Slider { Minimum = 65, Maximum = 100, Value = selection.Shade, Header = "背景压暗", StepFrequency = 1 };
        panel.Children.Add(slider);
        var daily = new CheckBox { Content = "每天首次打开时显示欢迎页", IsChecked = selection.Daily };
        panel.Children.Add(daily);
        if (Editing) panel.Children.Add(Wrapped("应用后点击「保存布局」保留更改。"));
        var dialog = Dialog("编辑启动卡片与欢迎页", panel, Editing ? "应用" : "保存");

        void Preview()
        {
            preview.Height = selection.Style switch { 1 => 150, 2 => 62, _ => 106 };
            sample.VerticalAlignment = selection.Style == 1 ? VerticalAlignment.Bottom : VerticalAlignment.Center;
            overlay.Background = Overlay(selection.Shade);
            reset.IsEnabled = !string.IsNullOrEmpty(selection.Background);
            hint.Text = selection.Style == 2 ? "紧凑式只显示启动栏。" : "启动卡片与欢迎页共用背景。图片保留在原位置。";
        }

        async void Pick()
        {
            try
            {
                var picker = new FileOpenPicker();
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(AppServices.MainWindow!));
                foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp" }) picker.FileTypeFilter.Add(ext);
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                if (file.Path.StartsWith(@"\\") || !File.Exists(file.Path)) throw new IOException("请选择本机文件。");
                previewBrush.ImageSource = await BackgroundImage(file.Path);
                selection.Background = file.Path;
                Preview();
            }
            catch (Exception ex) { hint.Text = "无法读取图片：" + ex.Message; }
        }
        choices.SelectionChanged += (_, _) => { if (choices.SelectedIndex >= 0) { selection.Style = choices.SelectedIndex; Preview(); } };
        slider.ValueChanged += (_, _) => { selection.Shade = (int)slider.Value; overlay.Background = Overlay(selection.Shade); };
        Preview();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _home.Background = selection.Background;
        _home.Style = selection.Style;
        _home.Shade = selection.Shade;
        _home.Daily = daily.IsChecked == true;
        Save();
        ApplyStyle();
    }

    private Grid? _welcome;
    private CancellationTokenSource? _animation;
    private void ReplayClicked(object sender, RoutedEventArgs e) => ShowWelcome();

    internal void WelcomeToday()
    {
        _pendingWelcome = !_loaded;
        if (_pendingWelcome || !_home.Daily || string.IsNullOrWhiteSpace(_context.State.PlayerName)) return;
        var key = DateTime.Today.ToString("yyyy-MM-dd");
        if (_home.LastWelcome == key) return;
        _home.LastWelcome = key;
        Save();
        ShowWelcome();
    }

    private void EndWelcome()
    {
        _animation?.Cancel();
        if (_welcome?.Parent is Grid host) host.Children.Remove(_welcome);
        _welcome = null;
    }

    private async void ShowWelcome()
    {
        if (AppServices.MainWindow is not MainWindow window || !_loaded) return;
        EndWelcome();
        using var cancellation = new CancellationTokenSource();
        _animation = cancellation;
        var token = cancellation.Token;
        var host = window.HomeOverlay;
        Scroller.ChangeView(null, 0, null, true);
        var cover = new Grid
        {
            Background = new ImageBrush { ImageSource = Landscape.ImageSource, Stretch = Stretch.UniformToFill },
            RequestedTheme = ElementTheme.Dark
        };
        _welcome = cover;
        Grid.SetRow(cover, 1);
        var tint = new Grid { Background = Color(0x081b44, (byte)(65 + _home.Shade)) };
        cover.Children.Add(tint);
        var intro = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var portrait = new Border { Width = 84, Height = 84, CornerRadius = new CornerRadius(14), Child = new Image { Source = PlayerAvatar.Source, Stretch = Stretch.UniformToFill } };
        intro.Children.Add(portrait);
        foreach (var line in new[] { Label($"{Hello}，{_context.State.PlayerName}", 32, true), Label("欢迎回到 SweetPotato", 18), Label(DateTime.Today.ToString("M 月 d 日 · dddd")) })
        {
            line.Foreground = Color(0xffffff); line.HorizontalAlignment = HorizontalAlignment.Center;
            intro.Children.Add(line);
        }
        tint.Children.Add(intro);
        var skip = Btn("跳过", EndWelcome, "\uE72A");
        skip.HorizontalAlignment = HorizontalAlignment.Right; skip.VerticalAlignment = VerticalAlignment.Bottom;
        skip.Margin = new Thickness(24);
        tint.Children.Add(skip);
        cover.Tapped += (_, _) => EndWelcome();
        cover.KeyDown += (_, args) => { if (args.Key is Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Space or Windows.System.VirtualKey.Enter) { args.Handled = true; EndWelcome(); } };
        host.Children.Add(cover);
        try
        {
            await Task.Delay(50, token);
            skip.Focus(FocusState.Programmatic);
            await Task.Delay(1550, token);
            if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
            var target = Hero.TransformToVisual(cover).TransformPoint(default);
            var origin = portrait.TransformToVisual(cover).TransformPoint(default);
            var finish = AvatarFrame.TransformToVisual(cover).TransformPoint(default);
            var w = cover.ActualWidth; var h = cover.ActualHeight;
            intro.Children.Remove(portrait);
            cover.Children.Add(portrait);
            portrait.HorizontalAlignment = cover.HorizontalAlignment = HorizontalAlignment.Left;
            portrait.VerticalAlignment = cover.VerticalAlignment = VerticalAlignment.Top;
            skip.Opacity = 0;
            intro.Visibility = Visibility.Collapsed;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var t = Math.Min(1, timer.Elapsed.TotalMilliseconds / 550);
                var p = t * t * (3 - 2 * t);
                cover.Width = w + (Hero.ActualWidth - w) * p;
                cover.Height = h + (Hero.ActualHeight - h) * p;
                cover.Margin = new Thickness(target.X * p, target.Y * p, 0, 0);
                cover.CornerRadius = new CornerRadius(16 * p);
                portrait.Margin = new Thickness(origin.X * (1 - p) + (finish.X - target.X) * p, origin.Y * (1 - p) + (finish.Y - target.Y) * p, 0, 0);
                portrait.Width = portrait.Height = 84 + (AvatarFrame.ActualWidth - 84) * p;
                cover.Opacity = Math.Min(1, (1 - p) * 4);
                if (t >= 1) break;
                await Task.Delay(16, token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_animation == cancellation) { _animation = null; EndWelcome(); if (_loaded) Replay.Focus(FocusState.Programmatic); }
        }
    }
}
