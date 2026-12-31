using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinNTDE
{
    // Starts only in empty space. A drag on an icon or filename still belongs to the file.
    internal sealed class SelectionRectangle : Adorner
    {
        private readonly ListBox list;
        private readonly Panel panel;
        private readonly AdornerLayer layer;
        private readonly ScrollViewer viewer;
        private readonly DispatcherTimer scroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        private readonly Point start;
        private readonly double offset;
        private readonly HashSet<object> original;
        private readonly ModifierKeys modifiers;
        private readonly Brush fill;
        private readonly Pen outline;
        private Rect area = Rect.Empty;

        internal static void Attach(ListBox list)
        {
            list.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount != 1 || !IsEmptySpace(list, e.OriginalSource as Visual)) return;
                var layer = AdornerLayer.GetAdornerLayer(list);
                var panel = FindItemsPanel(list);
                if (layer == null || panel == null) return;
                list.Focus();
                if (!list.CaptureMouse()) return;
                e.Handled = true;
                layer.Add(new SelectionRectangle(list, panel, layer, e.GetPosition(list)));
            };
        }

        private static bool IsEmptySpace(ListBox list, Visual source)
        {
            while (source != null && source != list)
            {
                if (source is ScrollBar || source is GridViewColumnHeader || source is GridViewHeaderRowPresenter ||
                    source is Image || source is TextBlock) return false;
                // ListView rows stretch across the viewport, including the whitespace after a filename.
                if (source is ListBoxItem) return list is ListView;
                source = VisualTreeHelper.GetParent(source) as Visual;
            }
            return source == list;
        }

        private static Panel FindItemsPanel(DependencyObject root)
        {
            var panel = root as Panel;
            if (panel != null && panel.IsItemsHost) return panel;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                panel = FindItemsPanel(VisualTreeHelper.GetChild(root, i));
                if (panel != null) return panel;
            }
            return null;
        }

        private SelectionRectangle(ListBox list, Panel panel, AdornerLayer layer, Point start) : base(list)
        {
            IsHitTestVisible = false;
            this.list = list;
            this.panel = panel;
            this.layer = layer;
            this.start = start;
            var scrolling = panel as IScrollInfo;
            viewer = scrolling == null ? null : scrolling.ScrollOwner;
            offset = viewer == null ? 0 : viewer.VerticalOffset;
            modifiers = Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control);
            original = new HashSet<object>(list.SelectedItems.Cast<object>());
            if (modifiers == ModifierKeys.None) list.UnselectAll();
            var accent = (SolidColorBrush)list.FindResource("Accent");
            fill = new SolidColorBrush(accent.Color) { Opacity = 0.25 };
            outline = new Pen(accent, 1);
            list.PreviewMouseMove += Move;
            list.PreviewMouseLeftButtonUp += End;
            list.LostMouseCapture += LostCapture;
            list.PreviewKeyDown += KeyDownDuringDrag;
            list.ItemContainerGenerator.ItemsChanged += ItemsChanged;
            scroll.Tick += Scroll;
        }

        private void Move(object sender, MouseEventArgs e)
        {
            e.Handled = true;
            if (e.LeftButton != MouseButtonState.Pressed) { list.ReleaseMouseCapture(); return; }
            Point end = e.GetPosition(list);
            if (area.IsEmpty && Math.Abs(start.X - end.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(start.Y - end.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (viewer != null && (end.Y < 0 || end.Y > list.ActualHeight)) scroll.Start();
            else scroll.Stop();
            Select(end);
        }

        private void Scroll(object sender, EventArgs e)
        {
            var point = Mouse.GetPosition(list);
            if (point.Y < 0) viewer.LineUp();
            else if (point.Y > list.ActualHeight) viewer.LineDown();
            else { scroll.Stop(); return; }
            list.UpdateLayout();
            if (list.IsMouseCaptured) Select(point);
        }

        private void Select(Point end)
        {
            bool toggle = (modifiers & ModifierKeys.Control) != 0;
            var origin = start;
            var rows = panel.Children.OfType<ListBoxItem>().Where(row => row.IsVisible && row.ActualHeight > 0);
            var first = rows.FirstOrDefault();
            if (viewer != null && first != null)
                origin.Y += (offset - viewer.VerticalOffset) * (viewer.CanContentScroll ? first.ActualHeight : 1);
            area = new Rect(origin, end);
            area.Intersect(new Rect(list.RenderSize));
            InvalidateVisual();
            // Use only realized rows, including after an edge scroll. Never materialize the whole folder.
            foreach (var row in rows)
            {
                var bounds = new Rect(row.TranslatePoint(new Point(), list), row.RenderSize);
                if (!bounds.IntersectsWith(new Rect(list.RenderSize))) continue;
                bool hit = bounds.IntersectsWith(area);
                bool previous = modifiers != ModifierKeys.None && original.Contains(row.Content);
                bool selected = toggle ? hit != previous : hit || previous;
                if (row.IsSelected != selected) row.IsSelected = selected;
            }
        }

        protected override void OnRender(DrawingContext context)
        {
            if (!area.IsEmpty) context.DrawRectangle(fill, outline, area);
        }

        private void KeyDownDuringDrag(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            list.ReleaseMouseCapture();
            list.UnselectAll();
            foreach (var item in original) list.SelectedItems.Add(item);
            e.Handled = true;
        }

        private void ItemsChanged(object sender, ItemsChangedEventArgs e) { list.ReleaseMouseCapture(); }
        private void End(object sender, MouseButtonEventArgs e) { list.ReleaseMouseCapture(); e.Handled = true; }

        private void LostCapture(object sender, MouseEventArgs e)
        {
            if (list.IsMouseCaptured) return;
            scroll.Stop();
            list.PreviewMouseMove -= Move;
            list.PreviewMouseLeftButtonUp -= End;
            list.LostMouseCapture -= LostCapture;
            list.PreviewKeyDown -= KeyDownDuringDrag;
            list.ItemContainerGenerator.ItemsChanged -= ItemsChanged;
            layer.Remove(this);
        }
    }
}
