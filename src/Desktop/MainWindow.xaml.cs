using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DK.Vm.Desktop;

public partial class MainWindow : Window
{
    public static readonly RoutedUICommand ActionCommand = new("가상 머신 작업", nameof(ActionCommand), typeof(MainWindow));

    // Each batch updates the view once, including sort and filter changes.
    private readonly List<VmRow> _rows = [];
    private readonly ICollectionView _view;
    private readonly HashSet<(string, string?)> _executing = [];
    private (string Id, string Group, string Name)[] _nodes = [];
    private string? _preferredId, _currentId, _currentVmx, _group;
    private string _query = "";
    private bool _favorites, _updating = true;
    private int _active, _revision, _imageRevision;

    public Profile? Selected => (Machines.SelectedItem as VmRow)?.Value;

    public MainWindow()
    {
        InitializeComponent();
        CommandBindings.Add(new CommandBinding(ActionCommand, RunAction, CanRun));
        MakeToolbar();
        foreach (var button in new[] { CaptureButton, DeployButton, LaunchButton, CollectButton, SnapshotsButton })
            SetAvailabilityHint(button, button.CommandParameter as string);
        foreach (var item in VmCommands.Items.OfType<MenuItem>())
            SetAvailabilityHint(item, item.CommandParameter as string);
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = MatchesFilter;
        Machines.ItemsSource = _view;
        Machines.ContextMenuOpening += ListContextOpening;
        Machines.ContextMenu = MakeRowMenu();
        PopulateColumns(ColumnMenu);
        LoadLayout();
        _updating = false;
        UpdatePanels();
        UpdateAvailability();
    }

    // Measure only when the user requests a tip. A duplicate over a fully visible cell
    // obscures the next row. Keep extra context and the full text of truncated values.
    private static bool RepeatsVisibleText(TextBlock label)
    {
        if (label.ToolTip is not string tip || tip != label.Text || label.ActualWidth <= 0) return false;
        var full = new TextBlock
        {
            Text = label.Text, FontFamily = label.FontFamily, FontSize = label.FontSize,
            FontStyle = label.FontStyle, FontWeight = label.FontWeight, FontStretch = label.FontStretch,
            FlowDirection = label.FlowDirection, Language = label.Language, Padding = label.Padding,
            UseLayoutRounding = label.UseLayoutRounding
        };
        TextOptions.SetTextFormattingMode(full, TextOptions.GetTextFormattingMode(label));
        VisualTreeHelper.SetRootDpi(full, VisualTreeHelper.GetDpi(label));
        full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return full.DesiredSize.Width <= label.ActualWidth;
    }

