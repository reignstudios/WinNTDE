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
    internal sealed class ExplorerWindow : Window
    {
        private readonly App app = (App)Application.Current;
        private readonly List<string> history = new List<string>();
        private readonly TextBox address = new TextBox();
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
        private bool CanDragFiles { get { return folder != null && !pending && !fileOperation && !InRecycleBin; } }

        internal ExplorerWindow(string initialPath)
        {
            Title = "File Explorer";
            Icon = DesktopFiles.FolderIcon;
            Width = 970;
            Height = 620;
            MinWidth = 440;
            MinHeight = 250;
            NativeDesktop.ThemeWindow(this);

            var root = new DockPanel();
            Content = root;
            var navigation = new DockPanel { Margin = new Thickness(8) };
            DockPanel.SetDock(navigation, Dock.Top);
            root.Children.Add(navigation);
            back = AddButton(navigation, "‹", "Back", () => Travel(-1));
            forward = AddButton(navigation, "›", "Forward", () => Travel(1));
            up = AddButton(navigation, "↑", "Parent folder", Up);
            AddButton(navigation, "↻", "Refresh", Reload);
            System.Windows.Automation.AutomationProperties.SetName(address, "Folder path");
            address.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Navigate(address.Text); e.Handled = true; }
                if (e.Key == Key.Escape) { address.Text = InRecycleBin ? RecycleBin.DisplayName : folder; files.Focus(); }
            };
            navigation.Children.Add(address);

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

            var side = new StackPanel { Margin = new Thickness(8) };
            var sidebar = new ScrollViewer { Width = 148, Content = side, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            sidebar.SetResourceReference(BackgroundProperty, "Panel");
            DockPanel.SetDock(sidebar, Dock.Left);
            root.Children.Add(sidebar);

            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddPlace(side, added, "Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddPlace(side, added, "Documents", DesktopFiles.Home);
            AddPlace(side, added, "Downloads", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
            AddPlace(side, added, "Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            AddPlace(side, added, "Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
            AddPlace(side, added, "Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
            AddPlace(side, added, "Home", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            AddPlace(side, added, RecycleBin.DisplayName, RecycleBin.Location, false);
            foreach (var drive in DriveInfo.GetDrives())
            {
                string path = drive.Name;
                var button = AddPlace(side, added, path, path, false);
                if (button == null) continue;
                button.PreviewMouseRightButtonUp += (s, e) =>
                {
                    e.Handled = true;
                    if (!ShellFileMenu.Show(this, new[] { path }, () => Navigate(path)))
                        MessageBox.Show(this, "Windows could not open the system menu for " + path + ".", "Drive menu",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                };
            }

            DockPanel.SetDock(status, Dock.Bottom);
            status.SetResourceReference(ForegroundProperty, "Muted");
            root.Children.Add(status);
            root.Children.Add(files);
            VirtualizingStackPanel.SetVirtualizationMode(files, VirtualizationMode.Recycling);
            SelectionRectangle.Attach(files);
            files.SelectionChanged += (s, e) => { if (!pending) UpdateStatus(); };
            files.PreviewMouseLeftButtonDown += PrepareFileDrag;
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
            App.AddMenuItem(folderMenu, "Paste", Paste);
            App.AddMenuItem(folderMenu, "Refresh", Reload);
            recycleMenu = App.Menu();
            App.AddMenuItem(recycleMenu, "Refresh", Reload);
            files.ContextMenu = folderMenu;

            PreviewKeyDown += HandleKeys;
            PreviewTextInput += HandleNameInput;
            refresh.Tick += (s, e) =>
            {
                if (pending || fileOperation) return;
                refresh.Stop();
                Reload();
            };
            RecycleBin.Changed += RecycleBinChanged;
            Closed += (s, e) =>
            {
                closed = true;
                request++;
                refresh.Stop();
                if (watcher != null) watcher.Dispose();
                app.Preferences.Changed -= PreferencesChanged;
                RecycleBin.Changed -= RecycleBinChanged;
            };
            app.Preferences.Changed += PreferencesChanged;
            CreateView();
            Navigate(string.IsNullOrEmpty(initialPath) ? DesktopFiles.Home : initialPath);
        }

        private static Button AddButton(Panel bar, string text, string help, Action action)
        {
            var button = new Button { Content = text, ToolTip = help, Margin = new Thickness(0, 0, 5, 0) };
            System.Windows.Automation.AutomationProperties.SetName(button, help);
            if (action != null) button.Click += (s, e) => action();
            bar.Children.Add(button);
            return button;
        }

        private Button AddPlace(StackPanel side, HashSet<string> added, string title, string path, bool check = true)
        {
            if (string.IsNullOrEmpty(path) || (check && !Directory.Exists(path)) || !added.Add(path)) return null;
            var button = new Button { Content = title, ToolTip = path, Margin = new Thickness(0, 0, 0, 4) };
            button.Click += (s, e) => Navigate(path);
            side.Children.Add(button);
            return button;
        }

        private void PreferencesChanged(object sender, EventArgs e)
        {
            bool details = app.Preferences.Details;
            bool thumbnails = app.Preferences.Thumbnails;
            if (details == shownDetails && thumbnails == shownThumbnails) return;
            CreateView();
            Reload();
        }

        private bool shownDetails, shownThumbnails;

        private void CreateView()
        {
            shownDetails = app.Preferences.Details;
            shownThumbnails = app.Preferences.Thumbnails;
            var row = new FrameworkElementFactory(typeof(StackPanel));
            row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            var icon = new FrameworkElementFactory(typeof(Image));
            icon.SetValue(WidthProperty, shownThumbnails ? 56.0 : 22.0);
            icon.SetValue(HeightProperty, shownThumbnails ? 44.0 : 22.0);
            icon.SetValue(MarginProperty, new Thickness(2, 2, 8, 2));
            icon.SetBinding(Image.SourceProperty, new Binding("Icon"));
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
            thumbnails.Click += (s, e) => { app.Preferences.Thumbnails = thumbnails.IsChecked; app.SavePreferences(this); };
            menu.Items.Add(new Separator());
            menu.Items.Add(thumbnails);
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }

        private void SetView(bool details)
        {
            app.Preferences.Details = details;
            app.SavePreferences(this);
        }

        private void Navigate(string path)
        {
            DesktopFiles.Try(this, () =>
            {
                string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                if (expanded.Equals(RecycleBin.Location, StringComparison.OrdinalIgnoreCase) ||
                    expanded.Equals(RecycleBin.DisplayName, StringComparison.CurrentCultureIgnoreCase))
                {
                    LoadFolder(RecycleBin.Location, -1);
                    return;
                }
                string target = Path.GetFullPath(expanded);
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
            if (parent != null) Navigate(parent.FullName);
        }

        private void Reload()
        {
            if (folder != null && !pending && !fileOperation) LoadFolder(folder, historyIndex);
        }

        private void LoadFolder(string path, int index, string selectPath = null)
        {
            if (fileOperation) return;
            CrashLog.LastFolder = path;
            dragItems = null;
            int generation = ++request;
            bool thumbnails = app.Preferences.Thumbnails;
            bool details = app.Preferences.Details;
            bool recycle = path == RecycleBin.Location;
            pending = true;
            UpdateCommands();
            status.Text = "Loading " + (recycle ? RecycleBin.DisplayName : path);
            Action load = () =>
            {
                try
                {
                    if (generation != request) return;
                    var source = recycle ? RecycleBin.Read(details) : DesktopFiles.ReadFolder(path, thumbnails, details);
                    var entries = source.TakeWhile(item => generation == request)
                        .OrderByDescending(item => item.IsFolder)
                        .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                    if (generation != request) return;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation != request) return;
                        pending = false;
                        if (details != app.Preferences.Details || thumbnails != app.Preferences.Thumbnails)
                        {
                            LoadFolder(path, index, selectPath);
                            return;
                        }
                        CommitFolder(path, index, entries);
                        if (selectPath == null) return;
                        var renamed = entries.FirstOrDefault(item => string.Equals(item.Path, selectPath, StringComparison.Ordinal));
                        if (renamed == null) return;
                        files.SelectedItem = renamed;
                        files.ScrollIntoView(renamed);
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
            string name = InRecycleBin ? RecycleBin.DisplayName : Path.GetFileName(path);
            Title = (name.Length == 0 ? path : name) + " | File Explorer";
            files.ItemsSource = entries;
            if (!changed)
                foreach (var item in entries.Where(item => selected.Contains(item.Path))) files.SelectedItems.Add(item);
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
                    if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        Interlocked.Exchange(ref refreshQueued, 0);
                        if (!ReferenceEquals(watcher, sender)) return;
                        refresh.Stop();
                        refresh.Start();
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
            status.Text = InRecycleBin && total == 0 ? "The Recycle Bin is empty." :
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

        private void RecycleBinChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (closed || !InRecycleBin) return;
                refresh.Stop();
                refresh.Start();
            }));
        }

        private FileEntry[] Selection() { return files.SelectedItems.Cast<FileEntry>().ToArray(); }

        private void PrepareFileDrag(object sender, MouseButtonEventArgs e)
        {
            dragItems = null;
            if (!CanDragFiles || e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None) return;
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
            if (!CanDragFiles || e.LeftButton != MouseButtonState.Pressed)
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
            DesktopFiles.Try(this, () => DragDrop.DoDragDrop(files, data, DragDropEffects.Copy));
        }

        private void OpenSelected()
        {
            if (pending || fileOperation || InRecycleBin) return;
            var item = files.SelectedItem as FileEntry;
            if (item == null) return;
            if (item.IsFolder) Navigate(item.Path);
            else DesktopFiles.Try(this, () => DesktopFiles.Open(item));
        }

        private void Copy(bool move)
        {
            if (pending || fileOperation || InRecycleBin) return;
            var selected = Selection();
            if (selected.Length != 0) DesktopFiles.Try(this, () => DesktopFiles.PutOnClipboard(selected, move));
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
            DesktopFiles.LaunchAsync(this, operation, () =>
            {
                if (closed) return;
                shellOperation = false;
                UpdateCommands();
                if (string.Equals(folder, operationFolder, StringComparison.OrdinalIgnoreCase))
                    refresh.Start();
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
            if (ShellFileMenu.Show(this, selected.Select(item => item.Path).ToArray(),
                selected.Length == 1 && selected[0].IsFolder ? (Action)OpenSelected : null)) return;
            var menu = App.Menu();
            if (selected.Length == 1) App.AddMenuItem(menu, "Open", OpenSelected);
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
            if (!ShellFileMenu.ShowFolderBackground(this, folder, sysMenu, Paste))
                MessageBox.Show(this, "Windows could not open this folder’s system menu.", "Sys-Menu", MessageBoxButton.OK, MessageBoxImage.Warning);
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

            var prompt = new Window { Owner = this, Title = item.IsFolder ? "Rename folder" : "Rename file", Width = 420,
                SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
            NativeDesktop.ThemeWindow(prompt);
            prompt.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var content = new StackPanel { Margin = new Thickness(16) };
            var name = new TextBox { Text = existingName, Margin = new Thickness(0, 0, 0, 14) };
            System.Windows.Automation.AutomationProperties.SetName(name, "New name");
            content.Children.Add(new TextBlock { Text = "New name", Margin = new Thickness(0, 0, 0, 6) });
            content.Children.Add(name);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var confirm = new Button { Content = "Rename", IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
            confirm.Click += (s, e) =>
            {
                if (DesktopFiles.Try(prompt, () => renamedPath = DesktopFiles.Rename(item, name.Text)))
                    prompt.DialogResult = true;
                else name.Focus();
            };
            buttons.Children.Add(confirm);
            buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true });
            content.Children.Add(buttons);
            prompt.Content = content;
            prompt.Loaded += (s, e) =>
            {
                name.Focus();
                int nameLength = item.IsFolder ? existingName.Length : Path.GetFileNameWithoutExtension(existingName).Length;
                name.Select(0, nameLength == 0 ? existingName.Length : nameLength);
            };

            fileOperation = true;
            UpdateCommands();
            try { prompt.ShowDialog(); }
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
            var prompt = new Window { Owner = this, Title = title, Width = 420, SizeToContent = SizeToContent.Height,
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

        private void HandleNameInput(object sender, TextCompositionEventArgs e)
        {
            if (pending || fileOperation || address.IsKeyboardFocusWithin || files.Items.Count == 0 ||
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

        private void HandleKeys(object sender, KeyEventArgs e)
        {
            var modifiers = Keyboard.Modifiers;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.F5) Reload();
            else if (modifiers == ModifierKeys.Control && key == Key.N)
            {
                if (!e.IsRepeat) app.OpenExplorer(folder ?? DesktopFiles.Home);
            }
            else if (modifiers == ModifierKeys.Control && key == Key.L) { address.Focus(); address.SelectAll(); }
            else if (modifiers == ModifierKeys.Alt && key == Key.Left) Travel(-1);
            else if (modifiers == ModifierKeys.Alt && key == Key.Right) Travel(1);
            else if (modifiers == ModifierKeys.Alt && key == Key.Up) Up();
            else if (address.IsKeyboardFocusWithin) return;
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
