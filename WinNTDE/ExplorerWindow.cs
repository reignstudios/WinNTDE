using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace WinNTDE
{
    internal sealed partial class ExplorerWindow : Window
    {
        public static readonly RoutedCommand MoveTab = new RoutedCommand();
        private readonly App app = (App)Application.Current;
        private readonly ScrollViewer sidebar;
        private ExplorerTab active;
        private bool closed;

        internal ExplorerWindow(string initialPath, string selectPath = null)
        {
            InitializeComponent();
            NativeDesktop.ThemeWindow(this);
            Icon = DesktopFiles.FolderIcon;
            sidebar = CreateSidebar();
            CommandBindings.Add(new CommandBinding(MoveTab, MoveCurrentTab, (s, e) =>
            {
                int index = NeighborIndex(e.Parameter);
                e.CanExecute = active != null && index >= 0 && index < Tabs.Items.Count;
            }));
            app.Preferences.Changed += PreferencesChanged;
            PreviewKeyDown += HandleKeys;
            PreviewTextInput += (s, e) => active?.HandleNameInput(e);
            Closed += (s, e) =>
            {
                closed = true;
                app.Preferences.Changed -= PreferencesChanged;
                foreach (ExplorerTab tab in Tabs.Items) tab.Dispose();
            };
            var first = AddTab();
            if (selectPath == null) first.Navigate(string.IsNullOrEmpty(initialPath) ? DesktopFiles.Home : initialPath);
            else first.LoadFolder(initialPath, -1, selectPath);
        }

        private ExplorerTab AddTab()
        {
            var tab = new ExplorerTab(this);
            Tabs.Items.Add(tab);
            Tabs.SelectedItem = tab;
            return tab;
        }

        private int NeighborIndex(object direction)
        {
            return Tabs.SelectedIndex + (Equals(direction, "Left") ? -1 : 1);
        }

        private void MoveCurrentTab(object sender, ExecutedRoutedEventArgs e)
        {
            int index = Tabs.SelectedIndex;
            int neighbor = NeighborIndex(e.Parameter);
            if (index < 0 || neighbor < 0 || neighbor >= Tabs.Items.Count) return;
            // Move the neighbor so the selected tab stays attached to its sidebar and file list.
            object other = Tabs.Items[neighbor];
            Tabs.Items.RemoveAt(neighbor);
            Tabs.Items.Insert(index, other);
            CommandManager.InvalidateRequerySuggested();
            active.BringIntoView();
        }

        internal void OpenTab(string path)
        {
            // Paths from the file list and sidebar are literal, even if they contain %variable%.
            if (!closed) AddTab().LoadFolder(path, -1);
        }

        private void CloseTab(ExplorerTab tab)
        {
            if (closed || !Tabs.Items.Contains(tab)) return;
            if (Tabs.Items.Count == 1)
            {
                Close();
                return;
            }
            if (tab == active)
            {
                int index = Tabs.SelectedIndex;
                Tabs.SelectedIndex = index + 1 < Tabs.Items.Count ? index + 1 : index - 1;
            }
            Tabs.Items.Remove(tab);
            CommandManager.InvalidateRequerySuggested();
            tab.Dispose();
        }

        private void TabChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.OriginalSource != Tabs || closed) return;
            active?.Deactivate();
            active = Tabs.SelectedItem as ExplorerTab;
            if (active == null) return;
            active.Activate(sidebar);
            CommandManager.InvalidateRequerySuggested();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (closed || active == null) return;
                active.BringIntoView();
                if (IsActive) active.FocusList();
            }));
        }

        private void PreferencesChanged(object sender, EventArgs e)
        {
            RefreshFolderPins();
            active?.ApplyViewPreferences();
        }

        private void NewTabClick(object sender, RoutedEventArgs e)
        {
            OpenTab(homePath);
        }

        private void CloseTabClick(object sender, RoutedEventArgs e)
        {
            CloseTab((ExplorerTab)((Button)sender).TemplatedParent);
        }

        private void TabMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            CloseTab((ExplorerTab)((Border)sender).TemplatedParent);
        }

        private void ScrollTabs(object sender, MouseWheelEventArgs e)
        {
            var viewer = (ScrollViewer)sender;
            viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset - e.Delta);
            e.Handled = true;
        }

        private void TabStripResized(object sender, ScrollChangedEventArgs e)
        {
            if (e.ViewportWidthChange < 0) active?.BringIntoView();
        }

        private void ScrollTabsLeft(object sender, RoutedEventArgs e)
        {
            var viewer = (ScrollViewer)((Button)sender).TemplatedParent;
            viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset - active.ActualWidth);
        }

        private void ScrollTabsRight(object sender, RoutedEventArgs e)
        {
            var viewer = (ScrollViewer)((Button)sender).TemplatedParent;
            viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset + active.ActualWidth);
        }

        private void HandleKeys(object sender, KeyEventArgs e)
        {
            if (active == null || closed) return;
            var modifiers = Keyboard.Modifiers;
            if (modifiers == ModifierKeys.Control && e.Key == Key.T)
            {
                if (!e.IsRepeat) OpenTab(homePath);
            }
            else if (modifiers == ModifierKeys.Control && e.Key == Key.W)
            {
                if (!e.IsRepeat) CloseTab(active);
            }
            else if (e.Key == Key.Tab && (modifiers == ModifierKeys.Control ||
                modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
            {
                int count = Tabs.Items.Count;
                int step = modifiers == ModifierKeys.Control ? 1 : -1;
                Tabs.SelectedIndex = (Tabs.SelectedIndex + count + step) % count;
            }
            else
            {
                active.HandleKeys(e);
                return;
            }
            e.Handled = true;
        }

        internal void PromptName(string title, string existingName, bool selectAll, Action<string> renameItem)
        {
            var prompt = new Window { Owner = this, Title = title, Width = 420,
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
                if (DesktopFiles.Try(prompt, () => renameItem(name.Text)))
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
                int nameLength = selectAll ? existingName.Length : Path.GetFileNameWithoutExtension(existingName).Length;
                name.Select(0, nameLength == 0 ? existingName.Length : nameLength);
            };

            prompt.ShowDialog();
        }
    }
}