    private void TextTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is TextBlock label && RepeatsVisibleText(label)) e.Handled = true;
    }

    private void MakeToolbar()
    {
        var compact = new List<TextBlock>();
        void Divider()
        {
            var rule = new Border { Height = 19, Width = 1, Margin = new Thickness(5, 0, 5, 0) };
            rule.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
            CommandStrip.Children.Add(rule);
        }

        void Add(string label, string icon, string action, string? hint = null, bool iconOnly = false)
        {
            var content = new StackPanel { Style = (Style)FindResource("ToolbarContent") };
            content.Children.Add(new TextBlock { Style = (Style)FindResource("Glyph"), Text = icon });
            if (!iconOnly)
            {
                var text = new TextBlock { Text = label, Margin = new Thickness(6, 0, 0, 0) };
                content.Children.Add(text);
                if (action is "import" or "add" or "suspend" or "capture" or "check" or "refresh") compact.Add(text);
            }
            var button = new Button
            {
                Content = content, Command = ActionCommand, CommandParameter = action,
                ToolTip = hint ?? label, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
                Padding = new Thickness(8, 5, 8, 5)
            };
            ToolTipService.SetShowOnDisabled(button, true);
            SetAvailabilityHint(button, action);
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, "Toolbar_" + action);
            CommandStrip.Children.Add(button);
        }

        Add("탐색 창", "\uE700", "navigation", "탐색 창 접기 또는 펼치기", true);
        Add("VM 등록", "\uE710", "add");
        Add("가져오기", "\uE8B5", "import", "기존 CodexVM 설정 가져오기");
        Divider();
        Add("시작", "\uE768", "start", "선택한 VM 시작 또는 재개");
        Add("일시 중지", "\uE769", "suspend", "선택한 VM의 실행 상태를 보존하고 일시 중지");
        Add("정상 종료", "\uE7E8", "stop", "게스트 운영체제 정상 종료");
        Divider();
        Add("빠른 실행", "\uE8E5", "quick", "EXE, ZIP 또는 빌드 폴더를 선택하거나 VM에 끌어 놓으세요.");
        Add("화면 보기", "\uE7F4", "preview", "게스트 화면 미리보기, 자동 갱신 및 비교");
        Add("연결 검사", "\uE71B", "check", "VMware Tools, 게스트 인증 및 대화형 세션 확인");
        Add("화면 캡처", "\uE722", "capture");
        Add("새로 고침", "\uE72C", "refresh", "목록 새로 고침 (F5)");
        Divider();
        Add("개발 설정", "\uE713", "development", "기본 VM, Codex 연동 및 자동 시작 설정");
        CommandStrip.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged)
                foreach (var text in compact)
                    text.Visibility = e.NewSize.Width < 1120 ? Visibility.Collapsed : Visibility.Visible;
        };
    }

    private ContextMenu MakeRowMenu()
    {
        var menu = new ContextMenu();
        void Add(string title, string action, string keys = "")
        {
            var item = new MenuItem
            {
                Header = title, Command = ActionCommand, CommandParameter = action, CommandTarget = this,
                InputGestureText = keys
            };
            SetAvailabilityHint(item, action);
            menu.Items.Add(item);
        }
        Add("상세 정보", "details", "Enter");
        Add("빠른 실행...", "quick");
        Add("테스트 준비", "prepare");
        Add("화면 보기...", "preview");
        Add("연결 검사", "check");
        Add("화면 캡처", "capture");
        Add("작업 기록...", "history");
        menu.Items.Add(new Separator());
        Add("시작 또는 재개", "start");
        Add("일시 중지...", "suspend");
        Add("정상 종료...", "stop");
        menu.Items.Add(new Separator());
        Add("이름 변경...", "rename", "F2");
        Add("즐겨찾기에 추가", "favorite");
        Add("속성...", "edit");
        menu.Items.Add(new Separator());
        Add("목록에서 등록 해제", "remove", "Delete");
        menu.Opened += (_, _) =>
        {
            foreach (var item in menu.Items.OfType<MenuItem>())
                if (item.CommandParameter is "favorite") item.Header = FavoriteMenu.Header;
        };
        return menu;
    }

    private bool Available(string? action) => action switch
    {
        "start" or "stop" or "suspend" => CanPower(action),
        "capture" or "deploy" or "launch" or "collect" or "snapshots" =>
            Db.Mock || VMwareBackend.Enabled(action == "capture" ? "screenshot" : action),
        "preview" => Db.Mock || VMwareBackend.Enabled("screenshot"),
        "quick" => Db.Mock || Selected?.FromCodex == true && VMwareBackend.Enabled("deploy") && VMwareBackend.Enabled("launch"),
        "prepare" => Db.Mock || Selected?.FromCodex == true,
        "prune" => Selected?.Development != null,
        _ => true
    };

    private bool CanPower(string action)
    {
        if (Selected is not { } vm) return false;
        if (!Db.Mock && (!vm.FromCodex || !VMwareBackend.Enabled(action))) return false;
        if (vm.State.Power == Power.Unknown) return !Db.Mock;
        return action == "start" ? vm.State.Power is Power.Stopped or Power.Suspended
            : vm.State.Power == Power.Running;
    }

    private void SetAvailabilityHint(FrameworkElement control, string? action)
    {
        if (action is "quick" or "prepare")
        {
            if (!Db.Mock)
            {
                control.ToolTip = (action == "quick" ? "EXE, ZIP 또는 빌드 폴더를 선택하거나 VM에 놓으세요." : "VM을 시작하고 연결 상태를 확인합니다.") +
                    "\nCodexVM에서 가져온 VM만 지원합니다.";
                ToolTipService.SetShowOnDisabled(control, true);
            }
            return;
        }
        if (action is "start" or "stop" or "suspend")
        {
            string label = action switch { "start" => "시작 또는 재개", "stop" => "정상 종료", _ => "일시 중지" };
            string Explain()
            {
                if (Selected is not { } vm) return $"{label} · 가상 머신을 선택하세요.";
                if (pending.ContainsKey(vm.Id)) return $"{label} · 진행 중인 작업을 먼저 마치세요.";
                if (!Db.Mock && !vm.FromCodex) return $"{label} · CodexVM에서 가져온 VM만 지원합니다.";
                if (!Db.Mock && !VMwareBackend.Enabled(action)) return $"{label} · 이 빌드에서 사용할 수 없습니다.";
                if (vm.State.Power == Power.Unknown)
                    return Db.Mock ? "연결 검사에서 모의 VM 상태를 확인하세요." : $"{label} 전에 실제 전원을 확인합니다.";
                if (!CanPower(action))
                    return action == "start" ? "이미 실행 중입니다." : $"{label} · 실행 중인 VM만 선택할 수 있습니다.";
                return $"{vm.Name} · {label}";
            }
            control.ToolTip = label;
            ToolTipService.SetShowOnDisabled(control, true);
            control.ToolTipOpening += (_, _) => control.ToolTip = Explain();
            return;
        }
        if (Available(action)) return;
        const string reason = "지정한 게스트에서 검증을 마치면 실제 VM에 사용할 수 있습니다.";
        control.ToolTip = reason;
        ToolTipService.SetShowOnDisabled(control, true);
        AutomationProperties.SetHelpText(control, reason);
    }

    private void DetailTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && e.OriginalSource == DetailTabs) UpdateAvailability();
    }

    private void UpdateAvailability()
    {
        Button[] actions = DetailTabs.SelectedIndex switch
        {
            1 => [CaptureButton], 2 => [DeployButton],
            3 => [LaunchButton, CollectButton], 4 => [SnapshotsButton], _ => []
        };
        var inactive = actions.Where(b => !Available(b.CommandParameter as string))
            .Select(b => b.Content.ToString()!.TrimEnd('.')).ToList();
        UnavailableNote.Visibility = inactive.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UnavailableNote.Text = $"{string.Join(", ", inactive)} · 지정 게스트에서 검증 전까지 실제 VM에 사용할 수 없습니다.";
    }

    private void CanRun(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.Parameter is not string action) return;
        var id = Selected?.Id;
        bool free = id != null && !pending.ContainsKey(id);
        e.CanExecute = action switch
        {
            "development" => id != null && pending.Count == 0,
            "cancel" => !closePending && id != null && pending.TryGetValue(id, out var task) && !task.IsCancellationRequested,
            "details" or "history" => id != null,
            "ai" => id == null || free,
            "add" or "import" or "refresh" or "navigation" or "settings" or "projectVm" or "help" => true,
            _ => free && Available(action)
        } && !_executing.Contains((action, id));
        e.Handled = true;
    }

    private async void RunAction(object sender, ExecutedRoutedEventArgs e)
    {
        e.Handled = true;
        if (e.Parameter is not string action || !Available(action)) return;
        var target = Selected;
        switch (action)
        {
            case "navigation": SetNavigation(!NavigationMenu.IsChecked); return;
            case "details":
                if (target == null) return;
                DetailTabs.SelectedIndex = 0;
                DetailTabs.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                return;
        }
        if (!_executing.Add((action, target?.Id))) return;
        CommandManager.InvalidateRequerySuggested();
        try { await ExecuteAsync(action, target); }
        finally
        {
            _executing.Remove((action, target?.Id));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void InvokeAction(string name)
    {
        if (ActionCommand.CanExecute(name, this)) ActionCommand.Execute(name, this);
    }

    public void Report(string status, int active, string mcp)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => Report(status, active, mcp)); return; }
        _active = active;
        JobCount.Text = $"진행 중 {active}건";
        Activity.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCancelButton();
        McpStatus.Text = mcp;
        Notice.Text = status;
        CommandManager.InvalidateRequerySuggested();
    }

    private sealed record CancelTarget(string Id, string Caption, CancellationTokenSource Source);
    private CancelTarget[] _cancelTargets = [];

    private void UpdateCancelButton()
    {
        string Caption(string id)
        {
            var vm = _rows.FirstOrDefault(row => row.Value.Id == id)?.Value;
            if (vm == null) return id;
            return _rows.Any(row => row.Value.Id != id && row.Value.Name == vm.Name)
                ? $"{vm.Name} · {vm.Vmx}" : vm.Name;
        }

        var next = pending.Where(item => !item.Value.IsCancellationRequested)
            .Select(item => new CancelTarget(item.Key, Caption(item.Key), item.Value)).ToArray();
        // A menu button must not turn into a direct cancel between press and release.
        bool changedDuringPress = CancelJob.IsPressed && !_cancelTargets.SequenceEqual(next);
        _cancelTargets = next;
        CancelJob.IsEnabled = !changedDuringPress && !closePending && _cancelTargets.Length > 0;
        if (changedDuringPress) Dispatcher.InvokeAsync(UpdateCancelButton, DispatcherPriority.Background);
        CancelLabel.Text = _cancelTargets.Length switch
        {
            0 => pending.Count == 0 ? "취소" : "취소 중…",
            1 => $"취소 · {_cancelTargets[0].Caption}",
            _ => "취소 대상 선택…"
        };
        var hint = _cancelTargets.Length switch
        {
            0 => "취소할 수 있는 작업이 없습니다.",
            1 => $"{_cancelTargets[0].Caption} 작업 취소",
            _ => "작업을 취소할 VM 선택"
        };
        CancelJob.ToolTip = hint;
        AutomationProperties.SetName(CancelJob, hint);
    }

    private void CancelJobClick(object sender, RoutedEventArgs e)
    {
        if (!CancelJob.IsEnabled) return;
        if (_cancelTargets is [var only]) CancelPending(only.Id, only.Source);
        else if (_cancelTargets.Length > 1) BuildCancelMenu().IsOpen = true;
    }

    private ContextMenu BuildCancelMenu()
    {
        var menu = new ContextMenu { PlacementTarget = CancelJob, Placement = PlacementMode.Top };
        foreach (var target in _cancelTargets)
        {
            var hint = $"{target.Caption} 작업 취소";
            var item = new MenuItem
            {
                Header = new TextBlock { Text = target.Caption, MaxWidth = 330, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = hint
            };
            AutomationProperties.SetName(item, hint);
            item.Click += (_, _) => CancelPending(target.Id, target.Source);
            menu.Items.Add(item);
        }
        return menu;
    }

    public void SetProfiles(IReadOnlyList<Profile> profiles, string? selectId = null)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => SetProfiles(profiles, selectId)); return; }
        // A job may finish after the user has moved to another VM.
        if (selectId != null && pending.ContainsKey(selectId) && Selected?.Id != selectId) selectId = null;
        var desired = selectId ?? Selected?.Id ?? _preferredId;
        var old = _rows.ToDictionary(x => x.Value.Id);
        var incoming = profiles.Select(p => p.Id).ToHashSet();
        _updating = true;
        try
        {
            _rows.RemoveAll(x => !incoming.Contains(x.Value.Id));
            foreach (var p in profiles)
            {
                if (old.TryGetValue(p.Id, out var row)) row.Update(p);
                else _rows.Add(new VmRow(p));
            }
            SyncTree();
            if (selectId != null && !old.ContainsKey(selectId)) ClearFilters();
            if (_preferredId != null && !incoming.Contains(_preferredId)) _preferredId = null;
            if (selectId != null) _preferredId = selectId;
            UpdateView(desired, preserveOffset: _currentId != null && (selectId == null || selectId == _currentId));
        }
        finally { _updating = false; }
    }

    private void SyncTree()
    {
        var nodes = _rows.Select(r => (r.Value.Id, r.Group, r.Name)).ToArray();
        if (_nodes.SequenceEqual(nodes)) return;
        _nodes = nodes;
        var folded = Library.Items.OfType<TreeViewItem>().Where(t => t.HasItems && !t.IsExpanded)
            .Select(t => t.Tag as string).ToHashSet();
        while (Library.Items.Count > 2) Library.Items.RemoveAt(Library.Items.Count - 1);
        if (_group != null && !_rows.Any(r => r.Group == _group)) _group = null;
        if (_group == null) (_favorites ? FavoritesNode : AllNode).IsSelected = true;
        var rowMenu = MakeRowMenu();
        foreach (var group in _rows.GroupBy(r => r.Group).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var header = new DockPanel { ToolTip = group.Key };
            header.SetResourceReference(MaxWidthProperty, "GroupWidth");
            header.Children.Add(new TextBlock { Text = "\uE8B7", Style = (Style)FindResource("Glyph"), Margin = new Thickness(0, 0, 8, 0) });
            header.Children.Add(new TextBlock { Text = group.Key, Style = (Style)FindResource("OneLine") });
            var parent = new TreeViewItem { Header = header, Tag = group.Key, IsExpanded = !folded.Contains(group.Key) };
            AutomationProperties.SetName(parent, group.Key);
            Library.Items.Add(parent);
            if (_group == group.Key) parent.IsSelected = true;
            foreach (var row in group.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var node = new TreeViewItem
                {
                    Header = row, HeaderTemplate = (DataTemplate)FindResource("VmNode"),
                    Tag = row, ContextMenu = rowMenu
                };
                AutomationProperties.SetName(node, row.Name);
                parent.Items.Add(node);
            }
        }
    }

    private bool MatchesFilter(object obj)
    {
        if (obj is not VmRow row || _favorites && !row.Favorite || _group != null && _group != row.Group ||
            !row.Matches(_query)) return false;
        return StateFilter.SelectedIndex switch
        {
            1 => row.State == Power.Running, 2 => row.State == Power.Stopped,
            3 => row.State == Power.Suspended, 4 => row.State == Power.Unknown,
            5 => row.Issue != null, 6 => row.Value.Ai != Access.None,
            _ => true
        };
    }

    private void UpdateView(string? desired, bool preserveOffset)
    {
        int revision = ++_revision;
        var scroll = FindChild<ScrollViewer>(Machines);
        var x = scroll?.HorizontalOffset ?? 0;
        var y = scroll?.VerticalOffset ?? 0;
        _query = Search.Text.Trim();
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _view.Refresh();
        var next = _view.Cast<VmRow>().FirstOrDefault(r => r.Value.Id == desired)
                   ?? _view.Cast<VmRow>().FirstOrDefault();
        Machines.SelectedItem = next;
        if (next != null && _preferredId == null) _preferredId = next.Value.Id;
        UpdatePanels();
        Dispatcher.InvokeAsync(() =>
        {
            if (revision != _revision || !IsVisible || !ReferenceEquals(Machines.SelectedItem, next)) return;
            if (preserveOffset && scroll != null)
            {
                scroll.ScrollToHorizontalOffset(x);
                scroll.ScrollToVerticalOffset(y);
            }
            else if (next != null) Machines.ScrollIntoView(next);
        }, DispatcherPriority.Loaded);
    }

    private void UpdatePanels()
    {
        var selected = Selected;
        if (_currentId != selected?.Id || _currentVmx != selected?.Vmx)
        {
            _currentVmx = selected?.Vmx;
            _currentId = selected?.Id;
            ProgressLink.Visibility = Visibility.Collapsed;
            _ = ReadProgressAsync();
            _imageRevision++;
            CaptureImage.Source = null;
            CaptureTime.Text = "캡처한 화면이 없습니다.";
        }
        bool empty = _rows.Count == 0;
        Counts.Text = $"등록 {_rows.Count}대   실행 중 {_rows.Count(r => r.State == Power.Running)}대";
        ScopeTitle.Text = (_favorites ? "즐겨찾기" : _group ?? "전체 가상 머신") + $"   {Machines.Items.Count}";
        Blank.Visibility = Machines.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BlankText.Text = empty ? "등록된 가상 머신이 없습니다." : "조건에 맞는 가상 머신이 없습니다.";
        RegisterControls.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ResetFilters.Visibility = !empty ? Visibility.Visible : Visibility.Collapsed;
        FavoriteMenu.Header = selected?.Favorite == true ? "즐겨찾기에서 제거" : "즐겨찾기에 추가";
        SetDetailVisible(selected != null);
        CommandManager.InvalidateRequerySuggested();
    }

    private void RowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (Selected != null) _preferredId = Selected.Id;
        if (Library.SelectedItem is TreeViewItem { Tag: VmRow treeRow } && treeRow.Value.Id != Selected?.Id)
        {
            _updating = true;
            AllNode.IsSelected = true;
            _updating = false;
        }
        UpdatePanels();
    }

    private void NodeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_updating || e.NewValue is not TreeViewItem node) return;
        _updating = true;
        try
        {
            _favorites = node == FavoritesNode;
            _group = node.Tag as string;
            if (node.Tag is VmRow row)
            {
                Search.Clear();
                StateFilter.SelectedIndex = 0;
                _preferredId = row.Value.Id;
            }
            UpdateView(_preferredId, false);
        }
        finally { _updating = false; }
    }

    private void ClearFilters()
    {
        _favorites = false;
        _group = null;
        Search.Clear();
        StateFilter.SelectedIndex = 0;
        AllNode.IsSelected = true;
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        _updating = true;
        try
        {
            if (Library.SelectedItem is TreeViewItem { Tag: VmRow }) AllNode.IsSelected = true;
            UpdateView(_preferredId, false);
        }
        finally { _updating = false; }
    }

    private void ResetFilterClick(object sender, RoutedEventArgs e)
    {
        _updating = true;
        try { ClearFilters(); UpdateView(_preferredId, false); }
        finally { _updating = false; }
    }

    private void ListContextOpening(object sender, ContextMenuEventArgs e)
    {
        var item = e.OriginalSource as DependencyObject;
        if (ParentOf<DataGridColumnHeader>(item) != null)
        {
            e.Handled = true;
            OpenColumns(Machines, PlacementMode.MousePoint);
        }
        else if (e.CursorLeft >= 0 && ParentOf<DataGridRow>(item) == null) e.Handled = true;
    }

    private void TreeRightClick(object sender, MouseButtonEventArgs e)
    {
        if (ParentOf<TreeViewItem>(e.OriginalSource as DependencyObject) is { } item) item.IsSelected = true;
    }

    private void RowRightClick(object sender, MouseButtonEventArgs e)
    {
        if (ParentOf<DataGridRow>(e.OriginalSource as DependencyObject) is { } row) Machines.SelectedItem = row.Item;
    }

    private void RowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || ParentOf<DataGridRow>(e.OriginalSource as DependencyObject) == null) return;
        InvokeAction("details");
        e.Handled = true;
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || StateFilter.IsDropDownOpen) return;
        if (e.KeyboardDevice.Modifiers == ModifierKeys.Control && e.Key == Key.F)
            SearchClick(sender, e);
        else if (e.KeyboardDevice.Modifiers != ModifierKeys.None) return;
        else if (e.Key == Key.F5) InvokeAction("refresh");
        else if (e.Key == Key.F1) InvokeAction("help");
        else if (e.Key == Key.Escape) HandleEscape(e.IsRepeat, Machines.IsKeyboardFocusWithin);
        else if (Search.IsKeyboardFocusWithin && e.Key == Key.Enter) FocusSelected();
        else if (e.OriginalSource == Machines || ParentOf<DataGridRow>(e.OriginalSource as DependencyObject) != null ||
                 Library.IsKeyboardFocusWithin && Library.SelectedItem is TreeViewItem { Tag: VmRow })
        {
            string? cmd = e.Key switch { Key.F2 => "rename", Key.Delete => "remove", Key.Enter => "details", _ => null };
            if (cmd == null) return;
            if (!e.IsRepeat) InvokeAction(cmd);
        }
        else return;
        e.Handled = true;
    }

    private void HandleEscape(bool repeat, bool tableFocused)
    {
        if (repeat) return;
        if (Search.Text.Length > 0) Search.Clear();
        else if (StateFilter.SelectedIndex != 0) StateFilter.SelectedIndex = 0;
        else if (DetailTabs.SelectedIndex != 0) DetailTabs.SelectedIndex = 0;
        else if (tableFocused && _active > 0)
        {
            InvokeAction("cancel");
            return;
        }
        FocusSelected();
    }

    private void FocusSelected()
    {
        if (Machines.SelectedItem == null) return;
        Machines.CurrentCell = new DataGridCellInfo(Machines.SelectedItem, Machines.Columns[0]);
        Machines.ScrollIntoView(Machines.SelectedItem, Machines.Columns[0]);
        Machines.Focus();
    }

    private void SearchClick(object sender, RoutedEventArgs e) { Search.Focus(); Search.SelectAll(); }
    private void ExitClick(object sender, RoutedEventArgs e) => Close();

    public void ShowCapture(string path)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => ShowCapture(path)); return; }
        if (Selected == null) return;
        _ = ReadCaptureAsync(path, ++_imageRevision);
    }

    private async Task ReadCaptureAsync(string path, int revision)
    {
        CaptureImage.Source = null;
        CaptureTime.Text = "화면을 읽는 중...";
        DetailTabs.SelectedItem = ScreenTab;
        try
        {
            var (bitmap, timestamp) = await Task.Run(() =>
            {
                using var file = File.OpenRead(LocalPath.Plain(path));
                var source = new BitmapImage();
                source.BeginInit();
                source.CacheOption = BitmapCacheOption.OnLoad;
                source.StreamSource = file;
                source.EndInit();
                source.Freeze();
                return (source, File.GetLastWriteTime(path));
            });
            if (revision != _imageRevision) return;
            CaptureImage.Source = bitmap;
            CaptureTime.Text = $"캡처 시각  {timestamp:yyyy-MM-dd HH:mm:ss}";
            CommandManager.InvalidateRequerySuggested();
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException or UnauthorizedAccessException
                                   or ArgumentException or InvalidOperationException or VmException
                                   or System.Runtime.InteropServices.COMException)
        {
            if (revision == _imageRevision) CaptureTime.Text = "캡처 파일을 열 수 없습니다.";
        }
    }


    private static T? ParentOf<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
