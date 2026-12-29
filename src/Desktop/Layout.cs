using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DK.Vm.Desktop;

public partial class MainWindow
{
    private sealed record ColumnLayout(string Key, int Order, double Width, bool Star, bool? Visible,
        ListSortDirection? Direction, int SortIndex);
    private sealed record LayoutState(int? Left = null, int? Top = null, double Width = 1190, double Height = 732,
        bool Maximized = false, bool Sidebar = true, double NavWidth = 207, double DetailHeight = 213,
        string? Selection = null, ColumnLayout[]? Columns = null);

    private readonly Dictionary<string, bool> _columnChoices = [];
    private DataGridLength[] _initialWidths = [];
    private LayoutState _layout = new();
    private bool _detailsVisible = true, _maximized, _skipLayoutSave;
    private double _navigatorWidth, _detailHeight;
    private int? _normalX, _normalY;
    private nint _windowHandle;

    private string LayoutPath => LocalPath.Below(LayoutDirectory, "layout.json");

    private void LoadLayout()
    {
        _initialWidths = Machines.Columns.Select(c => c.Width).ToArray();
        try { _layout = Disk.Read(LayoutPath, new LayoutState()); }
        catch (Exception ex) when (ex is VmException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Keep unreadable preferences intact. A bad layout must not prevent opening the manager.
            _skipLayoutSave = true;
        }
        _preferredId = _layout.Selection;
        _normalX = _layout.Left;
        _normalY = _layout.Top;
        Width = Math.Clamp(_layout.Width, MinWidth, 16000);
        Height = Math.Clamp(_layout.Height, MinHeight, 10000);
        if (_normalX != null && _normalY != null) WindowStartupLocation = WindowStartupLocation.Manual;
        _navigatorWidth = Math.Clamp(_layout.NavWidth, 145, 410);
        _detailHeight = Math.Clamp(_layout.DetailHeight, 145, Math.Max(145, Height - 315));
        SetNavigation(_layout.Sidebar, restoring: true);
        DetailRow.Height = new GridLength(_detailHeight);
        Navigation.SizeChanged += (_, _) =>
        {
            Resources["GroupWidth"] = Math.Max(64, Navigation.ActualWidth - 62);
            Resources["NodeWidth"] = Math.Max(50, Navigation.ActualWidth - 84);
        };
        Workspace.SizeChanged += (_, _) =>
        {
            NavigatorColumn.MaxWidth = Math.Clamp(Workspace.ActualWidth - 585, 145, 410);
            DetailRow.MaxHeight = Math.Max(145, ContentArea.ActualHeight - 162);
        };
        var stored = (_layout.Columns ?? []).Where(c => c?.Key != null)
            .DistinctBy(c => c.Key).OrderBy(c => c.Order).ToList();
        DataGridColumn? ColumnFor(ColumnLayout col) => Machines.Columns.FirstOrDefault(c => c.SortMemberPath == col.Key);
        int index = 0;
        foreach (var state in stored)
        {
            if (ColumnFor(state) is not { } column) continue;
            column.DisplayIndex = index++;
            if (state.Visible is bool visible && state.Key != nameof(VmRow.Name)) _columnChoices[state.Key] = visible;
            if (state.Width is >= 0.05 and < 16000)
                column.Width = new DataGridLength(state.Width, state.Star ? DataGridLengthUnitType.Star : DataGridLengthUnitType.Pixel);
        }
        foreach (var state in stored.Where(c => c.Direction.HasValue).OrderBy(c => c.SortIndex))
        {
            if (ColumnFor(state) is not { } column || !Enum.IsDefined(state.Direction!.Value)) continue;
            _view.SortDescriptions.Add(new SortDescription(state.Key, state.Direction.Value));
            column.SortDirection = state.Direction;
        }
    }

