using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace WinNTDE
{
    public partial class MainWindow : Window
    {
        private readonly App app;
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private readonly DispatcherTimer refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        private readonly string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        private readonly string sharedDesktop = DesktopFiles.SharedDesktop;
        private IntPtr hwnd;
        private string appliedWallpaper;
        private bool watchingIcons;
        private int refreshQueued;
        private readonly MenuItem showIcons = new MenuItem { Header = "Show desktop icons", IsCheckable = true };

        internal MainWindow(App app)
        {
            this.app = app;
            InitializeComponent();
            app.Preferences.Changed += ApplyPreferences;
            Loaded += ApplyPreferences;
            ContextMenu = App.Menu();
            ContextMenu.Items.Add(showIcons);
            showIcons.Click += (s, e) =>
            {
                app.Preferences.ShowDesktopIcons = showIcons.IsChecked;
                app.SavePreferences(this);
            };
            App.AddMenuItem(ContextMenu, "Open File Explorer", () => app.OpenExplorer(desktop));
            App.AddMenuItem(ContextMenu, "Personalization", () => app.OpenSettings("Personalization"));
            App.AddMenuItem(ContextMenu, "Refresh Desktop", RefreshIcons);
            SelectionRectangle.Attach(Icons);
            Icons.MouseDoubleClick += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Left && DesktopFiles.ItemAt(e.OriginalSource) != null) OpenSelection();
            };
            Icons.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) OpenSelection();
                if (e.Key == Key.F5) RefreshIcons();
                if ((e.Key == Key.Apps || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)) &&
                    Icons.SelectedItems.Count != 0)
                {
                    e.Handled = true;
                    ShowIconMenu();
                }
            };
            Icons.PreviewMouseRightButtonUp += (s, e) =>
            {
                var item = DesktopFiles.ItemAt(e.OriginalSource);
                if (item == null) { Icons.UnselectAll(); return; }
                e.Handled = true;
                if (!item.IsSelected) Icons.SelectedItem = item.Content;
                ShowIconMenu();
            };
            refresh.Tick += (s, e) => { refresh.Stop(); RefreshIcons(); };
            Closed += (s, e) =>
            {
                StopWatching();
                app.Preferences.Changed -= ApplyPreferences;
                NativeDesktop.UnregisterHotKey(hwnd, 1);
                NativeDesktop.UnregisterHotKey(hwnd, 2);
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            hwnd = new WindowInteropHelper(this).Handle;
            NativeDesktop.ExcludeFromAltTab(hwnd);
            HwndSource.FromHwnd(hwnd).AddHook(HandleMessage);
            if (app.IsShell)
            {
                NativeDesktop.RegisterShell(hwnd);
                NativeDesktop.RegisterHotKey(hwnd, 1, 8, (uint)'E');
                NativeDesktop.RegisterHotKey(hwnd, 2, 8, (uint)'I');
            }
            NativeDesktop.PlaceDesktop(hwnd);
        }

        private IntPtr HandleMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == NativeDesktop.DisplayChanged)
                Dispatcher.BeginInvoke(new Action(() => NativeDesktop.PlaceDesktop(hwnd)));
            if (message == NativeDesktop.HotKey)
            {
                if (wParam.ToInt32() == 1) app.OpenExplorer(DesktopFiles.Home);
                if (wParam.ToInt32() == 2) app.OpenSettings();
            }
            // Keep the desktop below other normal windows even when an icon takes focus.
            if (message == 0x0046 && lParam != IntPtr.Zero)
            {
                int flagsOffset = 2 * IntPtr.Size + 16;
                int flags = System.Runtime.InteropServices.Marshal.ReadInt32(lParam, flagsOffset);
                if ((flags & 0x0004) == 0)
                    System.Runtime.InteropServices.Marshal.WriteIntPtr(lParam, IntPtr.Size, NativeDesktop.Bottom);
            }
            return IntPtr.Zero;
        }

        private void ApplyPreferences(object sender, EventArgs e)
        {
            showIcons.IsChecked = app.Preferences.ShowDesktopIcons;
            Icons.Visibility = showIcons.IsChecked ? Visibility.Visible : Visibility.Collapsed;
            if (showIcons.IsChecked != watchingIcons)
            {
                if (showIcons.IsChecked)
                {
                    watchingIcons = true;
                    foreach (string folder in new[] { desktop, sharedDesktop }.Distinct(StringComparer.OrdinalIgnoreCase)) Watch(folder);
                    RefreshIcons();
                }
                else StopWatching();
            }
            string path = app.Preferences.Wallpaper;
            if (string.Equals(appliedWallpaper, path, StringComparison.Ordinal)) return;
            appliedWallpaper = path;
            Wallpaper.Source = string.IsNullOrEmpty(path) ? null : DesktopFiles.DecodeImage(path, 2560);
        }

        private void StopWatching()
        {
            watchingIcons = false;
            refresh.Stop();
            foreach (var watcher in watchers) watcher.Dispose();
            watchers.Clear();
            Icons.ItemsSource = null;
        }

        private void RefreshIcons()
        {
            if (!watchingIcons) return;
            var previous = new HashSet<string>(Icons.SelectedItems.Cast<FileEntry>().Select(item => item.Path), StringComparer.OrdinalIgnoreCase);
            var entries = new List<FileEntry>();
            foreach (string path in new[] { desktop, sharedDesktop }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(path)) continue;
                try { entries.AddRange(DesktopFiles.ReadFolder(path, false)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            Icons.ItemsSource = entries.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            foreach (var item in entries.Where(item => previous.Contains(item.Path))) Icons.SelectedItems.Add(item);
        }

        private void ShowIconMenu()
        {
            var selected = Icons.SelectedItems.Cast<FileEntry>().ToArray();
            if (selected.Length == 0) return;
            Action open = () => DesktopFiles.LaunchAsync(this, () => DesktopFiles.Open(selected[0]));
            if (ShellFileMenu.Show(this, selected.Select(item => item.Path).ToArray(),
                selected.Length == 1 && selected[0].IsFolder ? open : null)) return;

            // A selection can span the personal and public desktop directories.
            var menu = App.Menu();
            if (selected.Length == 1) App.AddMenuItem(menu, "Open", open);
            App.AddMenuItem(menu, "Cut", () => DesktopFiles.Try(this, () => DesktopFiles.PutOnClipboard(selected, true)));
            App.AddMenuItem(menu, "Copy", () => DesktopFiles.Try(this, () => DesktopFiles.PutOnClipboard(selected, false)));
            App.AddMenuItem(menu, "Delete", () =>
            {
                if (MessageBox.Show(this, "Move the selected items to the Recycle Bin?", "Delete",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    DesktopFiles.RunFileOperation(this, () => RecycleBin.MoveToBin(selected.Select(item => item.Path).ToArray()));
            });
            menu.PlacementTarget = Icons;
            menu.IsOpen = true;
        }

        private void OpenSelection()
        {
            var item = Icons.SelectedItem as FileEntry;
            if (item != null) DesktopFiles.LaunchAsync(this, () => DesktopFiles.Open(item));
        }

        private void Watch(string path)
        {
            if (!Directory.Exists(path)) return;
            FileSystemWatcher watcher = null;
            try
            {
                watcher = new FileSystemWatcher(path);
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes;
                watcher.Created += QueueRefresh;
                watcher.Deleted += QueueRefresh;
                watcher.Changed += QueueRefresh;
                watcher.Renamed += QueueRefresh;
                watcher.Error += (s, e) => QueueRefresh(s, null);
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
            }
            catch (IOException) { if (watcher != null) watcher.Dispose(); }
            catch (UnauthorizedAccessException) { if (watcher != null) watcher.Dispose(); }
        }

        private void QueueRefresh(object sender, FileSystemEventArgs e)
        {
            if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref refreshQueued, 0);
                if (!watchingIcons || !watchers.Contains(sender as FileSystemWatcher)) return;
                refresh.Stop();
                refresh.Start();
            }));
        }
    }
}
