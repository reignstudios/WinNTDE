using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;

namespace WinNTDE
{
    // A temporary copy of the current shell performs the swap after its parent exits.
    // Neither the install path nor the list of replacement files comes from the command line.
    internal static class UpdateInstaller
    {
        internal const string ApplyCommand = "--apply-shell-update";
        internal const string StartedCommand = "--shell-updated";
        private const string Helper = "WinNTDE.Update.exe", Archive = "release.zip", Error = "error.txt";
        private static string Temp(string id) { return Path.Combine(Path.GetTempPath(), "WinNTDE-" + id); }
        private static string Signal(string id) { return @"Local\WinNTDE.Update." + id; }

        private static string CreateStage(string path)
        {
            if (Directory.Exists(path)) throw new IOException("The update staging folder already exists.");
            var directory = Directory.CreateDirectory(path);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot stage an update in a redirected directory.");
            return path;
        }

        internal static void Prepare(WinNTDERelease release, Action<EventWaitHandle> restart)
        {
            string id = Guid.NewGuid().ToString("N"), work = CreateStage(Temp(id));
            try
            {
                release.Download(Path.Combine(work, Archive));
                string helper = Path.Combine(work, Helper);
                File.Copy(Assembly.GetExecutingAssembly().Location, helper);
                var start = new ProcessStartInfo(helper, ApplyCommand + " " + id + " " + NativeDesktop.ProcessId +
                    " " + release.Version + " " + release.Hash) { UseShellExecute = false, WorkingDirectory = work };
                using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(id)))
                using (var commit = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(id) + ".commit"))
                using (var cancel = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(id) + ".cancel"))
                using (var helperProcess = Process.Start(start))
                {
                    try
                    {
                        var elapsed = Stopwatch.StartNew();
                        while (!ready.WaitOne(100))
                        {
                            if (helperProcess.HasExited)
                            {
                                string error = Path.Combine(work, Error);
                                throw new IOException(File.Exists(error) ? File.ReadAllText(error) : "The updater could not start.");
                            }
                            if (elapsed.Elapsed.TotalSeconds > 60) throw new TimeoutException("Update preparation timed out.");
                        }
                        restart(commit);
                        if (!commit.WaitOne(0)) throw new InvalidOperationException(WinNTDEUpdates.BusyMessage);
                    }
                    finally
                    {
                        if (!commit.WaitOne(0)) cancel.Set();
                    }
                }
            }
            catch
            {
                CleanTemp(id);
                throw;
            }
        }

        internal static int Apply(string[] args)
        {
            Guid token;
            int pid;
            Version version;
            if (args.Length != 5 || !Guid.TryParseExact(args[1], "N", out token) || !int.TryParse(args[2], out pid) ||
                !Version.TryParse(args[3], out version) || version <= typeof(App).Assembly.GetName().Version) return 1;
            string id = token.ToString("N"), work = Temp(id);
            if (!string.Equals(Assembly.GetExecutingAssembly().Location, Path.Combine(work, Helper),
                StringComparison.OrdinalIgnoreCase)) return 1;

            string stage = null;
            bool committed = false;
            try
            {
                using (var ready = EventWaitHandle.OpenExisting(Signal(id)))
                using (var commit = EventWaitHandle.OpenExisting(Signal(id) + ".commit"))
                using (var cancel = EventWaitHandle.OpenExisting(Signal(id) + ".cancel"))
                using (var parent = Process.GetProcessById(pid))
                {
                    string executable = parent.MainModule.FileName;
                    if (!string.Equals(Path.GetFileName(executable), UpdatePackage.Shell, StringComparison.OrdinalIgnoreCase) ||
                        AssemblyName.GetAssemblyName(executable).FullName != typeof(App).Assembly.FullName)
                        throw new InvalidOperationException("Cannot identify the running WinNTDE installation.");
                    string target = Path.GetDirectoryName(executable);
                    // Stage on the destination volume so File.Replace can make atomic backups.
                    stage = CreateStage(Path.Combine(target, ".WinNTDE-" + id));
                    string[] files = UpdatePackage.Extract(Path.Combine(work, Archive), args[4], version, target, stage);
                    foreach (string name in files)
                        if ((File.GetAttributes(Path.Combine(target, name)) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("Cannot replace " + name + " in this installation.");

                    // Keep the single-instance name alive across shutdown until the swap completes.
                    using (var instance = Mutex.OpenExisting(App.InstanceName))
                    {
                        ready.Set();
                        // A slow UI thread must not outlive the helper and then shut down alone.
                        while (!commit.WaitOne(200))
                            if (cancel.WaitOne(0) || (parent.HasExited && !commit.WaitOne(0))) return 1;
                        committed = true;
                        if (!parent.WaitForExit(30000)) throw new TimeoutException("WinNTDE did not exit. No files were changed.");
                        Install(target, stage, files, id, instance);
                    }
                    return 0;
                }
            }
            catch (Exception error)
            {
                if (committed) MessageBox.Show(error.Message, "WinNTDE update", MessageBoxButton.OK, MessageBoxImage.Error);
                else
                {
                    try { File.WriteAllText(Path.Combine(work, Error), error.Message); }
                    catch (Exception writeError) when (DesktopFiles.IsOperationError(writeError)) { }
                }
                return 1;
            }
            finally
            {
                if (stage != null) Clean(stage, UpdatePackage.Files);
            }
        }

        private static void Install(string target, string stage, string[] files, string id, Mutex instance)
        {
            var start = new ProcessStartInfo(Path.Combine(target, UpdatePackage.Shell), StartedCommand + " " + id)
                { UseShellExecute = false, WorkingDirectory = target };
            try
            {
                foreach (var name in files)
                    File.Replace(Path.Combine(stage, name), Path.Combine(target, name), Path.Combine(stage, name + ".bak"));
                using (var started = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(id) + ".started"))
                {
                    instance.Close();
                    using (var shell = Process.Start(start))
                    {
                        var elapsed = Stopwatch.StartNew();
                        while (!started.WaitOne(200))
                        {
                            if (shell.HasExited) throw new IOException("The new desktop exited during startup.");
                            if (elapsed.Elapsed.TotalSeconds > 60)
                            {
                                MessageBox.Show("Startup has not been confirmed. Backups are in " + stage, "WinNTDE update");
                                return;
                            }
                        }
                    }
                }
            }
            catch (Exception failure)
            {
                string recovery = null;
                for (int i = files.Length - 1; i >= 0; i--)
                {
                    string backup = Path.Combine(stage, files[i] + ".bak"), destination = Path.Combine(target, files[i]);
                    if (!File.Exists(backup)) continue;
                    try
                    {
                        if (File.Exists(destination)) File.Replace(backup, destination, null);
                        else File.Move(backup, destination);
                    }
                    catch (Exception error) when (DesktopFiles.IsOperationError(error))
                    {
                        recovery = "Some backups could not be restored. Check " + stage + ". " + error.Message;
                    }
                }
                instance.Close();
                using (Process.Start(start)) { }
                throw new IOException(failure.Message + Environment.NewLine + (recovery ?? "The previous version was restarted."));
            }
            foreach (var name in files) File.Delete(Path.Combine(stage, name + ".bak"));
        }

        internal static bool Started(string[] args)
        {
            Guid token;
            if (args.Length != 2 || args[0] != StartedCommand || !Guid.TryParseExact(args[1], "N", out token)) return false;
            string id = token.ToString("N");
            try
            {
                using (var started = EventWaitHandle.OpenExisting(Signal(id) + ".started")) started.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { } // Restarted after a rollback.
            ThreadPool.QueueUserWorkItem(_ => CleanTemp(id));
            return true;
        }

        private static void CleanTemp(string id)
        {
            string work = Temp(id);
            for (int i = 0; i < 20 && Directory.Exists(work); i++)
            {
                Clean(work, new[] { Archive, Error, Helper });
                if (Directory.Exists(work)) Thread.Sleep(250);
            }
        }

        private static void Clean(string directory, IEnumerable<string> names)
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
                foreach (string name in names) File.Delete(Path.Combine(directory, name));
                Directory.Delete(directory, false);
            }
            catch (Exception error) when (DesktopFiles.IsOperationError(error)) { }
        }
    }
}
