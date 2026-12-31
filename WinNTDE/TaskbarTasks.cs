using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinNTDE
{
    internal sealed partial class TaskbarWindow
    {
        private readonly Dictionary<IntPtr, TaskItem> windows = new Dictionary<IntPtr, TaskItem>();
        private readonly Dictionary<string, TaskGroup> groups = new Dictionary<string, TaskGroup>(StringComparer.OrdinalIgnoreCase);
        private TaskbarApp[] displayedPins;

        private sealed class TaskItem
        {
            internal int Process;
            internal IntPtr Window;
            internal string Title;
            internal TaskGroup Group;
        }

        private sealed class TaskGroup
        {
            internal TaskbarApp App;
            internal bool Pinned, Active;
            internal Button Button;
            internal Image Image;
            internal Border Indicator;
            internal readonly List<TaskItem> Items = new List<TaskItem>();
        }

        internal void RefreshPins()
        {
            if (displayedPins == app.Preferences.TaskbarPins) return;
            displayedPins = app.Preferences.TaskbarPins;
            foreach (var group in groups.Values) group.Pinned = false;
            var icons = new List<TaskGroup>();
            int position = 0;
            foreach (var pin in displayedPins)
            {
                TaskGroup group;
                if (!groups.TryGetValue(pin.Id, out group))
                {
                    group = AddGroup(pin, IntPtr.Zero);
                    if (!pin.Internal) icons.Add(group);
                }
                group.App = pin;
                group.Pinned = true;
                if (tasks.Children.IndexOf(group.Button) != position)
                {
                    tasks.Children.Remove(group.Button);
                    tasks.Children.Insert(position, group.Button);
                }
                position++;
            }
            RemoveEmptyGroups();
            if (icons.Count == 0) return;
            DesktopFiles.LaunchAsync(this, () =>
            {
                foreach (var group in icons)
                {
                    ImageSource image;
                    try { image = group.App.ReadIcon(); }
                    catch (Exception error) when (DesktopFiles.IsOperationError(error)) { continue; }
                    if (Dispatcher.HasShutdownStarted) return;
                    if (image != null) Dispatcher.BeginInvoke(new Action(() => group.Image.Source = image));
                }
            });
        }

        private TaskGroup AddGroup(TaskbarApp entry, IntPtr window)
        {
            ImageSource source;
            if (entry == TaskbarApp.Explorer) source = DesktopFiles.FolderIcon;
            else if (window != IntPtr.Zero) source = NativeDesktop.WindowIcon(window);
            else if (entry.Internal) source = BitmapFrame.Create(new Uri("pack://application:,,,/WinNTDE;component/LogoIcon.ico"));
            else source = NativeDesktop.ApplicationIcon;

            var image = new Image { Source = source, Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Top };
            var line = new Border { Height = 3, Width = 0, CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center };
            line.SetResourceReference(Border.BackgroundProperty, "Muted");
            var tile = new Grid { Height = 27, Width = 30 };
            tile.Children.Add(image);
            tile.Children.Add(line);
            var button = IconButton(tile, entry.Name);
            button.Padding = new Thickness(1);
            var group = new TaskGroup { App = entry, Button = button, Image = image, Indicator = line };
            button.Click += (s, e) =>
            {
                CloseButtonPopups();
                if (group.Items.Count == 0) LaunchTask(group.App);
                else if (group.Items.Count == 1) ActivateItem(group.Items[0]);
                else ShowGroupMenu(group, true);
            };
            button.PreviewMouseRightButtonUp += (s, e) =>
            {
                e.Handled = true;
                CloseButtonPopups();
                ShowGroupMenu(group, false);
            };
            button.PreviewMouseUp += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle || !group.App.CanLaunch) return;
                e.Handled = true;
                CloseButtonPopups();
                LaunchTask(group.App);
            };
            groups.Add(entry.Id, group);
            tasks.Children.Add(button);
            return group;
        }

        private void LaunchTask(TaskbarApp entry)
        {
            if (entry == TaskbarApp.Explorer) app.OpenExplorer(DesktopFiles.Home);
            else if (entry == TaskbarApp.Settings) app.OpenSettings();
            else if (entry == TaskbarApp.Manager) app.OpenTaskManager();
            else if (entry == TaskbarApp.Run) OpenRun();
            else DesktopFiles.LaunchAsync(this, entry.Launch);
        }

        private void ActivateItem(TaskItem item)
        {
            if (NativeDesktop.WindowProcess(item.Window) == item.Process) ToggleTask(item.Window);
        }

        private void ShowGroupMenu(TaskGroup group, bool windowsOnly)
        {
            var menu = CreateButtonMenu(group.Button);
            foreach (var item in group.Items)
            {
                var label = new TextBlock { Text = item.Title, MaxWidth = 410, TextTrimming = TextTrimming.CharacterEllipsis };
                var choice = new MenuItem { Header = label, ToolTip = item.Title };
                choice.Click += (s, e) => ActivateItem(item);
                menu.Items.Add(choice);
            }
            if (!windowsOnly && group.App.CanLaunch)
            {
                if (group.Items.Count != 0) menu.Items.Add(new Separator());
                App.AddMenuItem(menu, "Open " + group.App.Name, () => LaunchTask(group.App));
                if (group.App.CanTogglePin)
                    App.AddMenuItem(menu, group.Pinned ? "Unpin from taskbar" : "Pin to taskbar",
                        () => app.ToggleTaskbarPin(this, group.App));
            }
            menu.IsOpen = true;
        }

        private void RefreshGroups(IntPtr current)
        {
            IntPtr owner = NativeDesktop.GetWindow(current, 4);
            var live = new HashSet<IntPtr>();
            NativeDesktop.EnumWindows((window, data) =>
            {
                if (window == hwnd || window == desktop || !NativeDesktop.IsApplicationWindow(window)) return true;
                string title = NativeDesktop.WindowTitle(window);
                if (string.IsNullOrWhiteSpace(title)) return true;
                live.Add(window);
                int process = NativeDesktop.WindowProcess(window);
                TaskItem item;
                if (!windows.TryGetValue(window, out item) || item.Process != process)
                {
                    if (item != null) item.Group.Items.Remove(item);
                    var entry = TaskbarApp.FromWindow(window, process, title, runWindow);
                    TaskGroup group;
                    if (!groups.TryGetValue(entry.Id, out group)) group = AddGroup(entry, window);
                    item = new TaskItem { Process = process, Window = window, Group = group };
                    group.Items.Add(item);
                    windows[window] = item;
                }
                item.Title = title;
                return true;
            }, IntPtr.Zero);
            foreach (IntPtr stale in windows.Keys.Where(window => !live.Contains(window)).ToArray())
            {
                var item = windows[stale];
                item.Group.Items.Remove(item);
                windows.Remove(stale);
            }
            RemoveEmptyGroups();
            minimized.RemoveAll(pair => !live.Contains(pair.Key) || !NativeDesktop.IsIconic(pair.Key));
            foreach (var group in groups.Values)
            {
                int count = group.Items.Count;
                string title = count == 0 ? group.App.Name : count == 1 ? group.Items[0].Title :
                    group.App.Name + " (" + count + " windows)";
                if (!Equals(group.Button.ToolTip, title))
                {
                    group.Button.ToolTip = title;
                    AutomationProperties.SetName(group.Button, title);
                }
                bool active = group.Items.Any(item => item.Window == current || item.Window == owner);
                if (group.Active != active)
                {
                    group.Active = active;
                    group.Button.SetResourceReference(BackgroundProperty, active ? "Selection" : "Raised");
                    group.Indicator.SetResourceReference(Border.BackgroundProperty, active ? "Text" : "Muted");
                }
                group.Indicator.Width = count == 0 ? 0 : count == 1 ? 9 : 21;
            }
        }

        private void RemoveEmptyGroups()
        {
            foreach (var group in groups.Values.Where(g => !g.Pinned && g.Items.Count == 0).ToArray())
            {
                tasks.Children.Remove(group.Button);
                groups.Remove(group.App.Id);
            }
        }
    }
}
