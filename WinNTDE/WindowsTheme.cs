using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Microsoft.Win32;

namespace WinNTDE
{
    internal static class WindowsTheme
    {
        private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        internal static readonly bool CanSync = Environment.OSVersion.Version >= new Version(10, 0, 17763);

        internal static void Apply(bool light, bool sync)
        {
            if (!CanSync) return;
            bool highContrast = SystemParameters.HighContrast;
            if (sync && !highContrast)
            {
                try
                {
                    using (var key = Registry.CurrentUser.CreateSubKey(Personalize))
                    {
                        int mode = light ? 1 : 0;
                        foreach (var name in new[] { "AppsUseLightTheme", "SystemUsesLightTheme" })
                            if (!Equals(key.GetValue(name), mode)) key.SetValue(name, mode, RegistryValueKind.DWord);
                    }
                    // Also announce the preference at shell startup when the saved values already match.
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        IntPtr result;
                        SendMessageTimeout(NativeDesktop.Broadcast, NativeDesktop.SettingChanged, IntPtr.Zero,
                            "ImmersiveColorSet", 2, 200, out result);
                    });
                }
                catch (Exception error) when (DesktopFiles.IsOperationError(error))
                {
                    Trace.TraceWarning("Could not synchronize Windows colors: {0}", error.Message);
                }
            }

            // These optional UXTheme exports affect this process only. Ordinal 135
            // had a different signature before Windows 10 1903.
            if (Environment.OSVersion.Version.Build < 18362) return;
            try
            {
                SetPreferredAppMode(highContrast ? AppMode.Default : light ? AppMode.ForceLight : AppMode.ForceDark);
                FlushMenuThemes();
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
        }

        private enum AppMode { Default, AllowDark, ForceDark, ForceLight }
        [DllImport("uxtheme.dll", EntryPoint = "#135", ExactSpelling = true)]
        private static extern AppMode SetPreferredAppMode(AppMode mode);
        [DllImport("uxtheme.dll", EntryPoint = "#136", ExactSpelling = true)]
        private static extern void FlushMenuThemes();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr param, string setting,
            uint flags, uint timeout, out IntPtr result);
    }
}
