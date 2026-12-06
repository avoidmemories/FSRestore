using FSRestore.Models;
using FSRestore.Services;
using System.Runtime.InteropServices;
using System.Diagnostics;
using IoPath = System.IO.Path;
using ShapePath = System.Windows.Shapes.Path;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Image = System.Windows.Controls.Image;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ListBox = System.Windows.Controls.ListBox;

namespace FSRestore;

public partial class MainWindow : Window
{
    private readonly App _app;
    private AppSettings _settings => _app.Settings;
    private WindowGuardianService _guardian => _app.Guardian;
    private bool _ready;
    private bool _dialogOpen;
    private IReadOnlyList<OpenAppInfo> _pickerApps = Array.Empty<OpenAppInfo>();
    private readonly Dictionary<string, string> _displayNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _metadataRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _recoveryPopupCloseTimer;
    private int _pickerRequestId;

    // Which list the picker is filling right now
    private List<string>? _pickerTarget;
    private string? _pickerSelected;
    private string? _pickerSelectedPath;

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        _recoveryPopupCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _recoveryPopupCloseTimer.Tick += (_, _) =>
        {
            _recoveryPopupCloseTimer.Stop();
            if (!RecoveryFlyoutBorder.IsMouseOver && !RecoverySettingsButton.IsMouseOver)
            {
                SetRecoveryFlyoutOpen(false);
            }
        };
        StartupToggle.IsChecked = StartupService.IsEnabled();

        Loaded += (_, _) =>
        {
            ApplyDwmRounding();
            UpdateStatus();
            UpdateRecoveryMethod();
            RenderLists();
            _ready = true;
        };