    // Auto widths have Value == 1 regardless of the measured header and cell content.
    private static double SavedWidth(DataGridLength width, double actualWidth) =>
        width.IsStar || width.IsAbsolute ? width.Value : actualWidth;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _skipLayoutSave) return;
        var normal = RestoreBounds;
        var columns = Machines.Columns.Select(c => new ColumnLayout(c.SortMemberPath, c.DisplayIndex, SavedWidth(c.Width, c.ActualWidth),
            c.Width.IsStar, _columnChoices.TryGetValue(c.SortMemberPath, out bool visible) ? visible : null,
            c.SortDirection, _view.SortDescriptions.ToList().FindIndex(sort => sort.PropertyName == c.SortMemberPath))).ToArray();
        var next = new LayoutState(_normalX, _normalY, normal.IsEmpty ? Width : normal.Width,
            normal.IsEmpty ? Height : normal.Height, _maximized, NavigationMenu.IsChecked,
            NavigationMenu.IsChecked ? NavigatorColumn.Width.Value : _navigatorWidth,
            _detailsVisible ? DetailRow.Height.Value : _detailHeight, Selected?.Id ?? _preferredId, columns);
        try { Disk.Write(LayoutPath, next); }
        catch (Exception ex) when (ex is VmException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, "창과 열 배치를 저장할 수 없습니다. 설정 폴더의 권한을 확인하세요.",
                "창 배치", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void NavigationClick(object sender, RoutedEventArgs e) => SetNavigation(NavigationMenu.IsChecked);

    private void SetNavigation(bool visible, bool restoring = false)
    {
        if (!restoring && !visible && NavigatorColumn.Width.Value >= 145) _navigatorWidth = NavigatorColumn.Width.Value;
        NavigatorColumn.MinWidth = visible ? 145 : 0;
        NavigatorColumn.Width = new GridLength(visible ? _navigatorWidth : 0);
        Navigation.Visibility = NavigationGrip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        NavigationMenu.IsChecked = visible;
    }

    private void SetDetailVisible(bool visible)
    {
        if (_detailsVisible == visible) return;
        _detailsVisible = visible;
        if (!visible) _detailHeight = DetailRow.Height.Value;
        DetailRow.MinHeight = visible ? 145 : 0;
        DetailRow.Height = new GridLength(visible ? _detailHeight : 0);
        DetailGrip.Visibility = DetailPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TableResized(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) AdjustColumns();
        // Reducing the list height can leave only a sliver of the keyboard selection visible.
        // Leave the scroll position alone on refresh and while working in another pane.
        if (e.NewSize.Height < e.PreviousSize.Height && Machines.IsKeyboardFocusWithin &&
            Machines.SelectedItem is VmRow selected)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (IsVisible && Machines.IsKeyboardFocusWithin && ReferenceEquals(selected, Machines.SelectedItem))
                    Machines.ScrollIntoView(selected);
            }, DispatcherPriority.Loaded);
        }
    }

    private void AdjustColumns()
    {
        // Respect user choices, and automatically fit the less essential columns when space is tight.
        var show = Machines.Columns.Where(c => _columnChoices.GetValueOrDefault(c.SortMemberPath, true)).ToList();
        double needed = show.Sum(c => c.Width.IsAbsolute ? Math.Max(c.MinWidth, c.Width.Value) : c.MinWidth);
        foreach (var key in new[] { nameof(VmRow.Recent), nameof(VmRow.Current), nameof(VmRow.Checked), nameof(VmRow.Os) })
        {
            if (needed <= Machines.ActualWidth - 24) break;
            if (_columnChoices.ContainsKey(key)) continue;
            var column = show.First(c => c.SortMemberPath == key);
            show.Remove(column);
            needed -= column.Width.IsAbsolute ? Math.Max(column.MinWidth, column.Width.Value) : column.MinWidth;
        }
        foreach (var column in Machines.Columns)
            column.Visibility = show.Contains(column) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateColumns(ItemsControl menu)
    {
        menu.Items.Clear();
        foreach (var column in Machines.Columns.OrderBy(c => c.DisplayIndex))
        {
            var choice = new MenuItem
            {
                Header = column.Header, Tag = column, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible,
                IsEnabled = column.SortMemberPath != nameof(VmRow.Name), StaysOpenOnClick = true
            };
            choice.Click += (_, _) =>
            {
                _columnChoices[column.SortMemberPath] = choice.IsChecked;
                column.Visibility = choice.IsChecked ? Visibility.Visible : Visibility.Collapsed;
            };
            menu.Items.Add(choice);
        }
        menu.Items.Add(new Separator());
        var reset = new MenuItem { Header = "기본 열 구성 복원" };
        reset.Click += (_, _) =>
        {
            _columnChoices.Clear();
            _view.SortDescriptions.Clear();
            for (int i = 0; i < Machines.Columns.Count; i++)
            {
                var column = Machines.Columns[i];
                column.DisplayIndex = i;
                column.SortDirection = null;
                column.Width = _initialWidths[i];
            }
            AdjustColumns();
        };
        menu.Items.Add(reset);
    }

    private void ColumnsOpening(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != ColumnMenu) return;
        foreach (var choice in ColumnMenu.Items.OfType<MenuItem>())
            if (choice.Tag is DataGridColumn column) choice.IsChecked = column.Visibility == Visibility.Visible;
    }

    private void ColumnsClick(object sender, RoutedEventArgs e) => OpenColumns(ColumnButton, PlacementMode.Bottom);

    private void OpenColumns(UIElement target, PlacementMode placement)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = placement };
        PopulateColumns(menu);
        menu.IsOpen = true;
    }

    // Positions use virtual-desktop pixels, but dimensions remain WPF device-independent units.
    // This keeps the normal bounds on the intended monitor across mixed scale factors.
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public ScreenRect Bounds, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out ScreenRect rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref ScreenRect rect, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _windowHandle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_windowHandle)?.AddHook(DisplayChanged);
        ClampToMonitor(restoring: true);
        LocationChanged += (_, _) => RememberPosition();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) _maximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal) Dispatcher.InvokeAsync(() => ClampToMonitor(false), DispatcherPriority.Loaded);
        };
        ContentRendered += (_, _) => { ClampToMonitor(false); RememberPosition(); };
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => ClampToMonitor(false), DispatcherPriority.Loaded);
        if (_layout.Maximized) WindowState = WindowState.Maximized;
    }

    private nint DisplayChanged(nint hwnd, int message, nint wparam, nint lparam, ref bool handled)
    {
        const int displayChange = 0x007e, settingsChange = 0x001a, setWorkArea = 0x002f;
        if (message == displayChange || message == settingsChange && wparam == setWorkArea)
            Dispatcher.InvokeAsync(() => ClampToMonitor(false), DispatcherPriority.Loaded);
        return 0;
    }

    private void RememberPosition()
    {
        if (!IsVisible || WindowState != WindowState.Normal || !GetWindowRect(_windowHandle, out var rect)) return;
        _normalX = rect.Left;
        _normalY = rect.Top;
    }

    private void ClampToMonitor(bool restoring)
    {
        if ((!restoring && !IsVisible) || WindowState != WindowState.Normal ||
            !GetWindowRect(_windowHandle, out var rect)) return;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return;
        var target = rect;
        if (restoring && _normalX is > -100000 and < 100000 && _normalY is > -100000 and < 100000)
        {
            target.Left = _normalX.Value;
            target.Top = _normalY.Value;
            target.Right = target.Left + width;
            target.Bottom = target.Top + height;
        }
        const uint nearest = 2, noZOrder = 4, noActivate = 16;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromRect(ref target, nearest), ref info)) return;
        if (target.Fit(info.Work, out var fit) && !fit.Equals(rect))
            SetWindowPos(_windowHandle, 0, fit.Left, fit.Top, fit.Right - fit.Left, fit.Bottom - fit.Top, noZOrder | noActivate);
    }
}
