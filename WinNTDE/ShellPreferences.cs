using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace WinNTDE
{
    internal sealed class FolderPin
    {
        internal readonly string Path, Alias;

        internal FolderPin(string path, string alias)
        {
            Path = path;
            Alias = alias;
        }

        internal static string NormalizePath(string path)
        {
            // Only absolute folders and UNC shares can be pinned. Drive roots already have buttons.
            if (string.IsNullOrEmpty(path) || (!path.StartsWith(@"\\", StringComparison.Ordinal) &&
                (path.Length < 3 || path[1] != ':' || path[2] != '\\'))) return null;
            path = path.TrimEnd('\\');
            return path.Length > 2 ? path : null;
        }

        internal static FolderPin Read(XElement element)
        {
            string path = NormalizePath((string)element.Attribute("Path"));
            string alias = (string)element.Attribute("Alias");
            if (path == null || string.IsNullOrWhiteSpace(alias)) return null;
            try
            {
                // Retain disconnected drives and shares without probing the filesystem.
                path = NormalizePath(System.IO.Path.GetFullPath(path));
                return path == null ? null : new FolderPin(path, alias);
            }
            catch (Exception error) when (DesktopFiles.IsOperationError(error)) { return null; }
        }
    }

    internal sealed class ShellPreferences
    {
        private readonly string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinNTDE", "preferences.xml");

        internal string Wallpaper { get; set; }
        internal bool LightTheme { get; set; }
        internal bool SyncWindowsTheme { get; set; } = true;
        internal bool ShowDesktopIcons { get; set; } = true;
        internal bool AlignLeft { get; set; }
        internal bool AutoHide { get; set; }
        internal bool Thumbnails { get; set; }
        internal bool ShowHidden { get; set; }
        internal bool Details { get; set; }
        internal string[] PinnedApps { get; set; }
        internal TaskbarApp[] TaskbarPins { get; set; } = new[] { TaskbarApp.Explorer };
        internal FolderPin[] PinnedFolders { get; private set; } = new FolderPin[0];
        internal event EventHandler Changed;

        internal ShellPreferences()
        {
            try
            {
                if (!File.Exists(file)) return;
                var values = XElement.Load(file);
                Wallpaper = (string)values.Element("Wallpaper");
                LightTheme = ReadBool(values, "LightTheme", false);
                SyncWindowsTheme = ReadBool(values, "SyncWindowsTheme", true);
                ShowDesktopIcons = ReadBool(values, "ShowDesktopIcons", true);
                AlignLeft = ReadBool(values, "AlignLeft", false);
                AutoHide = ReadBool(values, "AutoHide", false);
                Thumbnails = ReadBool(values, "Thumbnails", false);
                ShowHidden = ReadBool(values, "ShowHidden", false);
                Details = ReadBool(values, "Details", false);
                var folders = values.Element("PinnedFolders");
                if (folders != null) PinnedFolders = folders.Elements("Folder").Select(FolderPin.Read)
                    .Where(pin => pin != null).GroupBy(pin => pin.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First()).ToArray();
                var pins = values.Element("PinnedApps");
                if (pins != null) PinnedApps = pins.Elements("App").Select(app => app.Value)
                    .Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var taskbar = values.Element("TaskbarPins");
                if (taskbar != null) TaskbarPins = taskbar.Elements("App").Select(TaskbarApp.ReadPin)
                    .Where(pin => pin != null).GroupBy(pin => pin.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First()).ToArray();
                // Older preferences may have File Explorer unpinned.
                if (!IsPinned(TaskbarApp.Explorer))
                    TaskbarPins = new[] { TaskbarApp.Explorer }.Concat(TaskbarPins).ToArray();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (XmlException) { }
        }

        internal bool IsPinned(TaskbarApp app)
        {
            return TaskbarPins.Any(pin => pin.Matches(app));
        }

        internal void SaveFolderPins(FolderPin[] pins)
        {
            var previous = PinnedFolders;
            PinnedFolders = pins;
            try { Save(); }
            catch
            {
                PinnedFolders = previous;
                Changed?.Invoke(this, EventArgs.Empty);
                throw;
            }
        }

        private static bool ReadBool(XElement values, string name, bool fallback)
        {
            bool value;
            return bool.TryParse((string)values.Element(name), out value) ? value : fallback;
        }

        internal void Save()
        {
            if (Changed != null) Changed(this, EventArgs.Empty);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string pending = file + ".tmp";
            new XElement("Preferences", new XElement("Wallpaper", Wallpaper ?? ""), new XElement("LightTheme", LightTheme),
                new XElement("SyncWindowsTheme", SyncWindowsTheme), new XElement("ShowDesktopIcons", ShowDesktopIcons),
                new XElement("AlignLeft", AlignLeft), new XElement("AutoHide", AutoHide),
                new XElement("Thumbnails", Thumbnails), new XElement("Details", Details),
                new XElement("ShowHidden", ShowHidden),
                new XElement("PinnedFolders", PinnedFolders.Select(pin => new XElement("Folder",
                    new XAttribute("Path", pin.Path), new XAttribute("Alias", pin.Alias)))),
                new XElement("TaskbarPins", TaskbarPins.Select(pin => pin.SavePin())),
                PinnedApps == null ? null : new XElement("PinnedApps", PinnedApps.Select(key => new XElement("App", key)))).Save(pending);
            if (File.Exists(file)) File.Replace(pending, file, null);
            else File.Move(pending, file);
        }
    }
}
