using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SweetPotatoManager.Views;
using Windows.Graphics;
using Windows.System;

namespace SweetPotatoManager;

internal sealed class PageSearch(string hint, string compactHint)
{
    public string Hint(bool compact) => compact ? compactHint : hint;
    public void SetHint(string full, string compact)
    {
        hint = full;
        compactHint = compact;
        Changed?.Invoke();
    }
    public event Action? Changed;
    public event Action? Edited;
    public string Text
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed?.Invoke();
            Edited?.Invoke();
        }
    } = "";
    public bool Enabled
    {
        get;
        set { field = value; Changed?.Invoke(); }
    } = true;
}

public sealed partial class MainWindow
{
    private readonly Dictionary<Type, string> _queries = [];
    private PageSearch? _scope;
    private bool _syncSearch;
    private InputNonClientPointerSource? _nonClient;
    private double _scale;

    private void ConfigureCaption()
    {
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            _nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            AppWindow.Changed += (_, args) => { if (args.DidPresenterChange) LayoutCaption(); };
            RootGrid.ActualThemeChanged += (_, _) => ThemeCaption();
        }
        RootGrid.Loaded += (_, _) =>
        {
            ThemeCaption();
            LayoutCaption();
            RootGrid.XamlRoot.Changed += (root, _) =>
            {
                if (_scale != root.RasterizationScale) LayoutCaption();
            };
        };
        Caption.SizeChanged += (_, _) => LayoutCaption();
        WindowSearch.SizeChanged += (_, _) => UpdateSearchRegion();
        ContentFrame.Navigated += (_, args) =>
        {
            if (_scope != null) _scope.Changed -= SyncSearch;
            var type = args.Content.GetType();
            _scope = args.Content switch
            {
                ClientPage c => c.Search,
                HistoryPage h => h.Search,
                _ => new PageSearch("搜索管理器功能", "搜索功能")
            };
            if (_scope.Text.Length == 0 && _queries.TryGetValue(type, out var saved)) _scope.Text = saved;
            _scope.Changed += SyncSearch;
            WindowSearch.IsSuggestionListOpen = false;
            WindowSearch.ItemsSource = null;
            SyncSearch();
        };
    }

    private void ThemeCaption()
    {
        if (_nonClient == null) return;
        var bar = AppWindow.TitleBar;
        var dark = RootGrid.ActualTheme == ElementTheme.Dark;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        var tint = dark ? (byte)255 : (byte)0;
        bar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(28, tint, tint, tint);
    }

    private void LayoutCaption()
    {
        if (Caption.XamlRoot == null || Caption.ActualWidth <= 0) return;
        _scale = Caption.XamlRoot.RasterizationScale;
        // Insets and non-client hit testing use physical pixels. XAML layout uses DIPs.
        var bar = AppWindow.TitleBar;
        var inset = _nonClient == null ? 0 : Math.Max(bar.RightInset, bar.LeftInset) / _scale;
        var width = Caption.ActualWidth;
        var available = width - 2 * (inset + 12);
        var compact = available < 120;
        var box = Math.Clamp(compact ? width - inset - 68 : available, 48, 480);
        WindowSearch.Width = box;
        WindowSearch.Margin = compact ? new Thickness(0, 0, Math.Max(0, inset - 44), 0) : new Thickness(0);
        BrandName.Visibility = !compact && width - box >= 316 ? Visibility.Visible : Visibility.Collapsed;
        Brand.Visibility = width > inset + 124 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSearchHint();
        DispatcherQueue.TryEnqueue(UpdateSearchRegion);
    }

    private void UpdateSearchRegion()
    {
        if (_nonClient == null || !WindowSearch.IsLoaded || _scale <= 0) return;
        var p = WindowSearch.TransformToVisual(RootGrid).TransformPoint(new(0, 0));
        var region = new RectInt32((int)(p.X * _scale), (int)(p.Y * _scale),
            (int)Math.Ceiling(WindowSearch.ActualWidth * _scale), (int)Math.Ceiling(WindowSearch.ActualHeight * _scale));
        if (region.Width <= 0 || region.Height <= 0) return;
        // Do not register a second, full-width caption over the interactive search field.
        var width = (int)Math.Round(Caption.ActualWidth * _scale);
        var height = (int)Math.Round(Caption.ActualHeight * _scale);
        var right = region.X + region.Width;
        var drag = new List<RectInt32>();
        if (region.X > 0) drag.Add(new(0, 0, region.X, height));
        var free = width - AppWindow.TitleBar.RightInset - right;
        if (free > 0) drag.Add(new(right, 0, free, height));
        _nonClient.SetRegionRects(NonClientRegionKind.Caption, drag.ToArray());
        _nonClient.SetRegionRects(NonClientRegionKind.Passthrough, [region]);
    }

    private bool NavigationSearch => ContentFrame.Content is not (ClientPage or HistoryPage);

    private void UpdateSearchHint()
    {
        if (_scope == null) return;
        WindowSearch.PlaceholderText = _scope.Hint(WindowSearch.Width < 245);
        AutomationProperties.SetName(WindowSearch, _scope.Hint(false));
    }

    private void SyncSearch()
    {
        if (_scope == null) return;
        _syncSearch = true;
        try
        {
            _queries[ContentFrame.Content.GetType()] = _scope.Text;
            if (WindowSearch.Text != _scope.Text) WindowSearch.Text = _scope.Text;
            WindowSearch.IsEnabled = _scope.Enabled;
            UpdateSearchHint();
        }
        finally { _syncSearch = false; }
    }

    private IEnumerable<NavigationViewItem> Matches(string query)
    {
        var term = query.Trim();
        return NavView.MenuItems.OfType<NavigationViewItem>().Where(x =>
            x.IsEnabled && x.Tag is string tag && (x.Content.ToString()!.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                tag.Contains(term, StringComparison.OrdinalIgnoreCase) || tag == "history" && "创建备份".Contains(term)));
    }

    private void SearchEdited(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_syncSearch || _scope == null || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _scope.Text = sender.Text;
        if (NavigationSearch)
            sender.ItemsSource = Matches(sender.Text).Select(x => x.Content.ToString()).ToArray();
    }

    private void SearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!NavigationSearch || _context.State.Busy) return;
        var text = args.ChosenSuggestion as string ?? args.QueryText.Trim();
        if (text.Length > 0 && Matches(text).FirstOrDefault()?.Tag is string tag) Navigate(tag);
    }

    private void SearchKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || _scope == null) return;
        if (WindowSearch.IsSuggestionListOpen) WindowSearch.IsSuggestionListOpen = false;
        else _scope.Text = "";
        args.Handled = true;
    }

    internal void FocusWindowSearch() => WindowSearch.Focus(FocusState.Programmatic);
    private void FocusSearch(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!WindowSearch.IsEnabled) return;
        FocusWindowSearch();
        args.Handled = true;
    }
}
