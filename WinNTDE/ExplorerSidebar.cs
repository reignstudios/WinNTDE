using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace WinNTDE
{
    internal sealed partial class ExplorerWindow
    {
        private readonly string homePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        private readonly StackPanel pinnedPlaces = new StackPanel();
        private readonly StackPanel drivePlaces = new StackPanel();
        private string downloadsPath;
        private FolderPin[] displayedFolders;
        private int driveRequest;

        private ScrollViewer CreateSidebar()
        {
            var side = new StackPanel { Margin = new Thickness(8) };
            var sidebar = new ScrollViewer { Width = 164, Content = side,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            sidebar.SetResourceReference(BackgroundProperty, "Panel");
            DockPanel.SetDock(sidebar, Dock.Left);

            downloadsPath = DownloadsPath();
            AddPlace(side, "Home", homePath);
            AddPlace(side, "Downloads", downloadsPath);
            AddPlace(side, RecycleBin.DisplayName, RecycleBin.Location);
            side.Children.Add(pinnedPlaces);
            side.Children.Add(drivePlaces);
            RefreshFolderPins();
            RefreshDrives();
            return sidebar;
        }

        private string DownloadsPath()
        {
            // Honor redirected Downloads folders without waiting for a network share.
            if (SystemSettings.WindowsVersion.Major >= 6)
            {
                var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                const uint DontVerify = 0x4000;
                string path;
                if (SHGetKnownFolderPath(ref downloads, DontVerify, IntPtr.Zero, out path) == 0 && !string.IsNullOrEmpty(path))
                    return path;
            }
            return Path.Combine(homePath, "Downloads");
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token,
            [MarshalAs(UnmanagedType.LPWStr)] out string path);

        private Button AddPlace(Panel panel, string title, string path, bool drive = false)
        {
            var button = new Button { Margin = new Thickness(0, 0, 0, 4), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            SetPlaceTitle(button, title, path);
            button.Click += (s, e) => active.LoadFolder(path, -1);
            button.PreviewMouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                OpenTab(path);
            };
            if (!drive)
            {
                button.ContextMenu = App.Menu();
                App.AddMenuItem(button.ContextMenu, "Open in new tab", () => OpenTab(path));
            }
            panel.Children.Add(button);
            return button;
        }

        private static void SetPlaceTitle(Button button, string title, string tooltip)
        {
            button.Content = new TextBlock { Text = title, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis };
            button.ToolTip = tooltip;
            AutomationProperties.SetName(button, title);
        }

        internal string PinTarget(string path)
        {
            path = FolderPin.NormalizePath(path);
            if (string.Equals(path, homePath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, downloadsPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
            return path;
        }

        internal string PinLabel(string path)
        {
            if (path == null) return null;
            return app.Preferences.PinnedFolders.Any(pin => string.Equals(pin.Path, path, StringComparison.OrdinalIgnoreCase))
                ? "Unpin from sidebar" : "Pin to sidebar";
        }

        internal void ToggleFolderPin(string path)
        {
            if (path == null) return;
            var pins = app.Preferences.PinnedFolders.ToList();
            if (pins.RemoveAll(pin => string.Equals(pin.Path, path, StringComparison.OrdinalIgnoreCase)) == 0)
            {
                string name = path.Substring(path.LastIndexOf('\\') + 1);
                pins.Add(new FolderPin(path, name));
            }
            DesktopFiles.Try(this, () => app.Preferences.SaveFolderPins(pins.ToArray()));
        }

        private void RefreshFolderPins()
        {
            if (displayedFolders == app.Preferences.PinnedFolders) return;
            displayedFolders = app.Preferences.PinnedFolders;
            pinnedPlaces.Children.Clear();
            var pins = displayedFolders.Where(p => PinTarget(p.Path) != null).ToArray();
            foreach (var pin in pins)
            {
                var row = new DockPanel();
                pinnedPlaces.Children.Add(row);
                if (pins.Length > 1)
                {
                    AddPinMove(row, pin, 1, pin != pins[pins.Length - 1]);
                    AddPinMove(row, pin, -1, pin != pins[0]);
                }
                var button = AddPlace(row, pin.Alias, pin.Path);
                if (pins.Length > 1) button.Padding = new Thickness(4, 5, 4, 5);
                button.ToolTip = pin.Alias + Environment.NewLine + pin.Path;
                var menu = button.ContextMenu;
                menu.Items.Add(new Separator());
                App.AddMenuItem(menu, "Rename alias…", () => PromptName("Rename sidebar alias", pin.Alias, true, value =>
                {
                    if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Enter a name for the sidebar alias.");
                    var updated = new FolderPin(pin.Path, value.Trim());
                    app.Preferences.SaveFolderPins(app.Preferences.PinnedFolders.Select(p => p == pin ? updated : p).ToArray());
                }));
                App.AddMenuItem(menu, "Unpin from sidebar", () => ToggleFolderPin(pin.Path));
            }
        }

        private void AddPinMove(DockPanel row, FolderPin pin, int step, bool enabled)
        {
            string label = "Move " + pin.Alias + (step < 0 ? " up" : " down");
            var move = new Button { Style = (Style)FindResource("TabButton"), Content = step < 0 ? "↑" : "↓",
                IsEnabled = enabled, ToolTip = label, Margin = new Thickness(0, 0, 0, 4) };
            AutomationProperties.SetName(move, label);
            DockPanel.SetDock(move, Dock.Right);
            row.Children.Add(move);
            move.Click += (s, e) =>
            {
                var pins = app.Preferences.PinnedFolders.ToList();
                int index = pins.IndexOf(pin);
                if (index < 0) return;
                int target = index + step;
                while (target >= 0 && target < pins.Count && PinTarget(pins[target].Path) == null) target += step;
                if (target < 0 || target >= pins.Count) return;
                pins[index] = pins[target];
                pins[target] = pin;
                DesktopFiles.Try(this, () => app.Preferences.SaveFolderPins(pins.ToArray()));
            };
        }

        internal void RefreshDrives()
        {
            int generation = ++driveRequest;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                DriveInfo[] drives;
                try { drives = DriveInfo.GetDrives(); }
                catch (Exception error) when (DesktopFiles.IsOperationError(error)) { return; }
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (closed || generation != driveRequest) return;
                    drivePlaces.Children.Clear();
                    foreach (var drive in drives) AddDrive(drive, generation);
                }));
            });
        }

        private void AddDrive(DriveInfo drive, int generation)
        {
            string path = drive.Name;
            var button = AddPlace(drivePlaces, path, path, true);
            button.PreviewMouseRightButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (!ShellFileMenu.Show(this, new[] { path }, () => active.LoadFolder(path, -1), openInTab: () => OpenTab(path)))
                    MessageBox.Show(this, "Windows could not open the system menu for " + path + ".", "Drive menu",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
            };

            // Each letter is usable immediately, even if another drive is offline.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string label;
                try { label = drive.VolumeLabel; }
                catch (Exception error) when (DesktopFiles.IsOperationError(error)) { return; }
                if (string.IsNullOrWhiteSpace(label) || Dispatcher.HasShutdownStarted) return;
                string title = drive.Name + " (" + label + ")";
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (!closed && generation == driveRequest) SetPlaceTitle(button, title, title);
                }));
            });
        }
    }
}
