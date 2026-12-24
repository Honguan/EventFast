using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace EventFast;

internal sealed record ParsedXmlNode(string Header, IReadOnlyList<ParsedXmlNode> Children, bool IsExpanded = false);

public partial class MainWindow : Window, IDisposable
{
    private CancellationTokenSource? _operationCancellation;
    private readonly EventCache _cache = new();
    private IReadOnlyList<ProblemGroup> _groups = [];
    private EventRow[] _rows = [];
    private IReadOnlyList<EventRow> _allRows = [];
    private string? _eventFile;
    private string? _providerFilter;
    private string? _quickQuery;
    private bool _compactLayout;
    private GridLength _occurrencesWidth = new(230);
    private bool _quickFiltersExpanded;
    private string _selectedXml = "";
    private EventRow? _selectedRow;
    private string? _selectedMessage;
    private int _detailsLoadVersion;
    private ComboBoxItem? _customHoursItem;
    private bool _changingLanguage;
    private bool _restoringSelection;
    private bool _persistLayout;
    private (GridLength Results, GridLength Details)? _expandedFrom;
    private Func<string>? _operationStatus;
    private string _emptyStateKey = "ReadyHint";

    internal MainWindow(StartupOptions? options = null)
    {
        InitializeComponent();
        LanguageBox.SelectedItem = LanguageBox.Items.OfType<ComboBoxItem>()
            .First(item => item.Tag.ToString() == Localization.Instance.CurrentLanguage);
        FromDate.SelectedDate = DateTime.Today.AddDays(-1);
        ToDate.SelectedDate = DateTime.Today;
        options ??= new();
        _eventFile = options.EventFile;
        _providerFilter = options.Provider;
        if (options.From is { } from && options.To is { } to)
        {
            FromDate.SelectedDate = from;
            ToDate.SelectedDate = to;
            TimeBox.SelectedItem = TimeBox.Items.OfType<ComboBoxItem>().First(item => item.Tag.ToString() == "custom");
        }
        else if (options.AllTime)
            TimeBox.SelectedItem = TimeBox.Items.OfType<ComboBoxItem>().First(item => item.Tag.ToString() == "all");
        else if (options.Today)
            TimeBox.SelectedIndex = 4;
        else if (options.Hours is { } hours)
        {
            var tag = hours.ToString(CultureInfo.InvariantCulture);
            var item = TimeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(candidate => candidate.Tag.ToString() == tag);
            if (item is null)
            {
                item = _customHoursItem = new ComboBoxItem { Tag = tag, Content = Localization.Format("LastHours", hours) };
                TimeBox.Items.Insert(TimeBox.Items.Count - 1, item);
            }
            TimeBox.SelectedItem = item;
        }
        if (options.MaximumLevel is { } maximumLevel)
            LevelBox.SelectedItem = LevelBox.Items.OfType<ComboBoxItem>().First(item => item.Tag.ToString() == maximumLevel.ToString(CultureInfo.InvariantCulture));
        if (options.Channels is { Count: > 0 } channels)
        {
            SystemBox.IsChecked = channels.Contains("System", StringComparer.OrdinalIgnoreCase);
            ApplicationBox.IsChecked = channels.Contains("Application", StringComparer.OrdinalIgnoreCase);
        }
        if (options.Sort is { } sort)
            SortBox.SelectedItem = SortBox.Items.OfType<ComboBoxItem>().First(item => item.Tag.ToString() == sort);
        SearchBox.Text = string.Join(' ', new[] { options.Query, options.EventId?.ToString(CultureInfo.InvariantCulture) }.OfType<string>());
        if (_eventFile is not null)
        {
            Title = $"EventFast — {Path.GetFileName(_eventFile)}";
            SystemBox.IsEnabled = ApplicationBox.IsEnabled = false;
            if (!options.HasTimeRange)
                TimeBox.SelectedIndex = TimeBox.Items.Count - 1;
        }
        _quickQuery = options.Quick;
        UpdateFilterVisuals();
        if (options.AutoRun)
            Loaded += (_, _) => Dispatcher.BeginInvoke(() => _ = RunQueryAsync(_quickQuery is null ? null : EventQuery.QuickQueries[_quickQuery]));
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        await RunQueryAsync(_quickQuery is null ? null : EventQuery.QuickQueries[_quickQuery]);
    }

    private async void Quick_Click(object sender, RoutedEventArgs e)
    {
        if (_operationCancellation is not null)
            return;
        _quickQuery = (string)((Button)sender).Tag;
        UpdateFilterVisuals();
        await RunQueryAsync(EventQuery.QuickQueries[_quickQuery]);
    }

