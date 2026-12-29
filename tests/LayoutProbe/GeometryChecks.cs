using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DK.Vm.Desktop;

internal static class GeometryChecks
{
    // Layout rounding and the shared edge between neighboring controls are allowed.
    private const double Tolerance = 2.0;
    private sealed record Box(FrameworkElement Control, Rect Bounds, string Id);

    internal static void Run(Border root, Sample result)
    {
        var buttonBoxes = new List<Box>();
        var peers = new Dictionary<DependencyObject, List<Box>>();
        var names = new HashSet<string>();
        int index = 0;
        foreach (var element in VisibleTree(root))
        {
            index++;
            if (element.RenderSize.Width > 0 && element.RenderSize.Height > 0)
            {
                if (element.Name.Length > 0) names.Add(element.Name);
                if (element is DataGridRow) result.VisibleRows++;
            }
            bool interactive = element is Button or CheckBox or RadioButton or ComboBox or TabItem;
            bool text = element is TextBlock t && !string.IsNullOrWhiteSpace(t.Text)
                && !t.FontFamily.Source.Contains("Icons", StringComparison.OrdinalIgnoreCase);
            if (!interactive && !text) continue;
            var full = Bounds(element, root, new Rect(element.RenderSize));
            if (ExcludedByScroll(element, root, full))
            {
                result.ScrollExclusions++;
                continue;
            }
            string label = element.Name.Length != 0 ? element.Name : AutomationProperties.GetAutomationId(element);
            if (string.IsNullOrEmpty(label)) label = element.GetType().Name + "-" + index;
            var visible = VisibleBounds(element, root, full);
            double w = visible.IsEmpty ? 0 : visible.Width;
            double h = visible.IsEmpty ? 0 : visible.Height;
            var box = new Box(element, full, label);
            if (interactive)
            {
                result.ButtonCount++;
                if (w < 1 || h < 1 || w + Tolerance < full.Width || h + Tolerance < full.Height)
                    result.Findings.Add(new("control-clip", label, Vector(full), SizeVector(w, h)));
                buttonBoxes.Add(box);
            }
            if (text)
            {
                result.LabelCount++;
                InspectText((TextBlock)element, box, w, h, result);
            }
            // Compare direct siblings to avoid reporting a button and its own caption as overlapping.
            if (VisualTreeHelper.GetParent(element) is Panel panel)
            {
                if (!peers.TryGetValue(panel, out var list)) peers[panel] = list = [];
                list.Add(box);
            }
        }
        CheckOverlap(buttonBoxes, true, result);
        foreach (var siblings in peers.Values) CheckOverlap(siblings, false, result);
        string[] required = result.Scene switch
        {
            "main" or "main-min" => ["Machines", "Library", "Search", "StateFilter", "CommandStrip", "DetailTabs", "Notice"],
            "register" => ["VmPath", "VmName", "Next", "CloseButton"],
            "auth" => ["GuestRoot", "Encrypted", "Feedback", "Back", "Next"],
            "review" => ["AuthState", "Test", "Summary", "Next"],
            "projects" => ["ProjectList", "ProjectName", "OutputFolder", "Next"],
            "ai" => ["Read", "SaveAccess", "EligibleTools", "Subject"],
            "history" => ["Records", "RefreshButton", "CloseButton", "PruneButton", "Details"],
            "development" => ["Machines", "Allow", "Register", "Preview", "Save", "Cancel"],
            "quick" => ["Subject", "PickFile", "PickFolder", "Apps", "Run", "Feedback"],
            "viewer" => ["Refresh", "Interval", "Zoom", "Compare", "Save", "Expand", "CurrentImage"],
            _ => throw new InvalidOperationException()
        };
        foreach (string id in required)
            if (!names.Contains(id)) result.Findings.Add(new("missing", id, []));
        if (result.Scene is "main" or "main-min" or "history" && result.VisibleRows == 0)
            result.Findings.Add(new("rows-missing", "DataGrid", []));
        if (result.ButtonCount == 0 || result.LabelCount == 0) throw new InvalidDataException();
    }

