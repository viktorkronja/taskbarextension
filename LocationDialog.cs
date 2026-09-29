using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TaskbarExtension;

/// <summary>Asks for the user's city and resolves it to coordinates (Open-Meteo geocoding).</summary>
internal sealed class LocationDialog : Window
{
    private readonly TextBox _query = new();
    private readonly Button _search = new() { Content = "Search", MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) };
    private readonly ListBox _results = new() { Height = 180, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(2, 8, 0, 0) };
    private readonly Button _save = new() { Content = "Save", MinWidth = 96, IsEnabled = false };
    private readonly Button _cancel = new() { Content = "Cancel", MinWidth = 96, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
    private CancellationTokenSource? _pending;

    public LocationDialog(WeatherLocation? current)
    {
#pragma warning disable WPF0001 // Fluent theme (Windows 11 look, follows light/dark) is still marked experimental.
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        Title = "Weather location";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var root = new StackPanel { Margin = new Thickness(24, 16, 24, 20) };
        root.Children.Add(new TextBlock { Text = "Where are you?", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        root.Children.Add(new TextBlock
        {
            Text = "Type your city and press Enter. Add a region or country to narrow it down, e.g. \"Springfield, Illinois\".",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            Margin = new Thickness(0, 0, 0, 12),
        });
        var searchRow = new DockPanel();
        DockPanel.SetDock(_search, Dock.Right);
        searchRow.Children.Add(_search);
        searchRow.Children.Add(_query);
        root.Children.Add(searchRow);
        root.Children.Add(_results);
        root.Children.Add(_status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        buttons.Children.Add(_save);
        buttons.Children.Add(_cancel);
        root.Children.Add(buttons);
        Content = root;

        _query.Text = current?.Description ?? "";
        _query.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Search();
            }
        };
        _results.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Accept();
            }
        };
        _search.Click += (_, _) => Search();
        _results.SelectionChanged += (_, _) => _save.IsEnabled = _results.SelectedItem != null;
        _results.MouseDoubleClick += (_, _) => Accept();
        _save.Click += (_, _) => Accept();
        _cancel.Click += (_, _) => Close();
        Loaded += (_, _) =>
        {
            _query.Focus();
            _query.SelectAll();
        };
        Closed += (_, _) => _pending?.Cancel();
    }

    public WeatherLocation? Result { get; private set; }

    private async void Search()
    {
        var query = _query.Text.Trim();
        if (query.Length == 0)
            return;

        _pending?.Cancel();
        var pending = _pending = new CancellationTokenSource();
        _status.Text = "Searching…";
        _search.IsEnabled = false;
        try
        {
            var results = await WeatherService.SearchAsync(query, pending.Token);
            if (pending.IsCancellationRequested)
                return;
            _results.ItemsSource = results.Select(r => new ListBoxItem { Content = r.Description, Tag = r }).ToList();
            _results.Visibility = results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (results.Count > 0)
            {
                _results.SelectedIndex = 0;
                _status.Text = results.Count == 1 ? "" : "Pick the right place from the list.";
            }
            else
            {
                _status.Text = $"No place called \"{query}\" was found.";
            }
        }
        catch when (pending.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _status.Text = "Couldn't reach the weather service: " + ex.Message;
        }
        finally
        {
            _search.IsEnabled = true;
        }
    }

    private void Accept()
    {
        if (_results.SelectedItem is ListBoxItem { Tag: WeatherLocation location })
        {
            Result = location;
            Close();
        }
    }
}
