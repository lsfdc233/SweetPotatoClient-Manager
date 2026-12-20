using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class GameSettingsPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private readonly List<ConfigEntry> _entries = [];
    private readonly List<FieldBinding> _bindings = [];
    private ListView? _list;
    private TextBox? _search;
    private StackPanel? _fields;
    private TextBlock? _fileTitle;
    private TextBlock? _fileState;
    private InfoBar? _notice;
    private InfoBar? _runNotice;
    private Button? _save;
    private Button? _reload;
    private ConfigEntry? _selected;
    private string[] _lines = [];
    private string _originalText = "";
    private string _newline = "\n";
    private string _hash = "";
    private string _kind = "";
    private bool _loading;
    private bool _editorBuilt;

    private sealed record ConfigEntry(string Title, string Path, string Kind)
    {
        public override string ToString() => Title;
    }
    private sealed class FieldBinding
    {
        public int Line { get; init; }
        public string Key { get; init; } = "";
        public string RawKey { get; init; } = "";
        public string Original { get; init; } = "";
        public Control Control { get; init; } = null!;
        public string Lead { get; init; } = "";
        public string Sep { get; init; } = "";
        public string Tail { get; init; } = "";
        public bool IsNumeric { get; init; }
        public bool IsInteger { get; init; }
        public char Quote { get; init; }
    }

    public GameSettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            StartFrame.Navigate(typeof(LaunchPage));
            OptionsFrame.Navigate(typeof(GameOptionsPage));
            if (!_editorBuilt) { BuildEditor(); _editorBuilt = true; }
            LoadEntries();
            _context.GameChanged += GameChanged;
        };
        Unloaded += (_, _) =>
        {
            _context.GameChanged -= GameChanged;
            if (StartFrame.Content is LaunchPage) StartFrame.BackStack.Clear();
        };
    }

    private void PivotChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_editorBuilt && SettingsPivot.SelectedIndex == 2 && _selected == null) LoadEntries();
    }

    private void GameChanged()
    {
        if (ConfigHost.XamlRoot == null) return;
        if (_selected != null && _kind is "options" or "toml") UpdateEditorEnabled();
    }

    private string GameDir => MinecraftLauncher.GetClientVersion(_context.State.ClientPath)?.Directory ?? "";

    private void BuildEditor()
    {
        var grid = new Grid { ColumnSpacing = 24, VerticalAlignment = VerticalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(236) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new Grid { RowSpacing = 8, VerticalAlignment = VerticalAlignment.Stretch };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _search = new TextBox { PlaceholderText = "搜索 Mod、配置名或原始键" };
        _search.TextChanged += (_, _) => FilterEntries();
        left.Children.Add(_search);
        _list = new ListView { SelectionMode = ListViewSelectionMode.Single, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is ConfigEntry entry) SelectEntry(entry);
            else if (!_loading) { _selected = null; _bindings.Clear(); }
        };
        Grid.SetRow(_list, 1);
        left.Children.Add(_list);
        grid.Children.Add(left);

        var right = new Grid { RowSpacing = 8, VerticalAlignment = VerticalAlignment.Stretch };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _fileTitle = new TextBlock { Text = "选择一个配置文件", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        head.Children.Add(_fileTitle);
        _reload = new Button { Content = "重新读取" };
        _reload.Click += (_, _) => { if (_selected != null) LoadSelected(_selected); };
        Grid.SetColumn(_reload, 1);
        head.Children.Add(_reload);
        right.Children.Add(head);
        _fileState = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };
        Grid.SetRow(_fileState, 1);
        right.Children.Add(_fileState);
        var bars = new StackPanel { Spacing = 6 };
        _runNotice = new InfoBar { IsOpen = false, IsClosable = false, Severity = InfoBarSeverity.Informational };
        _notice = new InfoBar { IsOpen = false, IsClosable = true };
        bars.Children.Add(_runNotice);
        bars.Children.Add(_notice);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _save = new Button { Content = "保存配置", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        _save.Click += async (_, _) => await SaveSelectedAsync();
        buttons.Children.Add(_save);
        bars.Children.Add(buttons);
        Grid.SetRow(bars, 2);
        right.Children.Add(bars);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _fields = new StackPanel { Spacing = 8, Padding = new Thickness(0, 4, 8, 16) };
        scroll.Content = _fields;
        Grid.SetRow(scroll, 3);
        right.Children.Add(scroll);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        ConfigHost.Children.Add(grid);
    }

    private void LoadEntries()
    {
        if (_list == null) return;
        _entries.Clear();
        var dir = GameDir;
        if (string.IsNullOrWhiteSpace(dir)) { _entries.Add(new ConfigEntry("未找到游戏目录", "", "missing")); }
        else
        {
            var options = Path.Combine(dir, "options.txt");
            if (File.Exists(options)) _entries.Add(new ConfigEntry("Minecraft · options.txt", options, "options"));
            var config = Path.Combine(dir, "config");
            if (Directory.Exists(config))
            {
                foreach (var file in Directory.EnumerateFiles(config, "*", SearchOption.TopDirectoryOnly)
                             .Where(f => new[] { ".toml", ".json", ".cfg", ".conf", ".properties", ".txt" }.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                             .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Take(200))
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    var kind = ext == ".json" ? "json" : "toml";
                    _entries.Add(new ConfigEntry(Path.GetFileName(file), file, kind));
                }
            }
        }
        FilterEntries();
        if (_entries.Count > 0) _list.SelectedIndex = 0;
        else { _fileTitle!.Text = "没有可编辑的配置文件"; _fields!.Children.Clear(); }
    }

    private void FilterEntries()
    {
        if (_list == null) return;
        var query = _search?.Text.Trim() ?? "";
        IEnumerable<ConfigEntry> filtered = _entries;
        if (query.Length > 0)
        {
            filtered = _entries.Where(entry =>
            {
                if (entry.Path.Length == 0) return entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
                try
                {
                    var info = new FileInfo(entry.Path);
                    if (info.Length > 512 * 1024) return false;
                    return File.ReadAllText(entry.Path).Contains(query, StringComparison.OrdinalIgnoreCase);
                }
                catch { return false; }
            });
        }
        _loading = true;
        try { _list.ItemsSource = filtered.ToList(); }
        finally { _loading = false; }
    }

    private void SelectEntry(ConfigEntry entry)
    {
        _selected = entry;
        LoadSelected(entry);
    }

    private void LoadSelected(ConfigEntry entry)
    {
        if (_fields == null || _fileTitle == null) return;
        _bindings.Clear();
        _fields.Children.Clear();
        _notice!.IsOpen = false;
        _save!.Visibility = Visibility.Visible;
        if (entry.Path.Length == 0)
        {
            _fileTitle.Text = entry.Title;
            _fileState!.Text = "";
            _save.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            _originalText = File.ReadAllText(entry.Path, Encoding.UTF8);
            _newline = _originalText.Contains("\r\n") ? "\r\n" : "\n";
            _lines = _originalText.Replace("\r\n", "\n").Split('\n');
            _hash = Hash(_originalText);
            _kind = entry.Kind;
            _fileTitle.Text = entry.Title;
            _fileState!.Text = entry.Path;
            if (_kind == "json")
            {
                _fileState.Text = entry.Path + " · JSON 仅只读预览";
                _save!.Visibility = Visibility.Collapsed;
                _fields.Children.Add(new TextBox { Text = _originalText, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono"), FontSize = 12, MinHeight = 360 });
                UpdateEditorEnabled();
                return;
            }
            ParseFields();
            if (_bindings.Count == 0)
            {
                _notice.Severity = InfoBarSeverity.Warning;
                _notice.Message = "该文件没有可安全往返写入的键，提供只读预览。";
                _notice.IsOpen = true;
                _save.Visibility = Visibility.Collapsed;
                _fields.Children.Add(new TextBox { Text = _originalText, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono"), FontSize = 12, MinHeight = 360 });
            }
            UpdateEditorEnabled();
        }
        catch (Exception ex)
        {
            _fileState!.Text = "读取失败：" + ex.Message;
            _save!.Visibility = Visibility.Collapsed;
        }
    }

    private void ParseFields()
    {
        if (_fields == null) return;
        var section = "";
        var options = _kind == "options";
        for (int i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i];
            if (options)
            {
                var m = Regex.Match(line, @"^(?<key>[^:#]+):(?<value>.*)$");
                if (!m.Success) continue;
                AddField(i, m.Groups["key"].Value, m.Groups["value"].Value, "", "", "", options: true);
                continue;
            }
            var sec = Regex.Match(line, @"^\s*\[([^\]]+)\]\s*(?:#.*)?$");
            if (sec.Success) { section = sec.Groups[1].Value.Trim(); continue; }
            var t = Regex.Match(line, @"^(?<lead>\s*)(?<key>[A-Za-z0-9_.-]+)(?<sep>\s*=\s*)(?<value>.*?)(?<tail>\s*(?:#.*)?)$");
            if (!t.Success) continue;
            var key = string.IsNullOrEmpty(section) ? t.Groups["key"].Value : section + "." + t.Groups["key"].Value;
            AddField(i, key, t.Groups["value"].Value, t.Groups["lead"].Value, t.Groups["sep"].Value, t.Groups["tail"].Value, options: false, rawKey: t.Groups["key"].Value);
        }
    }

    private void AddField(int line, string key, string rawValue, string lead, string sep, string tail, bool options, string? rawKey = null)
    {
        var value = rawValue.Trim();
        var quote = value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0] ? value[0] : '\0';
        var inner = quote != '\0' ? value[1..^1] : value;
        Control control;
        bool numeric = false, integer = false;
        if (quote == '\0' && (inner.Equals("true", StringComparison.OrdinalIgnoreCase) || inner.Equals("false", StringComparison.OrdinalIgnoreCase)))
            control = new ToggleSwitch { IsOn = inner.Equals("true", StringComparison.OrdinalIgnoreCase), OnContent = "开", OffContent = "关", MinWidth = 0 };
        else if (quote == '\0' && double.TryParse(inner, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num))
        {
            numeric = true;
            integer = int.TryParse(inner, out _);
            control = new NumberBox { Value = num, SmallChange = integer ? 1 : 0.1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch };
        }
        else control = new TextBox { Text = inner, HorizontalAlignment = HorizontalAlignment.Stretch };
        var binding = new FieldBinding { Line = line, Key = key, RawKey = rawKey ?? key, Original = rawValue, Control = control, Lead = lead, Sep = sep, Tail = tail, IsNumeric = numeric, IsInteger = integer, Quote = quote };
        _bindings.Add(binding);
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var label = new TextBlock { Text = key, VerticalAlignment = VerticalAlignment.Center, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(label, key);
        row.Children.Add(label);
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        _fields!.Children.Add(row);
    }

    private string FieldValue(FieldBinding b)
    {
        string value;
        if (b.Control is ToggleSwitch toggle) value = toggle.IsOn ? "true" : "false";
        else if (b.Control is NumberBox box) value = double.IsNaN(box.Value) ? "0" : b.IsInteger ? ((long)Math.Round(box.Value)).ToString(System.Globalization.CultureInfo.InvariantCulture) : box.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else value = ((TextBox)b.Control).Text;
        if (b.Quote == '"') return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        if (b.Quote == '\'') return "'" + value.Replace("'", "''") + "'";
        return value;
    }

    private async Task SaveSelectedAsync()
    {
        if (_selected == null || _fields == null) return;
        if (_context.StartingGame || _context.IsGameRunning)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中，配置只读；退出后再修改。");
            return;
        }
        try
        {
            var current = File.ReadAllText(_selected.Path, Encoding.UTF8);
            if (Hash(current) != _hash)
            {
                ShowNotice(InfoBarSeverity.Warning, "文件已被外部修改，已停止覆盖。请点击「重新读取」后再编辑。");
                return;
            }
            var copy = (string[])_lines.Clone();
            foreach (var b in _bindings)
            {
                var value = FieldValue(b);
                copy[b.Line] = _kind == "options" ? b.Key + ":" + value : b.Lead + b.RawKey + b.Sep + value + b.Tail;
            }
            var text = string.Join(_newline, copy);
            var backupDir = Path.Combine(AppEnvironment.DataRoot, "options-backup", "config-editor");
            Directory.CreateDirectory(backupDir);
            var backup = Path.Combine(backupDir, Path.GetFileName(_selected.Path) + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bak");
            File.Copy(_selected.Path, backup, true);
            var temp = _selected.Path + ".spcm.tmp";
            await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false));
            var verify = await File.ReadAllTextAsync(temp, Encoding.UTF8);
            if (verify.Replace("\r\n", "\n") != text.Replace("\r\n", "\n")) throw new IOException("写入后校验不一致");
            File.Move(temp, _selected.Path, true);
            _originalText = text;
            _lines = text.Replace("\r\n", "\n").Split('\n');
            _hash = Hash(text);
            _bindings.Clear();
            _fields.Children.Clear();
            ParseFields();
            UpdateEditorEnabled();
            ShowNotice(InfoBarSeverity.Success, "已保存并重新校验；将在下次启动游戏时生效。备份：" + backup);
        }
        catch (Exception ex)
        {
            try { File.Delete(_selected.Path + ".spcm.tmp"); } catch { }
            ShowNotice(InfoBarSeverity.Error, "保存失败，原文件保持不变：" + ex.Message);
        }
    }

    private void UpdateEditorEnabled()
    {
        var locked = _context.StartingGame || _context.IsGameRunning;
        foreach (var binding in _bindings) binding.Control.IsEnabled = !locked;
        if (_save != null) _save.IsEnabled = !locked && _bindings.Count > 0;
        if (_runNotice != null)
        {
            _runNotice.IsOpen = locked;
            _runNotice.Message = "游戏运行中：身份、Java、内存、窗口和 Mod 配置只读；可在「启动设置」查看，退出游戏后再修改。";
        }
    }

    private void ShowNotice(InfoBarSeverity severity, string message)
    {
        if (_notice == null) return;
        _notice.Severity = severity;
        _notice.Message = message;
        _notice.IsOpen = true;
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
