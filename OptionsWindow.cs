using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TaskbarExtension;

/// <summary>What the options card asks the strip to do; everything else it changes in the settings directly.</summary>
internal sealed record OptionsActions(
    Action<string, bool> SetWidgetEnabled,
    Action EditWeatherLocation,
    Action UnitsChanged,
    Action LayoutChanged,
    Func<IReadOnlyList<(PinItem Item, string Name)>> Pins,
    Action PinsChanged,
    Action AppearanceChanged,
    Action<PinItem, string?, int> MovePin);

/// <summary>
/// All the settings in one place: a glass card in the style of the weather flyout, with a tab per area. It opens in
/// the middle of the screen the first time and where it was left after that; it can be dragged by its title and
/// closes on Esc, its close button, or a click elsewhere.
/// </summary>
internal sealed class OptionsWindow : Window
{
    private const double CardWidth = 420;
    private const double MaxBodyHeight = 520;
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly string[] Tabs = ["Pinned icons", "Key bars", "Widgets", "Appearance", "General"];

    private readonly AppSettings _settings;
    private readonly Theme _theme;
    private readonly OptionsActions _actions;
    private readonly POINT _origin;
    private readonly Border _host = new() { RenderTransform = new TranslateTransform() };
    private readonly IntPtr _hwnd;
    private int _tab;
    private double _scroll;
    private ScrollViewer? _body;
    // The Appearance tab's font search and list scroll, kept across redraws.
    private string _fontFilter = "";
    private double _fontScroll;
    private ItemsControl? _fontList;
    private bool _closing;

    // Dragging an icon on the Key bars tab: each bar's strip, the icon being dragged and its tile, where the drag
    // started, the ghost and insertion marker drawn over the card, and where it would land.
    private readonly List<(Border Zone, WrapPanel Tiles, string? Group)> _strips = new();
    private Canvas? _overlay;
    private PinItem? _dragItem;
    private Border? _dragTile;
    private Point _dragFrom;
    private bool _dragActive;
    private Image? _ghost;
    private Rectangle? _marker;
    private (string? Group, int Index)? _dropAt;

