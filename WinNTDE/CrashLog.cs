using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace WinNTDE
{
    internal static class CrashLog
    {
        internal static volatile string LastFolder;
        private static int written;

        internal static void Write(string source, object exception)
        {
            if (Interlocked.Exchange(ref written, 1) != 0) return;
            try
            {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WinNTDE", "Logs");
                Directory.CreateDirectory(directory);
                DateTime utc = DateTime.UtcNow;
                int processId;
                using (var process = Process.GetCurrentProcess()) processId = process.Id;
                string file = "crash-" + utc.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + "-" + processId + ".log";
                File.WriteAllText(Path.Combine(directory, file),
                    "WinNTDE " + typeof(App).Assembly.GetName().Version + Environment.NewLine +
                    "Time (UTC): " + utc.ToString("O", CultureInfo.InvariantCulture) + Environment.NewLine +
                    "Source: " + source + Environment.NewLine +
                    "Last folder requested: " + (LastFolder ?? "(none)") + Environment.NewLine +
                    Environment.NewLine + (exception ?? "No exception details available."));
            }
            catch
            {
                // Preserve the original crash if the log cannot be written.
                Interlocked.Exchange(ref written, 0);
            }
        }
    }
}
