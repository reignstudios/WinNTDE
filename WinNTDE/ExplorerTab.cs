using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace WinNTDE
{
    internal sealed class ExplorerTab : TabItem, IDisposable
    {
        private readonly ExplorerWindow window;
        private readonly Border sidebarHost = new Border();
        private volatile bool refreshNeeded;
        private readonly App app = (App)Application.Current;
        private readonly List<string> history = new List<string>();
        private readonly TextBox address = new TextBox();
        private readonly TextBox search = new TextBox { Padding = new Thickness(6, 4, 25, 4) };
        private readonly ListView files = new ListView { SelectionMode = SelectionMode.Extended, IsTextSearchEnabled = false };
        private readonly TextBlock status = new TextBlock { Margin = new Thickness(12, 6, 12, 6) };
        private readonly DispatcherTimer refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        private readonly Button back, forward, up, cut, copy, paste, delete, rename, sysMenu, emptyBin;
        private readonly ContextMenu folderMenu, recycleMenu;
        private FileSystemWatcher watcher;
        private int historyIndex = -1;
        private volatile int request;
        private string folder;
        private bool pending, fileOperation, shellOperation, closed;
        private FileEntry[] dragItems;
        private Point dragOrigin;
        private bool InRecycleBin { get { return folder == RecycleBin.Location; } }
        private bool CanUseFileList { get { return folder != null && !pending && !fileOperation && !InRecycleBin; } }

        internal ExplorerTab(ExplorerWindow window)
        {
            this.window = window;
            Header = "New tab";

            var root = new DockPanel();
            Content = root;
            var navigation = new DockPanel { Margin = new Thickness(8) };
            DockPanel.SetDock(navigation, Dock.Top);
            root.Children.Add(navigation);
            back = AddButton(navigation, "‹", "Back", () => Travel(-1));
            forward = AddButton(navigation, "›", "Forward", () => Travel(1));
            up = AddButton(navigation, "↑", "Parent folder", Up);
            AddButton(navigation, "↻", "Refresh", RefreshLocation);
            System.Windows.Automation.AutomationProperties.SetName(address, "Folder path");
            address.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Navigate(Environment.ExpandEnvironmentVariables(address.Text)); e.Handled = true; }
                if (e.Key == Key.Escape) { address.Text = InRecycleBin ? RecycleBin.DisplayName : folder; files.Focus(); }
            };
            var fields = new Grid();
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 120, MaxWidth = 270 });
            fields.Children.Add(address);
            var searchBox = CreateSearchBox();
            Grid.SetColumn(searchBox, 1);
            fields.Children.Add(searchBox);
            navigation.Children.Add(fields);

            var tools = new WrapPanel { Margin = new Thickness(8, 0, 8, 8) };
            DockPanel.SetDock(tools, Dock.Top);
            root.Children.Add(tools);
            cut = AddButton(tools, "Cut", "Cut (Ctrl+X)", () => Copy(true));
            copy = AddButton(tools, "Copy", "Copy (Ctrl+C)", () => Copy(false));
            paste = AddButton(tools, "Paste", "Paste (Ctrl+V)", Paste);
            delete = AddButton(tools, "Delete", "Move to Recycle Bin (Delete)", () => DeleteSelection(false));
            rename = AddButton(tools, "Rename", "Rename selected item", RenameSelection);
            Button view = AddButton(tools, "View ▾", "Change folder view", null);
            view.Click += (s, e) => ShowViewMenu(view);
            sysMenu = AddButton(tools, "Sys-Menu", "Open the current folder’s Windows context menu", OpenSystemMenu);
            emptyBin = AddButton(tools, "Empty Recycle Bin", "Empty Recycle Bin", EmptyRecycleBin);

            DockPanel.SetDock(sidebarHost, Dock.Left);
            root.Children.Add(sidebarHost);

            DockPanel.SetDock(status, Dock.Bottom);
            status.SetResourceReference(ForegroundProperty, "Muted");
            root.Children.Add(status);
            root.Children.Add(files);
            VirtualizingStackPanel.SetVirtualizationMode(files, VirtualizationMode.Recycling);
            SelectionRectangle.Attach(files);
            files.SelectionChanged += (s, e) => { if (!pending) UpdateStatus(); };
            files.PreviewMouseLeftButtonDown += PrepareFileDrag;
            files.PreviewMouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle || !CanUseFileList) return;
                var row = DesktopFiles.ItemAt(e.OriginalSource);
                var item = row == null ? null : row.Content as FileEntry;
                if (item == null || !item.IsFolder) return;
                e.Handled = true;
                window.OpenTab(item.Path);
            };
            files.PreviewMouseLeftButtonUp += (s, e) => dragItems = null;
            files.PreviewMouseMove += StartFileDrag;
            files.LostMouseCapture += (s, e) => { if (e.OriginalSource == files) dragItems = null; };
            files.MouseDoubleClick += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Left && DesktopFiles.ItemAt(e.OriginalSource) != null) OpenSelected();
            };
            files.PreviewMouseRightButtonUp += (s, e) =>
            {
                var item = DesktopFiles.ItemAt(e.OriginalSource);
                if (item != null)
                {
                    if (!item.IsSelected) files.SelectedItem = item.DataContext;
                    e.Handled = true;
                    ShowFileMenu();
                }
            };
            folderMenu = App.Menu();
            var pinCurrent = new MenuItem();
            folderMenu.Items.Add(pinCurrent);
            folderMenu.Opened += (s, e) =>
            {
                string target = pending ? null : window.PinTarget(folder);
                pinCurrent.Visibility = target != null ? Visibility.Visible : Visibility.Collapsed;
                pinCurrent.Header = window.PinLabel(target);
                pinCurrent.Tag = target;
            };
            pinCurrent.Click += (s, e) => window.ToggleFolderPin((string)pinCurrent.Tag);
            App.AddMenuItem(folderMenu, "Paste", Paste);
            App.AddMenuItem(folderMenu, "Refresh", RefreshLocation);
            recycleMenu = App.Menu();
            App.AddMenuItem(recycleMenu, "Refresh", Reload);
            files.ContextMenu = folderMenu;

            refresh.Tick += (s, e) =>
            {
                if (pending || fileOperation) return;
                refresh.Stop();
                Reload();
            };
            RecycleBin.Changed += RecycleBinChanged;
            CreateView();
        }

        private Grid CreateSearchBox()
        {
            var box = new Grid { Margin = new Thickness(6, 0, 0, 0) };
            search.ToolTip = "Search this folder by name (Ctrl+F)";
            System.Windows.Automation.AutomationProperties.SetName(search, "Search this folder");
            box.Children.Add(search);
            var hint = new TextBlock { Text = "Search", VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(7, 0, 0, 0), IsHitTestVisible = false };
            hint.SetResourceReference(ForegroundProperty, "Muted");
            box.Children.Add(hint);
            var clear = AddButton(box, "×", "Clear search", () => { search.Clear(); search.Focus(); });
            clear.Style = (Style)window.FindResource("TabButton");
            clear.HorizontalAlignment = HorizontalAlignment.Right;
            clear.Margin = new Thickness(0, 0, 2, 0);
            clear.Visibility = Visibility.Collapsed;
            search.TextChanged += (s, e) =>
            {
                bool empty = search.Text.Length == 0;
                hint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                clear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                if (!pending) ApplySearch();
            };
            search.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) search.Clear();
                else if (e.Key == Key.Enter && files.Items.Count > 0) files.SelectedIndex = 0;
                else return;
                files.Focus();
                e.Handled = true;
            };
            return box;
        }

        private void ApplySearch()
        {
            if (files.ItemsSource == null) return;
            dragItems = null;
            string query = search.Text.Trim();
            files.Items.Filter = query.Length == 0 ? null : new Predicate<object>(item =>
                ((FileEntry)item).Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0);
            UpdateStatus();
        }

        internal void Activate(ScrollViewer sidebar)
        {
            sidebarHost.Child = sidebar;
            window.Title = Header + " | File Explorer";
            ApplyViewPreferences();
            if (refreshNeeded)
            {
                refreshNeeded = false;
                if (!pending) Reload();
                else ScheduleRefresh();
            }
        }

        internal void Deactivate()
        {
            sidebarHost.Child = null;
            dragItems = null;
            files.ReleaseMouseCapture();
            if (refresh.IsEnabled)
            {
                refresh.Stop();
                refreshNeeded = true;
            }
        }

        internal void FocusList()
        {
            files.Focus();
        }

        public void Dispose()
        {
            closed = true;
            request++;
            refresh.Stop();
            if (watcher != null) watcher.Dispose();
            RecycleBin.Changed -= RecycleBinChanged;
            files.ItemsSource = null;
        }

        private void SetCaption(string path)
        {
            bool bin = path == RecycleBin.Location;
            string name = bin ? RecycleBin.DisplayName : Path.GetFileName(path);
            Header = string.IsNullOrEmpty(name) ? path : name;
            ToolTip = bin ? RecycleBin.DisplayName : path;
            System.Windows.Automation.AutomationProperties.SetName(this, (string)Header);
            if (IsSelected) window.Title = Header + " | File Explorer";
        }

        private void RefreshLocation()
        {
            Reload();
            window.RefreshDrives();
        }

        private static Button AddButton(Panel bar, string text, string help, Action action)
        {
            var button = new Button { Content = text, ToolTip = help, Margin = new Thickness(0, 0, 5, 0) };
            System.Windows.Automation.AutomationProperties.SetName(button, help);
            if (action != null) button.Click += (s, e) => action();
            bar.Children.Add(button);
            return button;
        }

        internal void ApplyViewPreferences()
        {
            bool details = app.Preferences.Details;
            bool thumbnails = app.Preferences.Thumbnails;
            if (details == shownDetails && thumbnails == shownThumbnails && app.Preferences.ShowHidden == shownHidden) return;
            CreateView();
            refreshNeeded = false;
            Reload();
        }

        private bool shownDetails, shownThumbnails, shownHidden;

        private void CreateView()
        {
            shownDetails = app.Preferences.Details;
            shownThumbnails = app.Preferences.Thumbnails;
            shownHidden = app.Preferences.ShowHidden;
            var row = new FrameworkElementFactory(typeof(StackPanel));
            row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            var icon = new FrameworkElementFactory(typeof(Image));
            icon.SetValue(WidthProperty, shownThumbnails ? 56.0 : 22.0);
            icon.SetValue(HeightProperty, shownThumbnails ? 44.0 : 22.0);
            icon.SetValue(MarginProperty, new Thickness(2, 2, 8, 2));
            icon.SetBinding(Image.SourceProperty, new Binding("Icon"));
            icon.SetBinding(OpacityProperty, new Binding("IconOpacity"));
            row.AppendChild(icon);
            var name = new FrameworkElementFactory(typeof(TextBlock));
            name.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            name.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            row.AppendChild(name);
            var template = new DataTemplate { VisualTree = row };
            files.View = null;
            files.ItemTemplate = shownDetails ? null : template;
            if (!shownDetails) return;

            var grid = new GridView();
            grid.Columns.Add(new GridViewColumn { Header = "Name", Width = 310, CellTemplate = template });
            grid.Columns.Add(new GridViewColumn { Header = "Type", Width = 115, DisplayMemberBinding = new Binding("Kind") });
            grid.Columns.Add(new GridViewColumn { Header = "Size", Width = 85, DisplayMemberBinding = new Binding("Size") });
            grid.Columns.Add(new GridViewColumn { Header = "Modified", Width = 160, DisplayMemberBinding = new Binding("Modified") });
            files.View = grid;
        }

        private void ShowViewMenu(Button button)
        {
            var menu = App.Menu();
            App.AddMenuItem(menu, "Details", () => SetView(true));
            App.AddMenuItem(menu, "List", () => SetView(false));
            var thumbnails = new MenuItem { Header = "Image thumbnails", IsCheckable = true, IsChecked = app.Preferences.Thumbnails };
            thumbnails.Click += (s, e) => { app.Preferences.Thumbnails = thumbnails.IsChecked; app.SavePreferences(window); };
            menu.Items.Add(new Separator());
            menu.Items.Add(thumbnails);
            var hidden = new MenuItem { Header = "Show hidden files", IsCheckable = true, IsChecked = app.Preferences.ShowHidden };
            hidden.Click += (s, e) => { app.Preferences.ShowHidden = hidden.IsChecked; app.SavePreferences(window); };
            menu.Items.Add(hidden);
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }

        private void SetView(bool details)
        {
            app.Preferences.Details = details;
            app.SavePreferences(window);
        }

        internal void Navigate(string path)
        {
            DesktopFiles.Try(window, () =>
            {
                path = path.Trim().Trim('"');
                if (path.Equals(RecycleBin.Location, StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(RecycleBin.DisplayName, StringComparison.CurrentCultureIgnoreCase))
                {
                    LoadFolder(RecycleBin.Location, -1);
                    return;
                }
                string target = Path.GetFullPath(path);
                if (target.Length > Path.GetPathRoot(target).Length) target = target.TrimEnd(Path.DirectorySeparatorChar);
                LoadFolder(target, -1);
            });
        }

        private void Travel(int direction)
        {
            int index = historyIndex + direction;
            if (index >= 0 && index < history.Count) LoadFolder(history[index], index);
        }

        private void Up()
        {
            if (folder == null || InRecycleBin) return;
            var parent = Directory.GetParent(folder);
            if (parent != null) LoadFolder(parent.FullName, -1);
        }

        private void Reload()
        {
            if (folder != null && !pending && !fileOperation) LoadFolder(folder, historyIndex);
        }

        internal void LoadFolder(string path, int index, string selectPath = null)
        {
            if (closed || fileOperation) return;
            if (folder == null) SetCaption(path);
            CrashLog.LastFolder = path;
            dragItems = null;
            int generation = ++request;
            bool thumbnails = app.Preferences.Thumbnails;
            bool details = app.Preferences.Details;
            bool showHidden = app.Preferences.ShowHidden;
            bool recycle = path == RecycleBin.Location;
            pending = true;
            UpdateCommands();
            status.Text = "Loading " + (recycle ? RecycleBin.DisplayName : path);
            Action load = () =>
            {
                try
                {
                    if (generation != request) return;
                    var source = recycle ? RecycleBin.Read(details) : DesktopFiles.ReadFolder(path, thumbnails, details, showHidden);
                    var entries = source.TakeWhile(item => generation == request)
                        .OrderByDescending(item => item.IsFolder)
                        .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                    if (generation != request) return;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation != request) return;
                        pending = false;
                        if (IsSelected && (details != app.Preferences.Details || thumbnails != app.Preferences.Thumbnails ||
                            showHidden != app.Preferences.ShowHidden))
                        {
                            LoadFolder(path, index, selectPath);
                            return;
                        }
                        CommitFolder(path, index, entries);
                        if (selectPath == null) return;
                        var target = entries.FirstOrDefault(item => string.Equals(item.Path, selectPath, StringComparison.OrdinalIgnoreCase));
                        if (target == null) return;
                        if (!files.Items.Contains(target)) search.Clear();
                        files.SelectedItem = target;
                        files.ScrollIntoView(target);
                    }));
                }
                catch (Exception error) when (DesktopFiles.IsOperationError(error) ||
                    error is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
                {
                    if (generation != request) return;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation != request) return;
                        pending = false;
                        address.Text = (folder ?? path) == RecycleBin.Location ? RecycleBin.DisplayName : folder ?? path;
                        ApplySearch();
                        UpdateCommands();
                        status.Text = error.Message;
                    }));
                }
            };
            if (recycle)
            {
                var reader = new Thread(() => load()) { IsBackground = true };
                reader.SetApartmentState(ApartmentState.STA);
                reader.Start();
            }
            else ThreadPool.QueueUserWorkItem(_ => load());
        }

        private void CommitFolder(string path, int index, FileEntry[] entries)
        {
            bool changed = !string.Equals(folder, path, StringComparison.OrdinalIgnoreCase);
            if (changed && folder != null) search.Clear();
            var selected = new HashSet<string>(Selection().Select(item => item.Path), StringComparer.OrdinalIgnoreCase);
            folder = path;
            if (index >= 0) historyIndex = index;
            else if (changed)
            {
                history.RemoveRange(historyIndex + 1, history.Count - historyIndex - 1);
                history.Add(path);
                historyIndex = history.Count - 1;
            }

            address.Text = InRecycleBin ? RecycleBin.DisplayName : path;
            SetCaption(path);
            files.ItemsSource = entries;
            ApplySearch();
            if (!changed)
                foreach (var item in files.Items.Cast<FileEntry>().Where(item => selected.Contains(item.Path))) files.SelectedItems.Add(item);
            else WatchFolder(InRecycleBin ? null : path);
            back.IsEnabled = historyIndex > 0;
            forward.IsEnabled = historyIndex + 1 < history.Count;
            up.IsEnabled = !InRecycleBin && Directory.GetParent(path) != null;
            files.ContextMenu = InRecycleBin ? recycleMenu : folderMenu;
            UpdateStatus();
        }

        private void WatchFolder(string path)
        {
            refresh.Stop();
            refreshNeeded = false;
            if (watcher != null) watcher.Dispose();
            watcher = null;
            if (path == null) return;
            try
            {
                watcher = new FileSystemWatcher(path);
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.Attributes | NotifyFilters.LastWrite | NotifyFilters.Size;
                int refreshQueued = 0;
                FileSystemEventHandler changed = (sender, e) =>
                {
                    if (refreshNeeded || Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        Interlocked.Exchange(ref refreshQueued, 0);
                        if (!ReferenceEquals(watcher, sender)) return;
                        ScheduleRefresh();
                    }));
                };
                watcher.Changed += changed;
                watcher.Created += changed;
                watcher.Deleted += changed;
                watcher.Renamed += (sender, e) => changed(sender, e);
                watcher.Error += (sender, e) => changed(sender, null);
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception error) when (DesktopFiles.IsOperationError(error))
            {
                if (watcher != null) watcher.Dispose();
                watcher = null;
            }
        }

        private void UpdateStatus()
        {
            int total = files.Items.Count, count = files.SelectedItems.Count;
            status.Text = total == 0 && !string.IsNullOrWhiteSpace(search.Text) ? "No matching items." :
                InRecycleBin && total == 0 ? "The Recycle Bin is empty." :
                total + (total == 1 ? " item" : " items") + (count == 0 ? "" : "   ·   " + count + " selected");
            UpdateCommands();
        }

        private void UpdateCommands()
        {
            bool ready = folder != null && !pending && !fileOperation;
            cut.Visibility = copy.Visibility = paste.Visibility = delete.Visibility = rename.Visibility = sysMenu.Visibility =
                InRecycleBin ? Visibility.Collapsed : Visibility.Visible;
            cut.IsEnabled = copy.IsEnabled = ready && !InRecycleBin && files.SelectedItems.Count != 0;
            delete.IsEnabled = cut.IsEnabled && !shellOperation;
            rename.IsEnabled = ready && !shellOperation && !InRecycleBin && files.SelectedItems.Count == 1;
            sysMenu.IsEnabled = ready && !InRecycleBin;
            paste.IsEnabled = sysMenu.IsEnabled && !shellOperation;
            emptyBin.Visibility = InRecycleBin ? Visibility.Visible : Visibility.Collapsed;
            emptyBin.IsEnabled = ready && !shellOperation && InRecycleBin && files.Items.Count != 0;
        }

        // Retain the current list and scroll position until an inactive tab is shown again.
        private void ScheduleRefresh()
        {
            if (closed) return;
            if (!IsSelected)
            {
                refreshNeeded = true;
                return;
            }
            refresh.Stop();
            refresh.Start();
        }

        private void RecycleBinChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (InRecycleBin) ScheduleRefresh();
            }));
        }

        private FileEntry[] Selection() { return files.SelectedItems.Cast<FileEntry>().ToArray(); }

        private void PrepareFileDrag(object sender, MouseButtonEventArgs e)
        {
            dragItems = null;
            if (!CanUseFileList || e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None) return;
            var row = DesktopFiles.ItemAt(e.OriginalSource);
            var entry = row == null ? null : row.Content as FileEntry;
            if (entry == null) return;

            // WPF may reduce the selection to the clicked row before the drag begins.
            dragItems = row.IsSelected ? Selection() : new[] { entry };
            dragOrigin = e.GetPosition(files);
        }

        private void StartFileDrag(object sender, MouseEventArgs e)
        {
            if (dragItems == null) return;
            if (!CanUseFileList || e.LeftButton != MouseButtonState.Pressed)
            {
                dragItems = null;
                return;
            }

            Vector distance = e.GetPosition(files) - dragOrigin;
            if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            var items = dragItems;
            dragItems = null;
            files.ReleaseMouseCapture();
            if (items.Length == 0) return;
            files.SelectedItem = items[0];
            foreach (var item in items.Skip(1)) files.SelectedItems.Add(item);

            var data = DesktopFiles.CreateFileDropData(items);
            e.Handled = true;
            DesktopFiles.Try(window, () => DragDrop.DoDragDrop(files, data, DragDropEffects.Copy));
        }

        private void OpenSelected()
        {
            if (pending || fileOperation || InRecycleBin) return;
            var item = files.SelectedItem as FileEntry;
            if (item == null) return;
            if (item.IsFolder) LoadFolder(item.Path, -1);
            else DesktopFiles.Try(window, () => DesktopFiles.Open(item));
        }

        private void Copy(bool move)
        {
            if (pending || fileOperation || InRecycleBin) return;
            var selected = Selection();
            if (selected.Length != 0) DesktopFiles.Try(window, () => DesktopFiles.PutOnClipboard(selected, move));
        }

        private void Paste()
        {
            if (folder == null || pending || fileOperation || shellOperation || InRecycleBin) return;
            string destination = folder;
            uint sequence = DesktopFiles.GetClipboardSequenceNumber();
            RunShellOperation(() => DesktopFiles.Paste(destination, sequence));
        }

        private void RunShellOperation(Action operation)
        {
            string operationFolder = folder;
            shellOperation = true;
            UpdateCommands();
            DesktopFiles.RunFileOperation(window, operation, () =>
            {
                if (closed) return;
                shellOperation = false;
                UpdateCommands();
                if (string.Equals(folder, operationFolder, StringComparison.OrdinalIgnoreCase))
                    ScheduleRefresh();
            });
        }

        private void ShowFileMenu()
        {
            if (pending || fileOperation) return;
            var selected = Selection();
            if (selected.Length == 0)
            {
                files.ContextMenu.PlacementTarget = files;
                files.ContextMenu.IsOpen = true;
                return;
            }
            if (InRecycleBin)
            {
                var binMenu = App.Menu();
                App.AddMenuItem(binMenu, "Restore", () => ChangeRecycledItems(selected, true));
                App.AddMenuItem(binMenu, "Delete permanently", () => ChangeRecycledItems(selected, false));
                binMenu.Items.Add(new Separator());
                App.AddMenuItem(binMenu, "Refresh", Reload);
                binMenu.PlacementTarget = files;
                binMenu.IsOpen = true;
                return;
            }
            var directory = selected.Length == 1 && selected[0].IsFolder ? selected[0].Path : null;
            string target = window.PinTarget(directory);
            string pinLabel = window.PinLabel(target);
            Action togglePin = target == null ? null : (Action)(() => window.ToggleFolderPin(target));
            Action openInTab = directory == null ? null : (Action)(() => window.OpenTab(directory));
            if (ShellFileMenu.Show(window, selected.Select(item => item.Path).ToArray(),
                directory != null ? (Action)OpenSelected : null, pinLabel, togglePin, openInTab)) return;
            var menu = App.Menu();
            if (selected.Length == 1) App.AddMenuItem(menu, "Open", OpenSelected);
            if (openInTab != null) App.AddMenuItem(menu, "Open in new tab", openInTab);
            if (togglePin != null) App.AddMenuItem(menu, pinLabel, togglePin);
            App.AddMenuItem(menu, "Cut", () => Copy(true));
            App.AddMenuItem(menu, "Copy", () => Copy(false));
            App.AddMenuItem(menu, "Paste", Paste);
            App.AddMenuItem(menu, "Delete", () => DeleteSelection(false));
            menu.PlacementTarget = files;
            menu.IsOpen = true;
        }

        private void OpenSystemMenu()
        {
            if (folder == null || InRecycleBin || pending || fileOperation) return;
            if (!ShellFileMenu.ShowFolderBackground(window, folder, sysMenu, Paste))
                MessageBox.Show(window, "Windows could not open this folder’s system menu.", "Sys-Menu", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void DeleteSelection(bool permanent)
        {
            if (pending || fileOperation || shellOperation || InRecycleBin) return;
            var selection = Selection();
            if (selection.Length == 0) return;

            string subject = selection.Length == 1 ? "\"" + selection[0].Name + "\"" : selection.Length + " selected items";
            var paths = selection.Select(item => item.Path).ToArray();
            if (permanent)
                ConfirmDeletion("Permanently delete", "Permanently delete " + subject + "? This action cannot be undone.",
                    "Delete permanently", () => DesktopFiles.Delete(paths));
            else
                ConfirmDeletion("Move to Recycle Bin", "Move " + subject + " to the Recycle Bin?",
                    "Move to Recycle Bin", () => RecycleBin.MoveToBin(paths));
        }

        private void RenameSelection()
        {
            if (pending || fileOperation || shellOperation || InRecycleBin || files.SelectedItems.Count != 1) return;
            var item = (FileEntry)files.SelectedItem;
            string existingName = Path.GetFileName(item.Path);
            string renamedPath = null;

            fileOperation = true;
            UpdateCommands();
            try
            {
                window.PromptName(item.IsFolder ? "Rename folder" : "Rename file", existingName, item.IsFolder,
                    value => renamedPath = DesktopFiles.Rename(item, value));
            }
            finally
            {
                fileOperation = false;
                UpdateCommands();
                LoadFolder(folder, historyIndex, renamedPath);
            }
        }

        private void ChangeRecycledItems(FileEntry[] selected, bool restore)
        {
            if (!InRecycleBin || pending || fileOperation || shellOperation || selected.Length == 0) return;
            string[] paths = selected.Select(item => item.Path).ToArray();
            if (restore) RunShellOperation(() => RecycleBin.ApplySelection(paths, true));
            else
            {
                string subject = selected.Length == 1 ? "“" + selected[0].Name + "”" : selected.Length + " selected items";
                ConfirmDeletion("Delete permanently", "Permanently delete " + subject + "? This action cannot be undone.",
                    "Delete permanently", () => RecycleBin.ApplySelection(paths, false));
            }
        }

        private void EmptyRecycleBin()
        {
            if (!InRecycleBin || pending || fileOperation || shellOperation || files.Items.Count == 0) return;
            ConfirmDeletion("Empty Recycle Bin", "Permanently delete all items in the Recycle Bin? This action cannot be undone.",
                "Empty Recycle Bin", RecycleBin.Empty);
        }

        private void ConfirmDeletion(string title, string message, string actionText, Action action)
        {
            var prompt = new Window { Owner = window, Title = title, Width = 420, SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
            NativeDesktop.ThemeWindow(prompt);
            prompt.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var content = new StackPanel { Margin = new Thickness(16) };
            content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var confirm = new Button { Content = actionText, Margin = new Thickness(0, 0, 6, 0) };
            confirm.Click += (s, e) => prompt.DialogResult = true;
            var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true };
            buttons.Children.Add(confirm);
            buttons.Children.Add(cancel);
            content.Children.Add(buttons);
            prompt.Content = content;
            prompt.Loaded += (s, e) => cancel.Focus();

            fileOperation = true;
            UpdateCommands();
            try
            {
                if (prompt.ShowDialog() == true) RunShellOperation(action);
            }
            finally
            {
                fileOperation = false;
                UpdateCommands();
            }
        }

        internal void HandleNameInput(TextCompositionEventArgs e)
        {
            if (pending || fileOperation || address.IsKeyboardFocusWithin || search.IsKeyboardFocusWithin || files.Items.Count == 0 ||
                (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;
            string text = e.Text;
            if (!(text.Length == 1 || (text.Length == 2 && char.IsSurrogatePair(text, 0))) || !char.IsLetterOrDigit(text, 0)) return;
            e.Handled = true;

            var culture = CultureInfo.CurrentCulture.CompareInfo;
            for (int i = 1; i <= files.Items.Count; i++)
            {
                var item = (FileEntry)files.Items[(files.SelectedIndex + i) % files.Items.Count];
                if (!culture.IsPrefix(item.Name, text, CompareOptions.IgnoreCase)) continue;
                files.SelectedItems.Clear();
                files.SelectedItem = item;
                files.ScrollIntoView(item);
                files.UpdateLayout();
                var row = files.ItemContainerGenerator.ContainerFromItem(item) as ListViewItem;
                if (row != null) row.Focus();
                return;
            }
        }

        internal void HandleKeys(KeyEventArgs e)
        {
            var modifiers = Keyboard.Modifiers;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.F5) { if (!e.IsRepeat) RefreshLocation(); }
            else if (modifiers == ModifierKeys.Control && key == Key.N)
            {
                if (!e.IsRepeat) app.OpenExplorer(folder ?? DesktopFiles.Home);
            }
            else if (modifiers == ModifierKeys.Control && key == Key.L) { address.Focus(); address.SelectAll(); }
            else if (modifiers == ModifierKeys.Control && key == Key.F) { search.Focus(); search.SelectAll(); }
            else if (modifiers == ModifierKeys.Alt && key == Key.Left) Travel(-1);
            else if (modifiers == ModifierKeys.Alt && key == Key.Right) Travel(1);
            else if (modifiers == ModifierKeys.Alt && key == Key.Up) Up();
            else if (address.IsKeyboardFocusWithin || search.IsKeyboardFocusWithin) return;
            else if (key == Key.Delete && (modifiers == ModifierKeys.None || modifiers == ModifierKeys.Shift))
            {
                if (!e.IsRepeat)
                {
                    if (InRecycleBin) ChangeRecycledItems(Selection(), false);
                    else DeleteSelection(modifiers == ModifierKeys.Shift);
                }
            }
            else if (key == Key.Enter && !(Keyboard.FocusedElement is Button)) OpenSelected();
            else if (key == Key.Apps || (key == Key.F10 && modifiers == ModifierKeys.Shift)) ShowFileMenu();
            else if (modifiers == ModifierKeys.Control && key == Key.C) Copy(false);
            else if (modifiers == ModifierKeys.Control && key == Key.X) Copy(true);
            else if (modifiers == ModifierKeys.Control && key == Key.V) Paste();
            else return;
            e.Handled = true;
        }
    }
}