    public OptionsWindow(AppSettings settings, Theme theme, OptionsActions actions, POINT origin)
    {
        _settings = settings;
        _theme = theme;
        _actions = actions;
        _origin = origin;

        Title = "Taskbar Extension options";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        Content = _host;
        TextOptions.SetTextFormattingMode(_host, TextFormattingMode.Ideal);

        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        Glass.Prepare(_hwnd);
        Glass.Apply(_hwnd, _host, theme);
        NativeMenu.ApplyTheme(_hwnd, theme.Light);

        // Like a flyout: it goes away when you're done with it.
        Deactivated += (_, _) => CloseOnce();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                CloseOnce();
        };
        Closing += (_, _) =>
        {
            _closing = true;
            // Reopen where it was left.
            if (Native.GetWindowRect(_hwnd, out var rect))
            {
                _settings.OptionsLeft = rect.Left;
                _settings.OptionsTop = rect.Top;
                _settings.Save();
            }
        };
        Rebuild();
    }

    public void Open()
    {
        Place();
        Show();
        Activate();
        var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        _host.RenderTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        _host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
    }

    private void CloseOnce()
    {
        if (!_closing)
            Close();
    }

    /// <summary>Where it was last left if that's still on a screen; otherwise the middle of the screen it was opened on.</summary>
    private void Place()
    {
        double scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        _host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        int width = (int)Math.Ceiling(_host.DesiredSize.Width * scale);
        int height = (int)Math.Ceiling(_host.DesiredSize.Height * scale);
        int x, y;
        RECT work;
        IntPtr saved = _settings.OptionsLeft is int left && _settings.OptionsTop is int top
            ? Native.MonitorFromPoint(new POINT { X = left + width / 2, Y = top + 20 }, Native.MONITOR_DEFAULTTONULL)
            : IntPtr.Zero;
        if (saved != IntPtr.Zero)
        {
            work = WorkArea(saved);
            (x, y) = (_settings.OptionsLeft!.Value, _settings.OptionsTop!.Value);
        }
        else
        {
            work = WorkArea(Native.MonitorFromPoint(_origin, Native.MONITOR_DEFAULTTONEAREST));
            x = work.Left + (work.Width - width) / 2;
            y = work.Top + (work.Height - height) / 2;
        }
        (x, y) = Inside(x, y, width, height, work);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, width, height, Native.SWP_NOACTIVATE);
    }

    /// <summary>A tab can make the card taller: keep it inside the screen's work area.</summary>
    private void KeepOnScreen()
    {
        if (!Native.GetWindowRect(_hwnd, out var rect))
            return;
        var (x, y) = Inside(rect.Left, rect.Top, rect.Width, rect.Height, WorkArea(Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST)));
        if (x != rect.Left || y != rect.Top)
            Native.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    private static RECT WorkArea(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        Native.GetMonitorInfo(monitor, ref info);
        return info.rcWork;
    }

    private static (int X, int Y) Inside(int x, int y, int width, int height, RECT work) =>
        (Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width)), Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - height)));

    /// <summary>Applies a change, saves, lets the strip catch up, and redraws the card to match.</summary>
    private void Change(Action apply)
    {
        apply();
        _settings.Save();
        _actions.LayoutChanged();
        Rebuild();
    }

    private void Rebuild()
    {
        if (_body != null)
            _scroll = _body.VerticalOffset;
        if (_fontList != null && FindScroller(_fontList) is { } fontScroller)
            _fontScroll = fontScroller.VerticalOffset;
        _fontList = null;
        TextElement.SetFontFamily(_host, AppFont.Family);
        var root = new StackPanel { Width = CardWidth, Margin = new Thickness(20, 12, 20, 16) };

        var header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(0, 0, -8, 0) };
        var close = IconButton("", CloseOnce);
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(Text("Options", 18, _theme.TextPrimary));
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed || close.IsMouseOver)
                return;
            DragMove();
        };
        root.Children.Add(header);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-8, 6, 0, 0) };
        for (int i = 0; i < Tabs.Length; i++)
        {
            int tab = i;
            tabs.Children.Add(TabButton(Tabs[i], i == _tab, () =>
            {
                _tab = tab;
                _scroll = _fontScroll = 0;
                _body = null;
                Rebuild();
            }));
        }
        root.Children.Add(tabs);
        root.Children.Add(new Border { Height = 1, Background = _theme.Divider, Margin = new Thickness(0, 8, 0, 4) });

        var page = new StackPanel();
        switch (_tab)
        {
            case 0: PinsPage(page); break;
            case 1: KeyBarsPage(page); break;
            case 2: WidgetsPage(page); break;
            case 3: AppearancePage(page); break;
            default: GeneralPage(page); break;
        }
        // Long pages (lots of pins) scroll with the wheel rather than growing past the screen.
        var body = _body = new ScrollViewer
        {
            Content = page,
            MaxHeight = MaxBodyHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        double restore = _scroll;
        body.Loaded += (_, _) => body.ScrollToVerticalOffset(restore);
        root.Children.Add(body);

        // The drag ghost and insertion marker are drawn over everything.
        var layers = new Grid();
        layers.Children.Add(root);
        layers.Children.Add(_overlay = new Canvas { IsHitTestVisible = false });
        _host.Child = layers;
        if (IsVisible)
            Dispatcher.BeginInvoke(KeepOnScreen, DispatcherPriority.ContextIdle);
    }

    // ───────────────────────────── Pages ─────────────────────────────

    /// <summary>How the pins' anchor is called in labels.</summary>
    private string AnchorName => _settings.PinPlacement switch
    {
        PinPlacement.BesideTray => "the \"Show hidden icons\" button",
        PinPlacement.TaskbarLeft => "their spot",
        _ => "Start",
    };

    private void PinsPage(Panel page)
    {
        var placement = _settings.PinPlacement;
        Caption(page, "Position");
        Choice(page, "Left of Start", placement == PinPlacement.BesideStart, () => Change(() => _settings.PinPlacement = PinPlacement.BesideStart));
        Choice(page, "Left of \"Show hidden icons\"", placement == PinPlacement.BesideTray, () => Change(() => _settings.PinPlacement = PinPlacement.BesideTray));
        Choice(page, "Left side of the taskbar", placement == PinPlacement.TaskbarLeft, () => Change(() => _settings.PinPlacement = PinPlacement.TaskbarLeft));

        Caption(page, "Show them");
        ToggleRow(page, $"Grow out when hovering {AnchorName}", _settings.RevealOnHover, on => Change(() => _settings.RevealOnHover = on));
        if (placement != PinPlacement.TaskbarLeft)
        {
            CheckRow(page, $"Only when moving from {AnchorName} onto them", _settings.RevealOnlyFromAnchor, _settings.RevealOnHover,
                on => Change(() => _settings.RevealOnlyFromAnchor = on));
        }
        ToggleRow(page, "Grow out while a key is held", _settings.RevealOnKey, on => Change(() => _settings.RevealOnKey = on));
        KeyRow(page, _settings.RevealKey, _settings.RevealOnKey);
        Hint(page, _settings.RevealOnHover || _settings.RevealOnKey
            ? "Either one grows them out. A key counts when it's held on its own."
            : "With both off, they're always shown.");

        Hint(page, "Each monitor's taskbar can show them somewhere else, or not at all: see Monitors on the General tab.");
    }

    private static string PlaceName(PinPlacement placement) => placement switch
    {
        PinPlacement.BesideTray => "Left of \"Show hidden icons\"",
        PinPlacement.TaskbarLeft => "Left side of the taskbar",
        _ => "Left of Start",
    };

    private static string PlaceName(WeatherPlacement placement) => placement switch
    {
        WeatherPlacement.TaskbarLeft => "Left end of the taskbar",
        WeatherPlacement.BesideTray => "Left of \"Show hidden icons\"",
        _ => "Next to pinned icons",
    };

    /// <summary>What each monitor's taskbar shows, and where if not where the Pinned icons and Widgets tabs say.</summary>
    private void MonitorsSection(Panel page)
    {
        foreach (var monitor in Native.Monitors().OrderBy(m => !m.Primary).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            var config = _settings.MonitorConfig(monitor.Name, monitor.Primary);
            void Edit(Action<MonitorSettings> apply) => Change(() => apply(_settings.EditMonitor(monitor.Name, monitor.Primary)));

            Caption(page, $"Monitor {monitor.Number}{(monitor.Primary ? " (main)" : "")}  ·  {monitor.Bounds.Width} × {monitor.Bounds.Height}");
            ToggleRow(page, "Show pinned icons", config.Pins, on => Edit(m => m.Pins = on));
            ToggleRow(page, "Show widgets", config.Widgets, on => Edit(m => m.Widgets = on));

            var row = new WrapPanel { Margin = new Thickness(8, 2, 0, 2) };
            var icons = InlineLabel("Icons");
            var iconsAt = Dropdown(config.PinPlacement is { } pins ? PlaceName(pins) : "As usual", menu =>
            {
                menu.Add($"As usual ({PlaceName(_settings.PinPlacement)})", () => Edit(m => m.PinPlacement = null), isChecked: config.PinPlacement == null);
                foreach (var placement in Enum.GetValues<PinPlacement>())
                    menu.Add(PlaceName(placement), () => Edit(m => m.PinPlacement = placement), isChecked: config.PinPlacement == placement);
            });
            iconsAt.Margin = new Thickness(0, 2, 14, 2);
            icons.Opacity = iconsAt.Opacity = config.Pins ? 1 : 0.45;
            iconsAt.IsEnabled = config.Pins;
            var weather = InlineLabel("Weather");
            var weatherAt = Dropdown(config.WeatherPlacement is { } spot ? PlaceName(spot) : "As usual", menu =>
            {
                menu.Add($"As usual ({PlaceName(_settings.WeatherPlacement)})", () => Edit(m => m.WeatherPlacement = null), isChecked: config.WeatherPlacement == null);
                foreach (var placement in Enum.GetValues<WeatherPlacement>())
                    menu.Add(PlaceName(placement), () => Edit(m => m.WeatherPlacement = placement), isChecked: config.WeatherPlacement == placement);
            });
            weatherAt.Margin = new Thickness(0, 2, 0, 2);
            weather.Opacity = weatherAt.Opacity = config.Widgets ? 1 : 0.45;
            weatherAt.IsEnabled = config.Widgets;
            row.Children.Add(icons);
            row.Children.Add(iconsAt);
            row.Children.Add(weather);
            row.Children.Add(weatherAt);
            page.Children.Add(row);
        }
        Hint(page, "\"As usual\" follows the position chosen on the Pinned icons and Widgets tabs.");
    }

    private void KeyBarsPage(Panel page)
    {
        _strips.Clear();
        Hint(page, "Hold a bar's key and it grows out in place of the main bar. Drag icons to put them in order, " +
            "or onto another bar to move them there.", top: 4);

        var pins = _actions.Pins();
        var bars = _settings.PinGroups.Select(g => g.Id).ToHashSet();
        string? BarOf(PinItem item) => item.Group is { } id && bars.Contains(id) ? id : null;

        Caption(page, "Main bar");
        Strip(page, null, pins.Where(p => BarOf(p.Item) == null));

        foreach (var group in _settings.PinGroups)
        {
            var nameRow = new DockPanel { Margin = new Thickness(8, 16, 0, 0) };
            var remove = IconButton("\uE74D", () => Change(() =>
            {
                _settings.PinGroups.Remove(group);
                foreach (var (item, _) in _actions.Pins())
                {
                    if (item.Group == group.Id)
                        item.Group = null;
                }
                _actions.PinsChanged();
            }));
            remove.ToolTip = "Delete this bar (its icons go back to the main bar)";
            DockPanel.SetDock(remove, Dock.Right);
            nameRow.Children.Add(remove);
            nameRow.Children.Add(NameBox(group));
            page.Children.Add(nameRow);
            KeyRow(page, group.Trigger, enabled: true);
            Strip(page, group.Id, pins.Where(p => BarOf(p.Item) == group.Id));
        }

        var add = PillButton("+  Add a bar", () => Change(() =>
            _settings.PinGroups.Add(new PinGroup { Name = $"Bar {_settings.PinGroups.Count + 1}", Trigger = new KeyTrigger { Key = ModifierKey.LeftAlt } })));
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.Margin = new Thickness(8, 14, 0, 0);
        page.Children.Add(add);
    }

    /// <summary>A bar's icons in their order on the taskbar (left to right), as tiles that can be dragged.</summary>
    private void Strip(Panel page, string? group, IEnumerable<(PinItem Item, string Name)> pins)
    {
        var tiles = new WrapPanel();
        foreach (var (item, name) in pins)
            tiles.Children.Add(Tile(item, name));
        var content = new Grid();
        content.Children.Add(tiles);
        if (tiles.Children.Count == 0)
        {
            var empty = Text("Drag icons here", 12, _theme.TextSecondary);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.IsHitTestVisible = false;
            content.Children.Add(empty);
        }
        var zone = new Border
        {
            Child = content,
            MinHeight = 50,
            Padding = new Thickness(4),
            Margin = new Thickness(8, 4, 0, 0),
            CornerRadius = new CornerRadius(6),
            Background = _theme.Divider,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1.5),
        };
        _strips.Add((zone, tiles, group));
        page.Children.Add(zone);
    }

    private Border Tile(PinItem item, string name)
    {
        int px = (int)Math.Round(24 * Native.GetDpiForWindow(_hwnd) / 96.0);
        var icon = new Image { Width = 24, Height = 24, Source = ShellItems.GetIcon(item.Path, px) };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        var tile = new Border
        {
            Width = 40,
            Height = 40,
            Margin = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            Child = icon,
            ToolTip = name,
            Cursor = Cursors.Hand,
        };
        tile.MouseEnter += (_, _) =>
        {
            if (!_dragActive)
                tile.Background = _theme.HoverFill;
        };
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;
        tile.MouseLeftButtonDown += (_, e) =>
        {
            _dragItem = item;
            _dragTile = tile;
            _dragFrom = e.GetPosition(_host);
            tile.CaptureMouse();
            e.Handled = true;
        };
        tile.MouseMove += (_, e) => DragTile(e.GetPosition(_host));
        tile.MouseLeftButtonUp += (_, e) =>
        {
            EndTileDrag(drop: true);
            e.Handled = true;
        };
        tile.LostMouseCapture += (_, _) => EndTileDrag(drop: false);
        return tile;
    }

    /// <summary>
    /// Follows a tile being dragged: a ghost of its icon under the pointer, the strip it's over outlined, and a
    /// marker where it would go (before the first icon whose middle is past the pointer, row by row).
    /// </summary>
    private void DragTile(Point at)
    {
        if (_dragTile is not { IsMouseCaptured: true } dragged || _overlay == null)
            return;
        if (!_dragActive)
        {
            if (Math.Abs(at.X - _dragFrom.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(at.Y - _dragFrom.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            _dragActive = true;
            dragged.Opacity = 0.3;
            dragged.Background = Brushes.Transparent;
            ToolTipService.SetIsEnabled(dragged, false);
            _ghost = new Image { Source = ((Image)dragged.Child).Source, Width = 28, Height = 28, Opacity = 0.9 };
            _marker = new Rectangle { Width = 3, Height = 32, RadiusX = 1.5, RadiusY = 1.5, Fill = _theme.Accent };
            _overlay.Children.Add(_marker);
            _overlay.Children.Add(_ghost);
        }

        var p = Mouse.GetPosition(_overlay);
        Canvas.SetLeft(_ghost!, p.X - 14);
        Canvas.SetTop(_ghost!, p.Y - 14);

        // Near the top or bottom of a long page, scroll it along.
        if (_body != null)
        {
            double y = Mouse.GetPosition(_body).Y;
            if (y < 24)
                _body.ScrollToVerticalOffset(_body.VerticalOffset - 8);
            else if (y > _body.ActualHeight - 24)
                _body.ScrollToVerticalOffset(_body.VerticalOffset + 8);
        }

        _dropAt = null;
        foreach (var (zone, tiles, group) in _strips)
        {
            var z = Mouse.GetPosition(zone);
            bool over = z.X >= 0 && z.Y >= 0 && z.X < zone.ActualWidth && z.Y < zone.ActualHeight;
            zone.BorderBrush = over ? _theme.Accent : Brushes.Transparent;
            if (!over)
                continue;
            var others = tiles.Children.OfType<Border>().Where(t => t != dragged).ToList();
            var pt = Mouse.GetPosition(tiles);
            int index = others.Count(t =>
            {
                var corner = t.TranslatePoint(new Point(0, 0), tiles);
                bool rowAbove = corner.Y + t.ActualHeight <= pt.Y;
                bool sameRow = pt.Y >= corner.Y && pt.Y < corner.Y + t.ActualHeight;
                return rowAbove || (sameRow && corner.X + t.ActualWidth / 2 < pt.X);
            });
            _dropAt = (group, index);
            var mark = others.Count == 0 ? tiles.TranslatePoint(new Point(2, 4), _overlay)
                : index < others.Count ? others[index].TranslatePoint(new Point(-1, 4), _overlay)
                : others[^1].TranslatePoint(new Point(others[^1].ActualWidth + 1, 4), _overlay);
            Canvas.SetLeft(_marker!, mark.X - 1.5);
            Canvas.SetTop(_marker!, mark.Y);
        }
        _marker!.Visibility = _dropAt != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EndTileDrag(bool drop)
    {
        var (tile, item, target, active) = (_dragTile, _dragItem, _dropAt, _dragActive);
        _dragTile = null;
        _dragItem = null;
        _dropAt = null;
        _dragActive = false;
        if (tile == null)
            return;
        if (tile.IsMouseCaptured)
            tile.ReleaseMouseCapture();
        _overlay?.Children.Clear();
        foreach (var (zone, _, _) in _strips)
            zone.BorderBrush = Brushes.Transparent;
        tile.Opacity = 1;
        ToolTipService.SetIsEnabled(tile, true);
        if (drop && active && target is { } at && item != null)
        {
            _actions.MovePin(item, at.Group, at.Index);
            Rebuild();
        }
    }

    private void WidgetsPage(Panel page)
    {
        Caption(page, "Weather");
        ToggleRow(page, "Show the weather widget", _settings.WeatherEnabled, on =>
        {
            _actions.SetWidgetEnabled("weather", on);
            Rebuild();
        });
        var location = _settings.WeatherLocation;
        ButtonRow(page, "Location", location?.Description ?? "Not set", location == null ? "Set…" : "Change…", () =>
        {
            CloseOnce();
            _actions.EditWeatherLocation();
        });
        ToggleRow(page, "Temperatures in °F", _settings.UseFahrenheit, on =>
        {
            _settings.Fahrenheit = on;
            _settings.Save();
            _actions.UnitsChanged();
            Rebuild();
        });
        Caption(page, "Weather position");
        var place = _settings.WeatherPlacement;
        Choice(page, "Next to pinned icons", place == WeatherPlacement.WithPins, () => PlaceWeather(WeatherPlacement.WithPins));
        Choice(page, "Left end of the taskbar", place == WeatherPlacement.TaskbarLeft, () => PlaceWeather(WeatherPlacement.TaskbarLeft));
        Choice(page, "Left of \"Show hidden icons\"", place == WeatherPlacement.BesideTray, () => PlaceWeather(WeatherPlacement.BesideTray));

        Caption(page, "Network traffic");
        ToggleRow(page, "Show the network traffic widget", _settings.NetworkEnabled, on =>
        {
            _actions.SetWidgetEnabled("network", on);
            Rebuild();
        });
        Hint(page, "Drag widgets to rearrange them among the pinned icons next to them.");
    }

    /// <summary>A newly chosen position wins over wherever the weather was dragged to before.</summary>
    private void PlaceWeather(WeatherPlacement placement) => Change(() =>
    {
        _settings.WeatherPlacement = placement;
        _settings.WidgetSlots.Remove("weather");
    });

    private void AppearancePage(Panel page)
    {
        var header = new DockPanel { Margin = new Thickness(8, 10, 0, 4) };
        if (_settings.FontFamily != null)
        {
            var reset = PillButton($"Back to {AppFont.DefaultName}", () => Appearance(() => _settings.FontFamily = null));
            DockPanel.SetDock(reset, Dock.Right);
            header.Children.Add(reset);
        }
        header.Children.Add(Text("Font", 12, _theme.TextSecondary));
        page.Children.Add(header);

        // Search box with a placeholder.
        var search = new TextBox
        {
            Text = _fontFilter,
            FontSize = 13,
            Foreground = _theme.TextPrimary,
            CaretBrush = _theme.TextPrimary,
            SelectionBrush = _theme.Accent,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 2, 0, 3),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var placeholder = Text("Search installed fonts", 13, _theme.TextSecondary);
        placeholder.IsHitTestVisible = false;
        placeholder.Margin = new Thickness(2, 0, 0, 0);
        placeholder.Visibility = _fontFilter.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var field = new Grid();
        field.Children.Add(placeholder);
        field.Children.Add(search);
        var searchRow = new DockPanel();
        var glass = new TextBlock { Text = "\uE721", FontFamily = IconFont, FontSize = 12, Foreground = _theme.TextSecondary, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        searchRow.Children.Add(glass);
        searchRow.Children.Add(field);
        page.Children.Add(new Border
        {
            Child = searchRow,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(4),
            Background = _theme.Divider,
        });

        // The list only realises the rows in view, so only those fonts get loaded.
        var list = _fontList = FontList();
        void Fill()
        {
            list.Items.Clear();
            foreach (var name in AppFont.Installed)
            {
                if (_fontFilter.Length == 0 || name.Contains(_fontFilter, StringComparison.CurrentCultureIgnoreCase))
                    list.Items.Add(FontRow(name));
            }
        }
        Fill();
        search.TextChanged += (_, _) =>
        {
            _fontFilter = search.Text;
            placeholder.Visibility = _fontFilter.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Fill();
            FindScroller(list)?.ScrollToTop();
        };
        double restore = _fontScroll;
        list.Loaded += (_, _) =>
        {
            // Back where it was after a redraw; on first opening, at the font in use.
            if (restore > 0 || _fontFilter.Length > 0)
            {
                FindScroller(list)?.ScrollToVerticalOffset(restore);
                return;
            }
            int current = list.Items.Cast<Border>().ToList().FindIndex(r => r.Tag is string n && n.Equals(AppFont.Name, StringComparison.OrdinalIgnoreCase));
            if (current >= 0 && Find<VirtualizingStackPanel>(list) is { } panel)
                panel.BringIndexIntoViewPublic(current);
        };
        page.Children.Add(new Border
        {
            Child = list,
            Margin = new Thickness(8, 6, 0, 0),
            CornerRadius = new CornerRadius(4),
            BorderBrush = _theme.Divider,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
        });

        Caption(page, "Icon sizes");
        StepperRow(page, "Pinned icons", _settings.PinIconSize, AppSettings.MinPinIconSize, AppSettings.MaxPinIconSize,
            size => Appearance(() => _settings.PinIconSize = size));
        StepperRow(page, "Weather icon", _settings.WeatherIconSize, AppSettings.MinWeatherIconSize, AppSettings.MaxWeatherIconSize,
            size => Appearance(() => _settings.WeatherIconSize = size));
    }

    private void Appearance(Action apply)
    {
        apply();
        _settings.Save();
        _actions.AppearanceChanged();
        Rebuild();
    }

    private ItemsControl FontList()
    {
        var scroller = new FrameworkElementFactory(typeof(ScrollViewer));
        scroller.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        scroller.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scroller.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroller.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        var list = new ItemsControl
        {
            Height = 210,
            Template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = scroller },
            ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel))),
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
        return list;
    }

    /// <summary>A font's name written in that font; the current one is ticked.</summary>
    private Border FontRow(string name)
    {
        bool selected = name.Equals(AppFont.Name, StringComparison.OrdinalIgnoreCase);
        var content = new DockPanel();
        if (selected)
        {
            var tick = new TextBlock { Text = "\uE73E", FontFamily = IconFont, FontSize = 12, Foreground = _theme.Accent, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(tick, Dock.Right);
            content.Children.Add(tick);
        }
        content.Children.Add(new TextBlock
        {
            Text = name,
            FontFamily = new FontFamily(name),
            FontSize = 14,
            Foreground = _theme.TextPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var row = Row(content, selected ? null : () => Appearance(() => _settings.FontFamily = name));
        row.Tag = name;
        if (selected)
            row.Background = _theme.Divider;
        return row;
    }

    private static ScrollViewer? FindScroller(DependencyObject parent) => Find<ScrollViewer>(parent);

    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;
            if (Find<T>(child) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>"Label   [−] 24 px [+]", stepping two at a time between the limits.</summary>
    private void StepperRow(Panel page, string text, int value, int min, int max, Action<int> changed)
    {
        var stepper = new StackPanel { Orientation = Orientation.Horizontal };
        var less = IconButton("\uE738", () => changed(Math.Max(min, value - 2)));
        less.Opacity = value > min ? 1 : 0.35;
        less.IsEnabled = value > min;
        var more = IconButton("\uE710", () => changed(Math.Min(max, value + 2)));
        more.Opacity = value < max ? 1 : 0.35;
        more.IsEnabled = value < max;
        var number = Text($"{value} px", 12.5, _theme.TextPrimary);
        number.Width = 46;
        number.TextAlignment = TextAlignment.Center;
        stepper.Children.Add(less);
        stepper.Children.Add(number);
        stepper.Children.Add(more);
        var content = new DockPanel();
        DockPanel.SetDock(stepper, Dock.Right);
        content.Children.Add(stepper);
        content.Children.Add(Text(text, 13, _theme.TextPrimary));
        var row = Row(content, null);
        row.Padding = new Thickness(8, 1, 0, 1);
        page.Children.Add(row);
    }

    private void GeneralPage(Panel page)
    {
        ToggleRow(page, "Start with Windows", ShellIntegration.AutoStart, on =>
        {
            ShellIntegration.AutoStart = on;
            Rebuild();
        });
        Hint(page, "Pin apps by dragging them onto the taskbar extension, or right-click any file and choose " +
            "\"Pin to taskbar extension\". Drag pinned icons and widgets to rearrange them.");
        MonitorsSection(page);
    }

    // ───────────────────────────── Key choice ─────────────────────────────

    private static readonly (ModifierKey Key, string Name)[] Keys =
    [
        (ModifierKey.Ctrl, "Ctrl (either)"),
        (ModifierKey.LeftCtrl, "Left Ctrl"),
        (ModifierKey.RightCtrl, "Right Ctrl"),
        (ModifierKey.Alt, "Alt (either)"),
        (ModifierKey.LeftAlt, "Left Alt"),
        (ModifierKey.RightAlt, "Right Alt"),
        (ModifierKey.Shift, "Shift (either)"),
        (ModifierKey.LeftShift, "Left Shift"),
        (ModifierKey.RightShift, "Right Shift"),
        (ModifierKey.Win, "Windows key"),
    ];

    private string ScopeName(KeyScope scope) => scope switch
    {
        KeyScope.HoverAnchor => $"While hovering {AnchorName}",
        KeyScope.HoverTaskbar => "While hovering the taskbar",
        _ => "Anywhere",
    };

    /// <summary>"Key [Left Ctrl ▾]  When [Anywhere ▾]" for a trigger, indented under what it belongs to.</summary>
    private void KeyRow(Panel page, KeyTrigger trigger, bool enabled)
    {
        var row = new WrapPanel { Margin = new Thickness(34, 2, 0, 2), Opacity = enabled ? 1 : 0.45, IsEnabled = enabled };
        row.Children.Add(InlineLabel("Key"));
        row.Children.Add(Dropdown(Keys.First(k => k.Key == trigger.Key).Name, menu =>
        {
            foreach (var (key, name) in Keys)
                menu.Add(name, () => Change(() => trigger.Key = key), isChecked: key == trigger.Key);
        }));
        var when = InlineLabel("When");
        when.Margin = new Thickness(14, 0, 8, 0);
        row.Children.Add(when);
        row.Children.Add(Dropdown(ScopeName(trigger.Scope), menu =>
        {
            foreach (var scope in Enum.GetValues<KeyScope>())
                menu.Add(ScopeName(scope), () => Change(() => trigger.Scope = scope), isChecked: scope == trigger.Scope);
        }));
        page.Children.Add(row);
    }

    // ───────────────────────────── Building blocks ─────────────────────────────

    private void Section(Panel page, string title)
    {
        page.Children.Add(new Border { Height = 1, Background = _theme.Divider, Margin = new Thickness(0, 14, 0, 8) });
        page.Children.Add(Text(title, 12, _theme.TextSecondary));
    }

    private void Caption(Panel page, string text)
    {
        var caption = Text(text, 12, _theme.TextSecondary);
        caption.Margin = new Thickness(8, 10, 0, 2);
        page.Children.Add(caption);
    }

    private void Hint(Panel page, string text, double top = 12)
    {
        var hint = Text(text, 11.5, _theme.TextSecondary);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.TextTrimming = TextTrimming.None;
        hint.Margin = new Thickness(8, top, 8, 0);
        page.Children.Add(hint);
    }

    private TextBlock InlineLabel(string text)
    {
        var label = Text(text, 12, _theme.TextSecondary);
        label.Margin = new Thickness(0, 0, 8, 0);
        return label;
    }

    /// <summary>One option of a pick-one list, drawn like a Windows 11 radio button.</summary>
    private void Choice(Panel page, string text, bool selected, Action choose)
    {
        var mark = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        if (selected)
        {
            mark.Children.Add(new Ellipse { Fill = _theme.Accent });
            mark.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = OnAccent });
        }
        else
        {
            mark.Children.Add(new Ellipse { Stroke = _theme.TextSecondary, StrokeThickness = 1.2 });
        }
        var content = new DockPanel();
        content.Children.Add(mark);
        content.Children.Add(Text(text, 13, _theme.TextPrimary));
        page.Children.Add(Row(content, selected ? null : choose));
    }

    /// <summary>A switch row; the whole row toggles it.</summary>
    private void ToggleRow(Panel page, string text, bool on, Action<bool> changed)
    {
        var content = new DockPanel();
        var toggle = Toggle(on);
        DockPanel.SetDock(toggle, Dock.Right);
        content.Children.Add(toggle);
        content.Children.Add(Text(text, 13, _theme.TextPrimary));
        page.Children.Add(Row(content, () => changed(!on)));
    }

    /// <summary>A checkbox row indented under the setting it refines; dimmed while that's off.</summary>
    private void CheckRow(Panel page, string text, bool on, bool enabled, Action<bool> changed)
    {
        var box = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(on ? 0 : 1.2),
            BorderBrush = _theme.TextSecondary,
            Background = on ? _theme.Accent : Brushes.Transparent,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = on ? new TextBlock
            {
                Text = "",
                FontFamily = IconFont,
                FontSize = 11,
                Foreground = OnAccent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            } : null,
        };
        var content = new DockPanel();
        content.Children.Add(box);
        content.Children.Add(Text(text, 13, _theme.TextPrimary));
        var row = Row(content, enabled ? () => changed(!on) : null);
        row.Margin = new Thickness(26, 0, 0, 0);
        row.Opacity = enabled ? 1 : 0.45;
        page.Children.Add(row);
    }

    private void ButtonRow(Panel page, string label, string value, string button, Action click)
    {
        var content = new DockPanel();
        var action = PillButton(button, click);
        DockPanel.SetDock(action, Dock.Right);
        content.Children.Add(action);
        var name = Text(label, 13, _theme.TextPrimary);
        name.Margin = new Thickness(0, 0, 12, 0);
        content.Children.Add(name);
        var detail = Text(value, 12, _theme.TextSecondary);
        detail.Margin = new Thickness(0, 0, 10, 0);
        content.Children.Add(detail);
        page.Children.Add(Row(content, null));
    }

    /// <summary>A full-width row that lights up under the pointer and, if it has an action, runs it on click.</summary>
    private Border Row(UIElement content, Action? click)
    {
        var row = new Border
        {
            Child = content,
            Padding = new Thickness(8, 6, 8, 6),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
        };
        if (click != null)
        {
            row.Cursor = Cursors.Hand;
            row.MouseEnter += (_, _) => row.Background = _theme.Divider;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, _) => click();
        }
        return row;
    }

    /// <summary>Black on the light accent shade used in dark mode, white on the dark one used in light mode.</summary>
    private Brush OnAccent => _theme.Light ? Brushes.White : Brushes.Black;

    /// <summary>A Windows 11 style switch: an accent pill with the knob on the right when on.</summary>
    private FrameworkElement Toggle(bool on) => new Border
    {
        Width = 40,
        Height = 20,
        CornerRadius = new CornerRadius(10),
        Background = on ? _theme.Accent : Brushes.Transparent,
        BorderBrush = on ? _theme.Accent : _theme.TextSecondary,
        BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new Ellipse
        {
            Width = on ? 12 : 10,
            Height = on ? 12 : 10,
            Fill = on ? OnAccent : _theme.TextSecondary,
            HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        },
    };

    private Border TabButton(string text, bool selected, Action click)
    {
        var tab = new Border
        {
            Child = Text(text, 12.5, selected ? _theme.TextPrimary : _theme.TextSecondary),
            Padding = new Thickness(10, 5, 10, 6),
            CornerRadius = new CornerRadius(4),
            Background = selected ? _theme.Divider : Brushes.Transparent,
            Margin = new Thickness(0, 0, 2, 0),
        };
        if (!selected)
        {
            tab.Cursor = Cursors.Hand;
            tab.MouseEnter += (_, _) => tab.Background = _theme.Divider;
            tab.MouseLeave += (_, _) => tab.Background = Brushes.Transparent;
            tab.MouseLeftButtonUp += (_, _) => click();
        }
        return tab;
    }

    private Border PillButton(string text, Action click)
    {
        var button = new Border
        {
            Child = Text(text, 12, _theme.TextPrimary),
            Padding = new Thickness(12, 3, 12, 4),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = _theme.Divider,
            Background = _theme.Divider,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.MouseEnter += (_, _) => button.BorderBrush = _theme.TextSecondary;
        button.MouseLeave += (_, _) => button.BorderBrush = _theme.Divider;
        button.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            click();
        };
        return button;
    }

    /// <summary>A pill showing the current choice; clicking opens the choices as a menu just above it.</summary>
    private Border Dropdown(string text, Action<NativeMenu> fill)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(Text(text, 12, _theme.TextPrimary));
        content.Children.Add(new TextBlock
        {
            Text = "",
            FontFamily = IconFont,
            FontSize = 9,
            Foreground = _theme.TextSecondary,
            Margin = new Thickness(8, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        Border? pill = null;
        pill = PillButton("", () =>
        {
            var at = pill!.PointToScreen(new Point(0, 0));
            Action? chosen;
            using (var menu = new NativeMenu())
            {
                fill(menu);
                chosen = menu.Show(_hwnd, new POINT { X = (int)at.X, Y = (int)at.Y });
            }
            chosen?.Invoke();
        });
        pill.Child = content;
        pill.Padding = new Thickness(10, 3, 8, 4);
        return pill;
    }

    /// <summary>The bar's name, edited in place and saved as you type.</summary>
    private TextBox NameBox(PinGroup group)
    {
        var box = new TextBox
        {
            Text = group.Name,
            FontSize = 13.5,
            Foreground = _theme.TextPrimary,
            CaretBrush = _theme.TextPrimary,
            SelectionBrush = _theme.Accent,
            Background = Brushes.Transparent,
            BorderBrush = _theme.Divider,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 2, 0, 3),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        box.GotKeyboardFocus += (_, _) => box.BorderBrush = _theme.Accent;
        box.LostKeyboardFocus += (_, _) => box.BorderBrush = _theme.Divider;
        box.TextChanged += (_, _) =>
        {
            group.Name = box.Text;
            _settings.Save();
        };
        return box;
    }

    private Border IconButton(string glyph, Action click)
    {
        var button = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = IconFont,
                FontSize = 11,
                Foreground = _theme.TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        button.MouseEnter += (_, _) => button.Background = _theme.Divider;
        button.MouseLeave += (_, _) => button.Background = Brushes.Transparent;
        button.MouseLeftButtonUp += (_, _) => click();
        return button;
    }

    private static TextBlock Text(string text, double size, Brush brush) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brush,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