    internal async Task RunQueryAsync(QuickQuery? quick, bool refresh = false)
    {
        if (_operationCancellation is not null)
            return;
        var selectedChannels = new[]
        {
            SystemBox.IsChecked == true ? "System" : null,
            ApplicationBox.IsChecked == true ? "Application" : null
        }.OfType<string>().ToArray();
        var channels = _eventFile is not null ? [_eventFile] : quick?.Channels is { Length: > 0 } ? quick.Channels : selectedChannels;

        if (channels.Length == 0)
        {
            SetOperationStatus(() => Localization.Text("SelectChannel"));
            return;
        }

        _operationCancellation?.Cancel();
        _operationCancellation?.Dispose();
        var operation = _operationCancellation = new CancellationTokenSource();
        var token = operation.Token;
        StatusText.ToolTip = null;
        SearchButton.IsEnabled = false;
        ExportButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        UpdateBusyState();
        SetEmptyState("Querying");
        SetOperationStatus(() => quick is null
            ? Localization.Text("Querying")
            : Localization.Format("QueryingNamed", Localization.Text(quick.Name)));
        var queryCompleted = false;

        try
        {
            var maximumLevel = int.Parse(((ComboBoxItem)LevelBox.SelectedItem).Tag.ToString()!, CultureInfo.InvariantCulture);
            var period = SelectedPeriod();
            var criteria = quick is null
                ? EventQuery.Parse(SearchBox.Text, maximumLevel, period, _providerFilter)
                : EventQuery.FromQuick(quick, maximumLevel, period);
            if (((ComboBoxItem)TimeBox.SelectedItem).Tag.ToString() == "custom")
            {
                if (FromDate.SelectedDate is not { } from || ToDate.SelectedDate is not { } to || from > to)
                    throw new InvalidOperationException(Localization.Text("InvalidCustomDates"));
                criteria = criteria with { From = from, To = to.AddDays(1).AddTicks(-1) };
            }
            var xpath = EventQuery.BuildXPath(criteria);
            var previewRows = new List<EventRow>();
            void ShowFirstBatch(IReadOnlyList<EventRow> batch)
            {
                var filtered = batch.Where(row => EventQuery.Matches(row, criteria)).ToArray();
                Dispatcher.BeginInvoke(() =>
                {
                    if (!CanShowFirstBatch(_operationCancellation, operation, queryCompleted, token))
                        return;
                    previewRows.AddRange(filtered);
                    EventsGrid.ItemsSource = ProblemGrouping.Group(previewRows);
                    SetOperationStatus(() => Localization.Format("FirstBatch", previewRows.Count));
                });
            }
            var eventFile = _eventFile;
            var tasks = channels.Select(channel => Task.Run(() =>
            {
                try
                {
                    var key = $"{channel}\n{xpath}";
                    var cacheKey = criteria.Keyword is null ? key : $"{key}\nmessages";
                    IReadOnlyList<EventRow> Read() => WindowsEventReader.Read(channel, xpath, token, firstBatch: ShowFirstBatch,
                        filePath: eventFile is not null, failIfTruncated: true, includeMessage: criteria.Keyword is not null);
                    // Live logs keep changing, so only a saved .evtx reuses earlier results.
                    var rows = eventFile is null ? Read() : _cache.GetOrAdd(cacheKey, Read, refresh);
                    return (Rows: rows, Error: (string?)null, RequiresAdmin: false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    return (Rows: (IReadOnlyList<EventRow>)[], Error: exception.Message, RequiresAdmin: exception is UnauthorizedAccessException);
                }
            }, token));
            var results = await Task.WhenAll(tasks);
            var (allRows, rows, groups) = await Task.Run(() =>
            {
                var scanned = results.SelectMany(result => result.Rows).ToArray();
                var matching = scanned.Where(row =>
                {
                    token.ThrowIfCancellationRequested();
                    return EventQuery.Matches(row, criteria);
                }).ToArray();
                return (scanned, matching, ProblemGrouping.Group(matching, token));
            }, token);
            token.ThrowIfCancellationRequested();
            queryCompleted = true;
            _rows = rows;
            _allRows = allRows;
            _groups = groups;
            ApplySort();
            ExportButton.IsEnabled = groups.Count > 0;
            var errors = results.Count(result => result.Error is not null);
            var firstError = results.Select(result => result.Error).FirstOrDefault(error => error is not null);
            SetEmptyState(errors > 0 ? "QueryFailedHint" : "NoResultsHint");
            AdminButton.Visibility = results.Any(result => result.RequiresAdmin) ? Visibility.Visible : Visibility.Collapsed;
            StatusText.ToolTip = string.Join(Environment.NewLine, results.Select(result => result.Error).OfType<string>());
            SetOperationStatus(() => Localization.Format("QuerySummary", allRows.Length, rows.Length,
                                     rows.Count(row => row.Level == "Critical"), rows.Count(row => row.Level == "Error"),
                                     rows.Count(row => row.Level == "Warning"), groups.Count) +
                                 (errors > 0 ? Localization.Format("SkippedChannels", errors, firstError) : ""));
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_operationCancellation, operation))
            {
                SetEmptyState("QueryCancelled");
                SetOperationStatus(() => Localization.Text("QueryCancelled"));
            }
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_operationCancellation, operation))
            {
                SetEmptyState("QueryFailedHint");
                SetOperationStatus(() => exception.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_operationCancellation, operation))
            {
                _operationCancellation = null;
                operation.Dispose();
                SearchButton.IsEnabled = true;
                CancelButton.IsEnabled = false;
                ExportButton.IsEnabled = _groups.Count > 0;
                if (!queryCompleted)
                    ApplySort();
                UpdateBusyState();
            }
        }
    }

    internal static bool CanShowFirstBatch(CancellationTokenSource? current, CancellationTokenSource operation,
        bool queryCompleted, CancellationToken token) =>
        !token.IsCancellationRequested && ReferenceEquals(current, operation) && !queryCompleted;

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_operationCancellation is not null)
            return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } files ||
            !Path.GetExtension(files[0]).Equals(".evtx", StringComparison.OrdinalIgnoreCase))
        {
            SetOperationStatus(() => Localization.Text("DropEvtx"));
            return;
        }

        await SetEventSourceAsync(files[0]);
    }

    private async void OpenEvtx_Click(object sender, RoutedEventArgs e)
    {
        if (_operationCancellation is not null)
            return;
        var dialog = new OpenFileDialog { Filter = Localization.Text("EvtxFilter"), CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
            await SetEventSourceAsync(dialog.FileName);
    }

    private async void LocalSource_Click(object sender, RoutedEventArgs e) => await SetEventSourceAsync(null);

    internal async Task SetEventSourceAsync(string? file)
    {
        if (_operationCancellation is not null)
            return;
        if (file is not null && (!Path.GetExtension(file).Equals(".evtx", StringComparison.OrdinalIgnoreCase) || !File.Exists(file)))
        {
            SetOperationStatus(() => Localization.Format("EvtxNotFound", file));
            return;
        }
        _eventFile = file is null ? null : Path.GetFullPath(file);
        _quickQuery = null;
        _groups = [];
        _rows = [];
        _allRows = [];
        ApplySort();
        ExportButton.IsEnabled = false;
        TimeBox.SelectedItem = TimeBox.Items.OfType<ComboBoxItem>().First(item => item.Tag.ToString() == (file is null ? "24" : "all"));
        UpdateFilterVisuals();
        await RunQueryAsync(null, refresh: true);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await RunQueryAsync(_quickQuery is null ? null : EventQuery.QuickQueries[_quickQuery], refresh: true);

    private void ResetFilters_Click(object sender, RoutedEventArgs e) => ResetFilters();

    internal void ResetFilters()
    {
        if (_operationCancellation is not null)
            return;
        _quickQuery = null;
        _providerFilter = null;
        SearchBox.Clear();
        TimeBox.SelectedItem = TimeBox.Items.OfType<ComboBoxItem>().First(item => item.Tag.ToString() == (_eventFile is null ? "24" : "all"));
        LevelBox.SelectedIndex = 2;
        SystemBox.IsChecked = ApplicationBox.IsChecked = true;
        SortBox.SelectedIndex = 0;
        FromDate.SelectedDate = DateTime.Today.AddDays(-1);
        ToDate.SelectedDate = DateTime.Today;
        UpdateFilterVisuals();
        SetOperationStatus(() => Localization.Text("FiltersReset"));
        SearchBox.Focus();
    }

    private void Admin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var argument in CurrentStartupOptions().ToArguments())
                startInfo.ArgumentList.Add(argument);
            Process.Start(startInfo);
            Close();
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            StatusText.Text = Localization.Text("AdminCancelled");
        }
    }

    internal StartupOptions CurrentStartupOptions()
    {
        var time = ((ComboBoxItem)TimeBox.SelectedItem).Tag.ToString()!;
        var hours = int.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedHours) ? parsedHours : (int?)null;
        return new(
            EventFile: _eventFile,
            Today: time == "today",
            Query: string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text,
            Provider: _providerFilter,
            Hours: hours,
            AllTime: time == "all",
            From: time == "custom" ? FromDate.SelectedDate : null,
            To: time == "custom" ? ToDate.SelectedDate : null,
            MaximumLevel: int.Parse(((ComboBoxItem)LevelBox.SelectedItem).Tag.ToString()!, CultureInfo.InvariantCulture),
            Channels: _eventFile is null
                ? new[] { SystemBox.IsChecked == true ? "System" : null, ApplicationBox.IsChecked == true ? "Application" : null }.OfType<string>().ToArray()
                : null,
            Sort: ((ComboBoxItem)SortBox.SelectedItem).Tag.ToString(),
            Quick: _quickQuery);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_operationCancellation is not null)
            return;
        if (((ComboBoxItem)ExportScopeBox.SelectedItem).Tag.ToString() == "selected" && EventsGrid.SelectedItem is not ProblemGroup)
        {
            StatusText.Text = Localization.Text("SelectProblem");
            return;
        }

        var scope = ((ComboBoxItem)ExportScopeBox.SelectedItem).Tag.ToString();
        IReadOnlyList<EventRow> rows = scope switch
        {
            "all" => _allRows,
            "selected" => SelectedExportRows(),
            _ => _rows
        };
        if (rows.Count > XlsxExporter.MaximumRows)
        {
            SetOperationStatus(() => Localization.Text("ExcelRowLimit"));
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = Localization.Text("ExcelFilter"),
            FileName = $"EventFast-{DateTime.Now:yyyyMMdd-HHmmss}.xlsx",
            DefaultExt = ".xlsx"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        ExportButton.IsEnabled = false;
        SearchButton.IsEnabled = false;
        _operationCancellation?.Cancel();
        _operationCancellation?.Dispose();
        var operation = _operationCancellation = new CancellationTokenSource();
        CancelButton.IsEnabled = true;
        UpdateBusyState();
        SetOperationStatus(() => Localization.Text("Exporting"));
        try
        {
            var currentGroups = _groups;
            var includeXml = IncludeXmlBox.IsChecked == true;
            var exportLanguage = Localization.Instance.CurrentLanguage;
            await Task.Run(() =>
            {
                var groups = scope == "current" ? currentGroups : ProblemGrouping.Group(rows, operation.Token);
                using var formatter = WindowsEventReader.CreateMessageFormatter();
                XlsxExporter.Export(dialog.FileName, groups, formatter.Preload(rows, includeXml, operation.Token), includeXml,
                    row => formatter.ReadContent(row, includeXml),
                    exportLanguage, operation.Token);
            }, operation.Token);
            SetOperationStatus(() => Localization.Format("Exported", Path.GetFileName(dialog.FileName)));
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_operationCancellation, operation))
                SetOperationStatus(() => Localization.Text("ExportCancelled"));
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) == 112)
        {
            if (ReferenceEquals(_operationCancellation, operation))
                SetOperationStatus(() => Localization.Text("DiskFull"));
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_operationCancellation, operation))
                SetOperationStatus(() => Localization.Format("ExportFailed", exception.Message));
        }
        finally
        {
            if (ReferenceEquals(_operationCancellation, operation))
            {
                _operationCancellation = null;
                operation.Dispose();
                SearchButton.IsEnabled = true;
                CancelButton.IsEnabled = false;
                ExportButton.IsEnabled = _groups.Count > 0;
                UpdateBusyState();
            }
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _operationCancellation?.Cancel();

    internal IReadOnlyList<EventRow> SelectedExportRows() =>
        EventsGrid.SelectedItems.OfType<ProblemGroup>().SelectMany(group => group.Events).ToArray();

    private void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (EventsGrid is null || SortBox.SelectedItem is not ComboBoxItem item)
            return;

        ApplySort();
        UpdateFilterVisuals();
    }

    private void ApplySort()
    {
        if (EventsGrid is null || SortBox.SelectedItem is not ComboBoxItem item)
            return;

        var selected = EventsGrid.SelectedItems.OfType<ProblemGroup>().ToArray();
        var current = EventsGrid.SelectedItem;
        _restoringSelection = true;
        try
        {
        EventsGrid.ItemsSource = (item.Tag.ToString() switch
        {
            "latest" => _groups.OrderByDescending(group => group.LastSeen),
            "oldest" => _groups.OrderBy(group => group.FirstSeen),
            "frequent" => _groups.OrderByDescending(group => group.Count),
            "eventId" => _groups.OrderBy(group => group.EventId),
            "provider" => _groups.OrderBy(group => group.Provider),
            _ => _groups.AsEnumerable()
        }).ToArray();
        var available = _groups.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var group in selected.Where(available.Contains))
            EventsGrid.SelectedItems.Add(group);
        }
        finally
        {
            _restoringSelection = false;
        }
        if (!ReferenceEquals(current, EventsGrid.SelectedItem))
            EventsGrid_SelectionChanged(EventsGrid, null);
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F && DetailsTabs.IsKeyboardFocusWithin && DetailsTabs.SelectedItem == EventContentTab)
        {
            ShowFind();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && FindBox.IsKeyboardFocused)
        {
            FindNext(Keyboard.Modifiers == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && DetailsBox.IsKeyboardFocusWithin &&
                 e.Key is Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract or Key.D0 or Key.NumPad0)
        {
            ZoomDetails(e.Key is Key.OemPlus or Key.Add ? 1 : e.Key is Key.OemMinus or Key.Subtract ? -1 : 0);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            await RunQueryAsync(_quickQuery is null ? null : EventQuery.QuickQueries[_quickQuery], refresh: true);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            e.Handled = true;
            OpenEvtx_Click(OpenEvtxButton, new RoutedEventArgs());
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.E && ExportButton.IsEnabled)
        {
            e.Handled = true;
            Export_Click(ExportButton, new RoutedEventArgs());
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A && EventsGrid.IsKeyboardFocusWithin)
        {
            EventsGrid.SelectAll();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A && OccurrencesGrid.IsKeyboardFocusWithin)
        {
            OccurrencesGrid.SelectAll();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C &&
                 EventsGrid.IsKeyboardFocusWithin && EventsGrid.SelectedItems.Count > 0)
        {
            CopyText(string.Join($"{Environment.NewLine}{Environment.NewLine}",
                EventsGrid.SelectedItems.OfType<ProblemGroup>().Select(FormatSummary)));
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && OccurrencesGrid.IsKeyboardFocusWithin && OccurrencesGrid.SelectedItem is EventRow occurrence)
        {
            e.Handled = true;
            await LoadSelectedDetailsAsync(occurrence);
        }
        else if (e.Key == Key.Enter && EventsGrid.IsKeyboardFocusWithin && EventsGrid.SelectedItem is ProblemGroup)
        {
            e.Handled = true;
            await LoadSelectedDetailsAsync();
        }
        else if (e.Key == Key.Escape)
        {
            // An open drop-down closes itself on Esc.
            if (TimeBox.IsDropDownOpen || LevelBox.IsDropDownOpen || SortBox.IsDropDownOpen || ExportScopeBox.IsDropDownOpen ||
                LanguageBox.IsDropDownOpen || FromDate.IsDropDownOpen || ToDate.IsDropDownOpen)
                return;
            if (FindBar.Visibility == Visibility.Visible && FindBar.IsKeyboardFocusWithin)
            {
                CloseFind();
                e.Handled = true;
                return;
            }
            if (_expandedFrom is not null)
            {
                SetContentExpanded(false);
                e.Handled = true;
                return;
            }
            if (_operationCancellation is not null)
            {
                _operationCancellation.Cancel();
                e.Handled = true;
                return;
            }
            EventsGrid.SelectedItem = null;
            DetailsBox.Clear();
            e.Handled = true;
        }
    }

    private TimeSpan SelectedPeriod()
    {
        var tag = ((ComboBoxItem)TimeBox.SelectedItem).Tag.ToString()!;
        return tag switch
        {
            "today" => DateTime.Now - DateTime.Today,
            "custom" => TimeSpan.FromDays(1),
            "all" => TimeSpan.Zero,
            _ => TimeSpan.FromHours(double.Parse(tag, CultureInfo.InvariantCulture))
        };
    }

    private void Time_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CustomTimePanel is not null && TimeBox.SelectedItem is ComboBoxItem item)
            CustomTimePanel.Visibility = item.Tag.ToString() == "custom" ? Visibility.Visible : Visibility.Collapsed;
        UpdateFilterVisuals();
        MarkFiltersChanged();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        UpdateFilterVisuals();
        if (!ReferenceEquals(sender, IncludeXmlBox))
            MarkFiltersChanged();
    }

    private void ManualFilter_Changed(object sender, RoutedEventArgs e)
    {
        _quickQuery = null;
        UpdateFilterVisuals();
        MarkFiltersChanged();
    }

    private void MarkFiltersChanged()
    {
        if (IsLoaded && _operationCancellation is null && !_changingLanguage)
            SetOperationStatus(() => Localization.Text("FiltersChanged"));
    }

    private void UpdateFilterVisuals()
    {
        if (ActiveFiltersText is null || IncludeXmlBox is null || SearchBox is null || TimeBox.SelectedItem is not ComboBoxItem timeItem ||
            LevelBox.SelectedItem is not ComboBoxItem levelItem || SortBox.SelectedItem is not ComboBoxItem sortItem)
            return;

        var quick = _quickQuery is not null && EventQuery.QuickQueries.TryGetValue(_quickQuery, out var selectedQuick)
            ? selectedQuick
            : null;
        var criteria = quick is null ? EventQuery.Parse(SearchBox.Text, 0, TimeSpan.Zero, _providerFilter) : null;
        var channelsOverridden = quick?.Channels is { Length: > 0 };
        var channelsEditable = _eventFile is null && !channelsOverridden;
        SystemBox.IsEnabled = ApplicationBox.IsEnabled = channelsEditable;
        SetFilterActive(SearchBox, criteria?.Keyword is not null || criteria?.EventIds is not null);
        SetFilterActive(TimeBox, timeItem.Tag.ToString() != "24");
        var custom = timeItem.Tag.ToString() == "custom";
        SetFilterActive(FromDate, custom);
        SetFilterActive(ToDate, custom);
        SetFilterActive(LevelBox, levelItem.Tag.ToString() != "3");
        SetFilterActive(SystemBox, channelsEditable && SystemBox.IsChecked == true);
        SetFilterActive(ApplicationBox, channelsEditable && ApplicationBox.IsChecked == true);
        SetFilterActive(SortBox, sortItem.Tag.ToString() != "default");
        SetFilterActive(IncludeXmlBox, IncludeXmlBox.IsChecked == true);
        foreach (var button in QuickFilterPanel.Children.OfType<Button>())
            SetFilterActive(button, button.Tag.ToString() == _quickQuery, quickButton: true);
        SetFilterActive(QuickToggleButton, _quickQuery is not null);

        var parts = new List<string>();
        if (quick is not null)
            parts.Add(Localization.Text(quick.Name));
        if (criteria?.Keyword is { } keyword)
            parts.Add(Localization.Format("FilterKeyword", keyword));
        if (criteria?.EventIds is { } eventIds)
            parts.Add($"{Localization.Text("EventId")}: {string.Join(", ", eventIds)}");
        if (criteria?.Providers is { Count: > 0 })
            parts.Add(Localization.Format("FilterProvider", string.Join(", ", criteria.Providers)));
        parts.Add(timeItem.Content.ToString()!);
        if (custom && FromDate.SelectedDate is { } from && ToDate.SelectedDate is { } to)
            parts.Add($"{from:yyyy-MM-dd} – {to:yyyy-MM-dd}");
        parts.Add(levelItem.Content.ToString()!);
        var channels = _eventFile is not null ? [Path.GetFileName(_eventFile)] :
            quick?.Channels is { Length: > 0 } ? quick.Channels :
            new[] { SystemBox.IsChecked == true ? "System" : null, ApplicationBox.IsChecked == true ? "Application" : null }
                .OfType<string>().ToArray();
        parts.Add(Localization.Format("FilterChannels", string.Join(" + ", channels)));
        if (sortItem.Tag.ToString() != "default")
            parts.Add(Localization.Format("FilterSort", sortItem.Content));
        if (IncludeXmlBox.IsChecked == true)
            parts.Add(IncludeXmlBox.Content.ToString()!);
        ActiveFiltersText.Text = Localization.Format("ActiveFilters", string.Join(" · ", parts));
        SourceText.Text = _eventFile is null ? Localization.Text("LocalLogs") : Path.GetFileName(_eventFile);
        SourceText.ToolTip = _eventFile;
        Title = _eventFile is null ? "EventFast" : $"EventFast — {Path.GetFileName(_eventFile)}";
        LocalSourceButton.Visibility = _eventFile is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetFilterActive(Control control, bool active, bool quickButton = false)
    {
        if (quickButton)
        {
            if (active)
                control.Style = (Style)FindResource("ActiveQuickButton");
            else
                control.ClearValue(StyleProperty);
            return;
        }

        // Local values instead of a replacement Style keep the implicit ComboBox/TextBox padding and alignment.
        if (active)
        {
            control.Background = (Brush)FindResource("ActiveFilterBackground");
            control.Foreground = (Brush)FindResource("ActiveFilterForeground");
            control.BorderBrush = (Brush)FindResource("ActiveFilterBorder");
            control.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            foreach (var property in new[] { BackgroundProperty, ForegroundProperty, BorderBrushProperty, FontWeightProperty })
                control.ClearValue(property);
        }
    }

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageBox.SelectedItem is not ComboBoxItem item || item.Tag.ToString() == Localization.Instance.CurrentLanguage)
            return;

        ApplyLanguage(item.Tag.ToString()!);
    }

    internal void ApplyLanguage(string language, bool persist = true)
    {
        if (_operationCancellation is not null)
            return;
        var selectedGroup = EventsGrid.SelectedItem as ProblemGroup;
        var selectedGroupRows = EventsGrid.SelectedItems.OfType<ProblemGroup>()
            .Select(group => group.Events[0]).ToHashSet(ReferenceEqualityComparer.Instance);
        var selectedOccurrence = OccurrencesGrid.SelectedItem as EventRow;
        var selectedTab = DetailsTabs.SelectedIndex;
        _changingLanguage = true;
        try
        {
            if (persist)
                Localization.SetLanguage(language);
            else
                Localization.UseLanguage(language);

            LanguageBox.SelectedItem = LanguageBox.Items.OfType<ComboBoxItem>()
                .First(item => item.Tag.ToString() == Localization.Instance.CurrentLanguage);
            if (_customHoursItem is not null && int.TryParse(_customHoursItem.Tag.ToString(), out var hours))
                _customHoursItem.Content = Localization.Format("LastHours", hours);

            _groups = ProblemGrouping.RelabelAll(EventsGrid.ItemsSource as IEnumerable<ProblemGroup> ?? _groups);
            ApplySort();
            var replacement = selectedGroup is null ? null : _groups.FirstOrDefault(group =>
                ReferenceEquals(group.Events[0], selectedGroup.Events[0]));
            EventsGrid.SelectedItem = replacement;
            foreach (var group in _groups.Where(group => selectedGroupRows.Contains(group.Events[0])))
                if (!EventsGrid.SelectedItems.Contains(group))
                    EventsGrid.SelectedItems.Add(group);
            OccurrencesGrid.ItemsSource = replacement?.Events;
            OccurrencesGrid.SelectedItem = selectedOccurrence;
            OccurrencesHeader.Text = replacement is null
                ? Localization.Text("GroupedEvents")
                : Localization.Format("GroupedEventsCount", replacement.Count);
            if (replacement is not null && _selectedRow is not null && _selectedMessage is not null)
                DetailsBox.Text = FormatDetails(replacement, _selectedRow, _selectedMessage);
            if (!string.IsNullOrEmpty(_selectedXml))
                UpdateParsedXml(_selectedXml);
            DetailsTabs.SelectedIndex = selectedTab;
        }
        finally
        {
            _changingLanguage = false;
        }
        StatusText.ToolTip = null;
        StatusText.Text = _operationStatus?.Invoke() ?? Localization.Text("LanguageChanged");
        UpdateFilterVisuals();
        UpdateExpandButton();
        SetEmptyState(_emptyStateKey);
        if (_selectedRow is not null && !CopyFullButton.IsEnabled)
            _ = LoadSelectedDetailsAsync(_selectedRow);
    }

    private void EventsGrid_SelectionChanged(object sender, SelectionChangedEventArgs? e)
    {
        if (_changingLanguage || _restoringSelection)
            return;

        _detailsLoadVersion++;
        DetailsBox.Text = "";
        _selectedXml = "";
        CopyXmlButton.IsEnabled = false;
        CopyFullButton.IsEnabled = false;
        _selectedRow = null;
        _selectedMessage = null;
        ParsedXmlStatus.Text = "";
        ParsedXmlTree.ItemsSource = null;
        if (EventsGrid.SelectedItem is ProblemGroup group)
        {
            OccurrencesGrid.ItemsSource = group.Events;
            OccurrencesHeader.Text = Localization.Format("GroupedEventsCount", group.Count);
            OccurrencesGrid.SelectedItem = group.Events[^1];
            OccurrencesGrid.ScrollIntoView(group.Events[^1]);
            ShowOccurrences(group.Count > 1);
        }
        else
        {
            OccurrencesGrid.ItemsSource = null;
            OccurrencesHeader.Text = Localization.Text("GroupedEvents");
            ShowOccurrences(false);
        }
    }

    // A single-event group has nothing to pick from, so the content gets the full width.
    private void ShowOccurrences(bool show)
    {
        if (show == (OccurrencesPanel.Visibility == Visibility.Visible))
            return;
        if (!show)
            _occurrencesWidth = OccurrencesColumn.Width;
        OccurrencesPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OccurrencesColumn.MinWidth = show ? 120 : 0;
        OccurrencesColumn.Width = show ? _occurrencesWidth : new GridLength(0);
        OccurrencesSplitterColumn.Width = new GridLength(show ? 8 : 0);
    }

    private async void EventsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await LoadSelectedDetailsAsync();

    private void EventsGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(EventsGrid, source) is DataGridRow row)
            EventsGrid.SelectedItem = row.Item;
        else
            EventsGrid.SelectedItem = null;
    }

    private void EventsGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e) =>
        e.Handled = EventsGrid.SelectedItem is not ProblemGroup;

    private void SearchProblemOnline_Click(object sender, RoutedEventArgs e)
    {
        if (EventsGrid.SelectedItem is not ProblemGroup group)
            return;

        OpenSearch(BuildProblemSearchUri(group));
    }

    private void SearchSelectedEventOnline_Click(object sender, RoutedEventArgs e)
    {
        if (EventsGrid.SelectedItem is not ProblemGroup group)
            return;

        var row = _selectedRow ?? OccurrencesGrid.SelectedItem as EventRow ?? group.Events[^1];
        OpenSearch(BuildEventSearchUri(row, ReferenceEquals(row, _selectedRow) ? _selectedMessage : row.Message ?? row.Details));
    }

    private void OpenSearch(Uri uri)
    {
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception exception) { StatusText.Text = Localization.Format("BrowserFailed", exception.Message); }
    }

    internal static Uri BuildProblemSearchUri(ProblemGroup group) =>
        BuildEventSearchUri(group.Events[^1], $"{group.Problem} {group.Events[^1].Message ?? group.Events[^1].Details}");

    internal static Uri BuildEventSearchUri(EventRow row, string? message)
    {
        var context = string.Join(' ', (message ?? "").Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        // ponytail: search context is capped at 180 characters; widen it only if search quality proves insufficient.
        if (context.Length > 180)
            context = $"{context[..180]}…";
        var query = string.Join(' ', new[]
        {
            row.Provider, $"{Localization.Text("EventId")} {row.EventId}", row.DisplayLevel,
            string.IsNullOrWhiteSpace(context) ? null : context, Localization.Text("CauseSearchSuffix")
        }.OfType<string>());
        return new Uri($"https://www.google.com/search?q={Uri.EscapeDataString(query)}");
    }

    private async void OccurrencesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingLanguage)
            return;

        if (OccurrencesGrid.SelectedItem is EventRow row)
            await LoadSelectedDetailsAsync(row);
    }

    private async Task LoadSelectedDetailsAsync(EventRow? selectedRow = null)
    {
        if (EventsGrid.SelectedItem is not ProblemGroup group)
            return;

        var row = selectedRow ?? group.Events[^1];
        var request = ++_detailsLoadVersion;
        _selectedRow = row;
        _selectedMessage = row.Message ?? row.Details;
        DetailsBox.Text = Localization.Text("LoadingDetails");
        _selectedXml = "";
        CopyXmlButton.IsEnabled = false;
        CopyFullButton.IsEnabled = false;
        ParsedXmlStatus.Text = "";
        ParsedXmlTree.ItemsSource = null;
        (string Message, string Xml) content;
        try
        {
            content = await Task.Run(() =>
            {
                using var formatter = WindowsEventReader.CreateMessageFormatter();
                return formatter.ReadContent(row, includeXml: true);
            });
        }
        catch (Exception exception)
        {
            if (request == _detailsLoadVersion && ReferenceEquals(EventsGrid.SelectedItem, group))
                DetailsBox.Text = $"{FormatSummary(group)}{Environment.NewLine}{Environment.NewLine}{Localization.Format("LoadDetailsFailed", exception.Message)}";
            return;
        }
        if (request != _detailsLoadVersion || !ReferenceEquals(EventsGrid.SelectedItem, group))
            return;
        _selectedMessage = content.Message;
        _selectedXml = content.Xml;
        CopyXmlButton.IsEnabled = !string.IsNullOrEmpty(content.Xml);
        CopyFullButton.IsEnabled = true;
        DetailsBox.Text = FormatDetails(group, row, content.Message);
        UpdateParsedXml(content.Xml);
    }

    private void UpdateParsedXml(string xml)
    {
        try
        {
            ParsedXmlTree.ItemsSource = ParseXmlTree(xml);
            ParsedXmlStatus.Text = "";
        }
        catch (Exception exception) when (exception is XmlException or InvalidDataException)
        {
            ParsedXmlTree.ItemsSource = null;
            ParsedXmlStatus.Text = Localization.Format("ParseXmlFailed", exception.Message);
        }
    }

    internal static IReadOnlyList<ParsedXmlNode> ParseXmlTree(string xml)
    {
        var root = WindowsEventReader.ParseEventXml(xml).Root ?? throw new InvalidDataException(Localization.Text("EmptyEventXml"));
        return [ParseElement(root, true)];
    }

    private static ParsedXmlNode ParseElement(XElement element, bool expanded = false)
    {
        var children = element.Attributes().Select(attribute =>
                new ParsedXmlNode($"@{attribute.Name.LocalName} = {DisplayXmlValue(attribute.Value)}", []))
            .Concat(element.Elements().Select(child => ParseElement(child)))
            .Concat(element.Nodes().OfType<XText>().Where(text => element.HasElements && !string.IsNullOrWhiteSpace(text.Value))
                .Select(text => new ParsedXmlNode($"#text = {DisplayXmlValue(text.Value)}", [])))
            .ToArray();
        var value = !element.HasElements && !string.IsNullOrWhiteSpace(element.Value)
            ? $" = {DisplayXmlValue(element.Value)}"
            : "";
        return new ParsedXmlNode($"{element.Name.LocalName}{value}", children, expanded);
    }

    private static string DisplayXmlValue(string value)
    {
        var display = string.Join(' ', value.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        // ponytail: tree labels stop at 500 characters; Copy XML preserves the complete source.
        return display.Length <= 500 ? display : $"{display[..500]}…";
    }

    internal static string FormatDetails(ProblemGroup group, EventRow row, string message)
    {
        var line = Environment.NewLine;
        // The message comes first: it is what the reader opened the event for.
        return
            $"{Localization.Text("EventMessageHeading")}{line}{message.Trim()}{line}{line}" +
            $"{Localization.Text("EventInfoHeading")}{line}" +
            $"{Localization.Text("ColumnTime")}: {row.Time:yyyy-MM-dd HH:mm:ss}{line}" +
            $"{Localization.Text("ColumnSeverity")}: {row.DisplayLevel}{line}" +
            $"{Localization.Text("EventId")}: {row.EventId}{line}" +
            $"{Localization.Text("Provider")}: {row.Provider}{line}" +
            $"{Localization.Text("Channel")}: {row.Channel}{line}" +
            $"{Localization.Text("Computer")}: {row.Computer}{line}" +
            $"{Localization.Text("RecordId")}: {row.RecordId}{line}{line}" +
            $"{Localization.Text("SummaryHeading")}{line}" +
            $"{group.Problem}{line}" +
            $"{Localization.Text("Occurrences")}: {group.Count:N0}{line}" +
            $"{Localization.Text("FirstSeen")}: {group.FirstSeen:yyyy-MM-dd HH:mm:ss}{line}" +
            $"{Localization.Text("LastSeen")}: {group.LastSeen:yyyy-MM-dd HH:mm:ss}";
    }

    private void CopyProblem_Click(object sender, RoutedEventArgs e)
    {
        if (EventsGrid.SelectedItem is ProblemGroup group)
            CopyText(FormatSummary(group));
    }

    internal static string FormatSummary(ProblemGroup group) =>
        $"{group.Problem}{Environment.NewLine}" +
        $"{Localization.Text("EventId")}: {group.EventId}{Environment.NewLine}" +
        $"{Localization.Text("Provider")}: {group.Provider}{Environment.NewLine}" +
        $"{Localization.Text("Count")}: {group.Count:N0}{Environment.NewLine}" +
        $"{Localization.Text("FirstSeen")}: {group.FirstSeen:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
        $"{Localization.Text("LastSeen")}: {group.LastSeen:yyyy-MM-dd HH:mm:ss}";

    private void CopyFull_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(DetailsBox.Text))
            CopyText(DetailsBox.Text);
    }

    private void CopyXml_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_selectedXml))
            CopyText(_selectedXml);
    }

    private void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            SetOperationStatus(() => Localization.Text("Copied"));
        }
        catch (ExternalException)
        {
            SetOperationStatus(() => Localization.Text("ClipboardBusy"));
        }
    }

    private void SetOperationStatus(Func<string> status)
    {
        _operationStatus = status;
        StatusText.Text = status();
    }

    private void SetEmptyState(string key)
    {
        _emptyStateKey = key;
        EmptyStateText.Text = Localization.Text(key);
    }

    private void UpdateBusyState()
    {
        var busy = _operationCancellation is not null;
        QueryControls.IsEnabled = !busy;
        SourceControls.IsEnabled = !busy;
        QuickFilterPanel.IsEnabled = !busy;
        ExportScopeBox.IsEnabled = IncludeXmlBox.IsEnabled = SortBox.IsEnabled = !busy;
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Layout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        FilterScroll.MaxHeight = Math.Clamp(e.NewSize.Height - 440, 64, 210);
        // Short windows hide the quick filters behind a toggle so the result list keeps its space.
        _compactLayout = e.NewSize.Height < 700;
        UpdateQuickFilterVisibility();
    }

    private void QuickToggle_Click(object sender, RoutedEventArgs e)
    {
        _quickFiltersExpanded = !_quickFiltersExpanded;
        UpdateQuickFilterVisibility();
    }

    private void UpdateQuickFilterVisibility()
    {
        QuickToggleButton.Visibility = _compactLayout ? Visibility.Visible : Visibility.Collapsed;
        QuickFilterPanel.Visibility = !_compactLayout || _quickFiltersExpanded ? Visibility.Visible : Visibility.Collapsed;
        QuickToggleButton.ContentStringFormat = _quickFiltersExpanded ? "{0} ▴" : "{0} ▾";
    }

    private void ExpandContent_Click(object sender, RoutedEventArgs e) => SetContentExpanded(_expandedFrom is null);

    // Expanded mode hides the filters and the problem list so the event content gets the window's height.
    internal void SetContentExpanded(bool expanded)
    {
        if (expanded == (_expandedFrom is not null))
            return;
        if (expanded)
        {
            _expandedFrom = (ResultsRow.Height, DetailsRow.Height);
            ResultsRow.MinHeight = 0;
            ResultsRow.Height = new GridLength(0);
            DetailsRow.Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            ResultsRow.Height = _expandedFrom!.Value.Results;
            DetailsRow.Height = _expandedFrom.Value.Details;
            ResultsRow.MinHeight = 140;
            _expandedFrom = null;
        }
        var visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        FilterCard.Visibility = ResultsPanel.Visibility = ResultsSplitter.Visibility = visibility;
        UpdateExpandButton();
    }

    private void UpdateExpandButton() =>
        ExpandButton.Content = Localization.Text(_expandedFrom is null ? "ExpandContent" : "RestoreContent");

    private void ShowFind()
    {
        FindBar.Visibility = Visibility.Visible;
        FindStatus.Text = "";
        if (DetailsBox.SelectionLength is > 0 and < 200)
            FindBox.Text = DetailsBox.SelectedText;
        FindBox.Focus();
        FindBox.SelectAll();
    }

    private void CloseFind()
    {
        FindBar.Visibility = Visibility.Collapsed;
        DetailsBox.Focus();
    }

    private void CloseFind_Click(object sender, RoutedEventArgs e) => CloseFind();

    private void FindNext_Click(object sender, RoutedEventArgs e) => FindNext(backward: false);

    internal bool FindNext(bool backward)
    {
        var text = DetailsBox.Text;
        var term = FindBox.Text;
        if (term.Length == 0 || text.Length == 0)
            return false;
        var index = backward
            ? (DetailsBox.SelectionStart > 0 ? text.LastIndexOf(term, DetailsBox.SelectionStart - 1, StringComparison.CurrentCultureIgnoreCase) : -1)
            : text.IndexOf(term, Math.Min(DetailsBox.SelectionStart + DetailsBox.SelectionLength, text.Length), StringComparison.CurrentCultureIgnoreCase);
        if (index < 0)
            index = backward ? text.LastIndexOf(term, StringComparison.CurrentCultureIgnoreCase) : text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase);
        FindStatus.Text = index < 0 ? Localization.Text("FindNotFound") : "";
        if (index < 0)
            return false;
        DetailsBox.Select(index, term.Length);
        DetailsBox.ScrollToLine(DetailsBox.GetLineIndexFromCharacterIndex(index));
        return true;
    }

    private void DetailsBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control)
            return;
        ZoomDetails(Math.Sign(e.Delta));
        e.Handled = true;
    }

    // Ctrl+wheel or Ctrl +/- change the content text size; 0 restores the default 14.
    private void ZoomDetails(int step)
    {
        var size = step == 0 ? 14 : Math.Clamp(DetailsBox.FontSize + step, 10, 28);
        DetailsBox.FontSize = size;
        TextBlock.SetLineHeight(DetailsBox, Math.Round(size * 22 / 14));
    }

    // The main window started by App remembers its size, maximized state and pane sizes; test windows do not.
    internal void RestoreLayout()
    {
        _persistLayout = true;
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        var layout = Localization.LoadLayout(Localization.SettingsPath);
        Width = Math.Clamp(layout?.Width is > 0 and var width ? width : Width, MinWidth, area.Width);
        Height = Math.Clamp(layout?.Height is > 0 and var height ? height : Height, MinHeight, area.Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (layout is null)
            return;
        if (layout.Maximized)
            WindowState = WindowState.Maximized;
        if (layout.ResultsWeight is > 0 and < 100 && layout.DetailsWeight is > 0 and < 100)
        {
            ResultsRow.Height = new GridLength(layout.ResultsWeight, GridUnitType.Star);
            DetailsRow.Height = new GridLength(layout.DetailsWeight, GridUnitType.Star);
        }
        if (layout.OccurrencesWidth is >= 120 and <= 1000)
            _occurrencesWidth = new GridLength(layout.OccurrencesWidth);
    }

    internal WindowLayout CurrentLayout()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        var (results, details) = _expandedFrom ?? (ResultsRow.Height, DetailsRow.Height);
        var occurrences = OccurrencesPanel.Visibility == Visibility.Visible ? OccurrencesColumn.ActualWidth : _occurrencesWidth.Value;
        return new WindowLayout(bounds.Width, bounds.Height, WindowState == WindowState.Maximized,
            results.IsStar ? results.Value : 2, details.IsStar ? details.Value : 3, occurrences);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || !_persistLayout)
            return;
        try { Localization.SaveLayout(Localization.SettingsPath, CurrentLayout()); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    public void Dispose()
    {
        _operationCancellation?.Cancel();
        _operationCancellation?.Dispose();
        _operationCancellation = null;
        GC.SuppressFinalize(this);
    }
}
