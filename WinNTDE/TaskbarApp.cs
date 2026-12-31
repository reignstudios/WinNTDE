using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Xml.Linq;

namespace WinNTDE
{
    // Identity groups windows. Target retains the original shortcut and its launch arguments.
    internal sealed class TaskbarApp
    {
        internal static readonly TaskbarApp Explorer = new TaskbarApp("shell:explorer", "File Explorer");
        internal static readonly TaskbarApp Settings = new TaskbarApp("shell:settings", "Settings");
        internal static readonly TaskbarApp Manager = new TaskbarApp("shell:tasks", "Task Manager");
        internal static readonly TaskbarApp Run = new TaskbarApp("shell:run", "Run");
        internal readonly string Id, Name;
        private readonly string target;
        internal bool CanLaunch { get { return !Id.StartsWith("process:", StringComparison.Ordinal); } }
        internal bool CanTogglePin { get { return CanLaunch && this != Explorer; } }
        internal bool Internal { get { return Id.StartsWith("shell:", StringComparison.Ordinal); } }

        private TaskbarApp(string id, string name, string target = null)
        {
            Id = id;
            Name = name;
            this.target = target;
        }

        internal bool Matches(TaskbarApp other)
        {
            return string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase) ||
                (target != null && string.Equals(target, other.target, StringComparison.OrdinalIgnoreCase));
        }

        internal static TaskbarApp Package(string appId, string name)
        {
            return new TaskbarApp("package:" + appId, name);
        }

        internal static TaskbarApp FromShortcut(string path, string name)
        {
            string destination = DesktopFiles.ShortcutTarget(path);
            return new TaskbarApp("file:" + (destination ?? path), name, path);
        }

        internal static TaskbarApp FromWindow(IntPtr hwnd, int pid, string title, Window runWindow)
        {
            if (pid == NativeDesktop.ProcessId)
            {
                var source = HwndSource.FromHwnd(hwnd);
                var window = source == null || !source.CheckAccess() ? null : source.RootVisual as Window;
                if (window is ExplorerWindow) return Explorer;
                if (window is SettingsWindow) return Settings;
                if (window is TaskManagerWindow) return Manager;
                if (window != null && window == runWindow) return Run;
                return new TaskbarApp("process:window" + hwnd, title);
            }

            // ApplicationFrameHost hosts windows for different packaged apps.
            if (SystemSettings.WindowsVersion >= new Version(6, 2))
            {
                IntPtr child = NativeDesktop.FindWindowEx(hwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                if (child != IntPtr.Zero) pid = NativeDesktop.WindowProcess(child);
            }
            try
            {
                string path = null;
                if (SystemSettings.WindowsVersion.Major >= 6)
                {
                    IntPtr process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
                    if (process != IntPtr.Zero)
                    {
                        try
                        {
                            var buffer = new StringBuilder(1024);
                            int size = buffer.Capacity;
                            if (SystemSettings.WindowsVersion >= new Version(6, 2) &&
                                GetApplicationUserModelId(process, ref size, buffer) == 0 && buffer.Length != 0)
                                return Package(buffer.ToString(), title);
                            size = buffer.Capacity;
                            if (QueryFullProcessImageName(process, 0, buffer, ref size)) path = buffer.ToString();
                        }
                        finally { CloseHandle(process); }
                    }
                }
                else using (var process = Process.GetProcessById(pid)) path = process.MainModule.FileName;
                if (!string.IsNullOrEmpty(path) &&
                    !string.Equals(Path.GetFileName(path), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                    return new TaskbarApp("file:" + path, Path.GetFileNameWithoutExtension(path), path);
            }
            catch (Exception error) when (DesktopFiles.IsOperationError(error) || error is EntryPointNotFoundException) { }
            return new TaskbarApp("process:" + pid, title);
        }

        internal void Launch()
        {
            if (target != null) DesktopFiles.OpenPath(target);
            else if (Id.StartsWith("package:", StringComparison.Ordinal)) StartAppCatalog.ActivatePackage(Id.Substring(8));
        }

        internal ImageSource ReadIcon()
        {
            return DesktopFiles.NamespaceIcon(target ?? (@"shell:AppsFolder\" + Id.Substring(8)));
        }

        internal XElement SavePin()
        {
            return new XElement("App", new XAttribute("Id", Id), new XAttribute("Name", Name),
                target == null ? null : new XAttribute("Target", target));
        }

        internal static TaskbarApp ReadPin(XElement element)
        {
            string id = (string)element.Attribute("Id"), name = (string)element.Attribute("Name");
            string path = (string)element.Attribute("Target");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;
            if (id == Explorer.Id) return Explorer;
            if (id == Settings.Id) return Settings;
            if (id == Manager.Id) return Manager;
            if (id == Run.Id) return Run;
            if (id.StartsWith("package:", StringComparison.Ordinal) && id.Length > 8) return new TaskbarApp(id, name);
            if (id.StartsWith("file:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(path))
                return new TaskbarApp(id, name, path);
            return null;
        }

        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint mask, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetApplicationUserModelId(IntPtr process, ref int size, StringBuilder id);
    }
}