    private static IEnumerable<FrameworkElement> VisibleTree(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            // An off-screen tree is not attached to a presentation source. IsVisible is always false.
            if (child is UIElement ui && (ui.Visibility != Visibility.Visible || ui.Opacity == 0)) continue;
            if (child is FrameworkElement fe) yield return fe;
            foreach (var nested in VisibleTree(child)) yield return nested;
        }
    }

    private static Rect Bounds(Visual item, Visual root, Rect local) =>
        ReferenceEquals(item, root) ? local : item.TransformToAncestor(root).TransformBounds(local);

    private static bool ExcludedByScroll(Visual item, Visual root, Rect rect)
    {
        for (Visual? p = item; p != null && p != root; p = VisualTreeHelper.GetParent(p) as Visual)
        {
            if (p is not ScrollContentPresenter { TemplatedParent: ScrollViewer scroll } presenter) continue;
            var viewport = Bounds(presenter, root, new Rect(presenter.RenderSize));
            if (scroll.ScrollableHeight > 0 && scroll.VerticalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible &&
                (rect.Top < viewport.Top - Tolerance || rect.Bottom > viewport.Bottom + Tolerance)) return true;
            if (scroll.ScrollableWidth > 0 && scroll.HorizontalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible &&
                (rect.Left < viewport.Left - Tolerance || rect.Right > viewport.Right + Tolerance)) return true;
        }
        return false;
    }

    private static Rect VisibleBounds(Visual item, Border root, Rect full)
    {
        var visible = Rect.Intersect(new Rect(root.RenderSize), full);
        for (Visual? p = item; p != null && p != root && !visible.IsEmpty; p = VisualTreeHelper.GetParent(p) as Visual)
        {
            var clip = VisualTreeHelper.GetClip(p);
            if (clip != null) visible.Intersect(Bounds(p, root, clip.Bounds));
            if (p is UIElement { ClipToBounds: true } ui)
                visible.Intersect(Bounds(p, root, new Rect(ui.RenderSize)));
        }
        return visible;
    }

    private static void InspectText(TextBlock original, Box box, double width, double height, Sample result)
    {
        // Measure a second block without a height limit or ellipsis. No displayed text is written to the report.
        var natural = new TextBlock
        {
            Text = original.Text, FontFamily = original.FontFamily, FontWeight = original.FontWeight,
            FontSize = original.FontSize, FontStyle = original.FontStyle, FontStretch = original.FontStretch,
            Language = original.Language, FlowDirection = original.FlowDirection, TextWrapping = original.TextWrapping,
            Padding = original.Padding, LineHeight = original.LineHeight, LineStackingStrategy = original.LineStackingStrategy,
            UseLayoutRounding = original.UseLayoutRounding
        };
        TextOptions.SetTextFormattingMode(natural, TextOptions.GetTextFormattingMode(original));
        VisualTreeHelper.SetRootDpi(natural, VisualTreeHelper.GetDpi(original));
        natural.Measure(new Size(original.TextWrapping == TextWrapping.NoWrap ? double.PositiveInfinity : Math.Max(1, width),
            double.PositiveInfinity));
        var desired = natural.DesiredSize;
        bool narrow = desired.Width > width + Tolerance;
        bool shortLine = desired.Height > height + Tolerance;
        if (!shortLine && !narrow) return;
        if (original.TextTrimming != TextTrimming.None && !shortLine && width > Tolerance)
        {
            result.EllipsisCount++;
            return;
        }
        result.Findings.Add(new(shortLine ? "text-height" : "text-width", box.Id, Vector(box.Bounds),
            SizeVector(desired.Width, desired.Height)));
    }

    private static void CheckOverlap(List<Box> boxes, bool buttons, Sample result)
    {
        for (int i = 0; i < boxes.Count; i++)
        for (int j = i + 1; j < boxes.Count; j++)
        {
            var first = boxes[i];
            var second = boxes[j];
            if (!buttons && first.Control is not TextBlock && second.Control is not TextBlock) continue;
            var common = Rect.Intersect(first.Bounds, second.Bounds);
            if (common.Width <= Tolerance || common.Height <= Tolerance ||
                first.Control.IsAncestorOf(second.Control) || second.Control.IsAncestorOf(first.Control)) continue;
            result.Findings.Add(new(buttons ? "control-overlap" : "label-overlap",
                first.Id + "/" + second.Id, Vector(common)));
        }
    }

    private static double[] Vector(Rect r) =>
        [Math.Round(r.X, 2), Math.Round(r.Y, 2), Math.Round(r.Width, 2), Math.Round(r.Height, 2)];
    private static double[] SizeVector(double width, double height) => [Math.Round(width, 2), Math.Round(height, 2)];
}