        Closing += (_, e) =>
        {
            // Closing the window never exits the app — it lives in the tray.
            e.Cancel = true;
            Hide();
            _app.NotifyHidden();
        };
    }

    // Optional DWM call: rounded window corners on Windows 11.
    private void ApplyDwmRounding()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var pref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));

            // Keep the native Windows 11 caption area transparent/dark.  The
            // transient backdrop used here previously could turn this area
            // milky white on some systems.
            var dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int pvAttribute, int cbAttribute);

    private void Apply() => _app.ApplyGuardian();

    private void UpdateStatus()
    {
        // Sync the ToggleButton so its template triggers play the slide/color
        // animations; the FSRestore label color transition runs below.
        GuardianToggle.IsChecked = _settings.Enabled;
        GuardianStateLabel.Text = _settings.Enabled ? "Enabled" : "Disabled";

        var targetColor = ((SolidColorBrush)FindResource(_settings.Enabled ? "Success" : "Danger")).Color;
        var current = GuardianToggle.Foreground as SolidColorBrush;
        if (current is null || current.IsFrozen)
        {
            GuardianToggle.Foreground = new SolidColorBrush(targetColor);
        }
        else
        {
            current.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(targetColor, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
    }

    private void ToggleGuardian()
    {
        if (!_ready)
        {
            return;
        }

        _settings.Enabled = !_settings.Enabled;
        _app.SaveSettingsAsync();
        Apply();
        UpdateStatus();
    }

    private void GuardianToggle_Click(object sender, RoutedEventArgs e) => ToggleGuardian();

    private void StartupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _settings.RunAtStartup = StartupToggle.IsChecked == true;
        StartupService.SetEnabled(_settings.RunAtStartup);
        _app.SaveSettingsAsync();
    }

    private void RecoverySettings_Click(object sender, RoutedEventArgs e)
    {
        SetRecoveryFlyoutOpen(RecoveryFlyoutBorder.Visibility != Visibility.Visible);
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (RecoveryFlyoutBorder.Visibility != Visibility.Visible
            || IsDescendantOf(e.OriginalSource as DependencyObject, RecoveryFlyoutBorder)
            || IsDescendantOf(e.OriginalSource as DependencyObject, RecoverySettingsButton))
        {
            return;
        }

        SetRecoveryFlyoutOpen(false);
    }

    private void SetRecoveryFlyoutOpen(bool isOpen)
    {
        _recoveryPopupCloseTimer.Stop();
        RecoveryFlyoutBorder.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool IsDescendantOf(DependencyObject? element, DependencyObject ancestor)
    {
        while (element is not null)
        {
            if (ReferenceEquals(element, ancestor))
            {
                return true;
            }

            element = element switch
            {
                Visual or System.Windows.Media.Media3D.Visual3D => VisualTreeHelper.GetParent(element),
                _ => LogicalTreeHelper.GetParent(element),
            };
        }

        return false;
    }

    private void RecoveryMethod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string value }
            || !Enum.TryParse<RecoveryMethod>(value, out var method))
        {
            return;
        }

        _settings.RecoveryMethod = method;
        _app.SaveSettingsAsync();
        Apply();
        UpdateRecoveryMethod();
        SetRecoveryFlyoutOpen(false);
    }

    private void RecoveryFlyout_MouseEnter(object sender, MouseEventArgs e) => _recoveryPopupCloseTimer.Stop();

    private void RecoveryFlyout_MouseLeave(object sender, MouseEventArgs e)
    {
        _recoveryPopupCloseTimer.Stop();
        _recoveryPopupCloseTimer.Start();
    }

    private void UpdateRecoveryMethod()
    {
        StableMethodCheck.Visibility = _settings.RecoveryMethod == RecoveryMethod.Stable
            ? Visibility.Visible : Visibility.Collapsed;
        SnapshotMethodCheck.Visibility = _settings.RecoveryMethod == RecoveryMethod.Snapshot
            ? Visibility.Visible : Visibility.Collapsed;
        EventMethodCheck.Visibility = _settings.RecoveryMethod == RecoveryMethod.EventDriven
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- dialog (in-window overlay) ----------

    private void AddGame_Click(object sender, RoutedEventArgs e) => OpenDialog("Add game", _settings.GameProcesses);
    private void AddTarget_Click(object sender, RoutedEventArgs e) => OpenDialog("Add app", _settings.TargetProcesses);

    private void OpenDialog(string title, List<string> target)
    {
        _pickerTarget = target;
        _pickerSelected = null;
        _pickerSelectedPath = null;
        _pickerApps = Array.Empty<OpenAppInfo>();
        _pickerRequestId++;
        DialogTitle.Text = title;
        SearchBox.Clear();
        ShowDialog();
        SearchBox.Focus();
        // Open the overlay first. Enumerating windows and extracting their
        // icons can be relatively expensive, and must not block its opening.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshPickerApps));
    }

    private new void ShowDialog() // hides Window.ShowDialog for the in-window overlay
    {
        _dialogOpen = true;
        ModalHost.Visibility = Visibility.Visible;
        Dialog.Opacity = 0;
        DialogShift.Y = 12;
        ModalHost.Opacity = 0;

        var overlayFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ModalHost.BeginAnimation(OpacityProperty, overlayFade);

        var cardFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Dialog.BeginAnimation(OpacityProperty, cardFade);

        var cardSlide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        DialogShift.BeginAnimation(TranslateTransform.YProperty, cardSlide);
    }

    private void CloseDialog(object sender, RoutedEventArgs e) => HideDialog();

    private void ConfirmDialog(object sender, RoutedEventArgs e)
    {
        var processName = _pickerSelected;
        var processPath = _pickerSelectedPath;
        HideDialog();
        if (processName is not null)
        {
            AddProcess(processName, processPath);
        }
    }

    private void HideDialog()
    {
        if (!_dialogOpen)
        {
            return;
        }

        _dialogOpen = false;
        _pickerRequestId++;
        // Closing needs to feel immediate; the former fade could queue behind
        // icon work while a process list was still being constructed.
        ModalHost.BeginAnimation(OpacityProperty, null);
        Dialog.BeginAnimation(OpacityProperty, null);
        DialogShift.BeginAnimation(TranslateTransform.YProperty, null);
        ModalHost.Visibility = Visibility.Collapsed;
    }

    private void ModalHost_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == ModalHost)
        {
            HideDialog();
        }
    }

    private void Dialog_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _dialogOpen)
        {
            HideDialog();
            e.Handled = true;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderPickerList();

    private void RefreshPicker_Click(object sender, RoutedEventArgs e) => RefreshPickerApps();

    private void BrowseExecutable_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select an executable",
            Filter = "Applications (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var processName = IoPath.GetFileNameWithoutExtension(dialog.FileName);
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        // A manually selected executable need not be present among running
        // windows. Add it directly instead of filtering the picker for it.
        HideDialog();
        AddProcess(processName, dialog.FileName);
    }

    private void AddProcess(string processName, string? processPath)
    {
        if (_pickerTarget is null || _pickerTarget.Contains(processName, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        _pickerTarget.Add(processName);
        var path = processPath ?? GetCachedProcessPath(processName);
        if (path is not null)
        {
            _settings.KnownProcessPaths[processName] = path;
        }
        _app.SaveSettingsAsync();
        RenderLists();
        Apply();
        QueueProcessMetadata(processName, path);
    }

    private async void RefreshPickerApps()
    {
        if (!_dialogOpen)
        {
            return;
        }

        var requestId = ++_pickerRequestId;
        IReadOnlyList<OpenAppInfo> apps;
        try
        {
            apps = await Task.Run(_guardian.ListOpenApps);
        }
        catch
        {
            return;
        }

        if (!_dialogOpen || requestId != _pickerRequestId)
        {
            return;
        }

        _pickerApps = apps
            .Select(app => app with { ProcessPath = GetCachedProcessPath(app.ProcessName) })
            .ToArray();
        RenderPickerList();
    }

    private void RenderPickerList()
    {
        PickerList.Items.Clear();
        var filter = SearchBox.Text?.Trim() ?? string.Empty;

        foreach (var app in _pickerApps.Where(a => string.IsNullOrEmpty(filter) || MatchesSearch(a, filter)))
        {
            var item = new ListBoxItem
            {
                Content = MakePickerRow(app),
                Tag = app.ProcessName,
                IsSelected = app.ProcessName.Equals(_pickerSelected, StringComparison.OrdinalIgnoreCase),
            };
            item.MouseDoubleClick += (_, _) =>
            {
                _pickerSelected = app.ProcessName;
                _pickerSelectedPath = app.ProcessPath;
                ConfirmDialog(null!, null!);
            };
            item.PreviewMouseLeftButtonDown += (_, _) =>
            {
                PickerList.SelectedItem = item;
                _pickerSelected = app.ProcessName;
                _pickerSelectedPath = app.ProcessPath;
                SelectionHint.Text = $"Selected: {app.ProcessName}.exe";
            };
            PickerList.Items.Add(item);
        }

        if (_pickerSelected is null)
        {
            SelectionHint.Text = string.Empty;
        }

        if (PickerList.Items.Count == 0)
        {
            PickerList.Items.Add(new ListBoxItem
            {
                Content = new TextBlock
                {
                    Text = string.IsNullOrEmpty(filter) ? "No windows detected" : "Nothing found",
                    Foreground = (Brush)FindResource("TextSecondary"),
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 16, 0, 16)
                },
                IsEnabled = false
            });
        }
    }

    // Well-known process names mapped to game titles, so searching by the
    // game's store name finds them too (e.g. "pubg" finds TslGame).
    private static readonly Dictionary<string, string> KnownGameTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TslGame"] = "PUBG: BATTLEGROUNDS",
        ["cs2"] = "Counter-Strike 2",
        ["csgo"] = "Counter-Strike",
        ["GTA5"] = "Grand Theft Auto V",
        ["r5apex"] = "Apex Legends",
        ["FortniteClient-Win64-Shipping"] = "Fortnite",
        ["VALORANT-Win64-Shipping"] = "VALORANT",
        ["Overwatch"] = "Overwatch",
        ["javaw"] = "Minecraft",
        ["RocketLeague"] = "Rocket League",
        ["RainbowSix"] = "Rainbow Six Siege",
        ["dota2"] = "Dota 2",
        ["RustClient"] = "Rust",
        ["EscapeFromTarkov"] = "Escape from Tarkov",
        ["Warface"] = "Warface",
        ["DeadByDaylight-Win64-Shipping"] = "Dead by Daylight",
        ["ApexLegends"] = "Apex Legends",
        ["AyuGram"] = "Ayugram Desktop",
        ["Telegram"] = "Telegram",
        ["Discord"] = "Discord",
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
        ["steam"] = "Steam",
        ["Code"] = "Visual Studio Code",
        ["devenv"] = "Visual Studio",
        ["explorer"] = "Проводник (Explorer)",
    };

    private static bool MatchesSearch(OpenAppInfo app, string filter)
    {
        if (app.ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || app.FriendlyName.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (KnownGameTitles.TryGetValue(app.ProcessName, out var title)
            && title.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (app.ProcessPath is not null
            && IoPath.GetFileNameWithoutExtension(app.ProcessPath).Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private UIElement MakePickerRow(OpenAppInfo app)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new Image
        {
            Width = 16,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetIconAsync(icon, app.ProcessPath);
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var name = new TextBlock
        {
            Text = app.FriendlyName,
            Foreground = (Brush)FindResource("TextPrimary"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(name, 2);
        grid.Children.Add(name);

        return grid;
    }

    // ---------- lists ----------

    private void RenderLists()
    {
        RenderList(GamesList, GamesEmpty, _settings.GameProcesses);
        RenderList(AppsList, AppsEmpty, _settings.TargetProcesses);
    }

    private void RenderList(ListBox list, StackPanel emptyLabel, List<string> selected)
    {
        list.Items.Clear();
        emptyLabel.Visibility = selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Keep the user's insertion order: older entries at the top, new
        // entries at the bottom. Settings persist this list order.
        foreach (var name in selected)
        {
            // MakeRow returns a fully-formed ListBoxItem (with hover handlers).
            list.Items.Add(MakeRow(name, selected));
        }
    }

    private ListBoxItem MakeRow(string name, List<string> selected)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });

        var processPath = GetCachedProcessPath(name);
        var icon = new Image
        {
            Width = 20,
            Height = 20,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetIconAsync(icon, processPath);
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var label = new TextBlock
        {
            Text = GetDisplayNameFor(name),
            Foreground = (Brush)FindResource("TextPrimary"),
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);

        var remove = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Opacity = 0,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new ShapePath
            {
                Data = (StreamGeometry)FindResource("IconClose"),
                Style = (Style)FindResource("IconGlyph"),
                Width = 12,
                Height = 12
            }
        };
        var captured = name;
        remove.Click += (_, _) =>
        {
            selected.RemoveAll(x => x.Equals(captured, StringComparison.OrdinalIgnoreCase));
            _app.SaveSettingsAsync();
            RenderLists();
            Apply();
        };
        Grid.SetColumn(remove, 3);
        grid.Children.Add(remove);

        // Fade in on item hover, fade out on leave — hover handlers live on the
        // ListBoxItem itself so they fire reliably regardless of which child
        // element the pointer is over.
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        var item = new ListBoxItem { Content = grid };
        item.MouseEnter += (_, _) =>
        {
            remove.BeginAnimation(OpacityProperty, fadeIn);
            remove.IsHitTestVisible = true;
        };
        item.MouseLeave += (_, _) =>
        {
            remove.BeginAnimation(OpacityProperty, fadeOut);
            remove.IsHitTestVisible = false;
        };

        // An older entry can lack a cached path (or the executable can have
        // moved). Resolve it in the background so every visible app has a
        // chance to receive its real icon.
        QueueProcessMetadata(name, processPath);

        return item;
    }

    private string? GetCachedProcessPath(string processName) =>
        _settings.KnownProcessPaths.TryGetValue(processName, out var cached) ? cached : null;

    private async void SetIconAsync(Image target, string? processPath)
    {
        try
        {
            var source = await IconHelper.GetIconAsync(processPath);
            if (source is not null)
            {
                target.Source = source;
            }
        }
        catch
        {
        }
    }

    private void QueueProcessMetadata(string processName, string? knownPath)
    {
        if (!_metadataRequests.Add(processName))
        {
            return;
        }

        _ = ResolveProcessMetadataAsync(processName, knownPath);
    }

    private async Task ResolveProcessMetadataAsync(string processName, string? knownPath)
    {
        var metadata = await Task.Run(() => ReadProcessMetadata(processName, knownPath));
        var saveNeeded = false;
        var renderNeeded = false;

        if (metadata.Path is not null
            && (!_settings.KnownProcessPaths.TryGetValue(processName, out var cachedPath)
                || !cachedPath.Equals(metadata.Path, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.KnownProcessPaths[processName] = metadata.Path;
            saveNeeded = true;
        }

        if (!string.IsNullOrWhiteSpace(metadata.DisplayName)
            && (!_displayNames.TryGetValue(processName, out var currentName)
                || !currentName.Equals(metadata.DisplayName, StringComparison.Ordinal)))
        {
            _displayNames[processName] = metadata.DisplayName;
            renderNeeded = true;
        }

        if (saveNeeded)
        {
            _app.SaveSettingsAsync();
        }

        if (renderNeeded || saveNeeded)
        {
            RenderLists();
        }
    }

    private static ProcessMetadata ReadProcessMetadata(string processName, string? knownPath)
    {
        var path = knownPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(processName))
                {
                    using (process)
                    {
                        path = process.MainModule?.FileName;
                    }
                    break;
                }
            }
            catch
            {
            }
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return new ProcessMetadata(null, null);
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var displayName = !string.IsNullOrWhiteSpace(info.FileDescription)
                ? info.FileDescription
                : info.ProductName;
            return new ProcessMetadata(path, displayName);
        }
        catch
        {
            return new ProcessMetadata(path, null);
        }
    }

    // Shows a known game title first, then a lazily resolved EXE title.
    private string GetDisplayNameFor(string processName) =>
        KnownGameTitles.TryGetValue(processName, out var known) ? known :
        _displayNames.TryGetValue(processName, out var displayName) ? displayName : processName;

    private sealed record ProcessMetadata(string? Path, string? DisplayName);
}
