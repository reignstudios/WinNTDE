using System;
using System.Net;
using System.Threading;
using System.Windows;

namespace WinNTDE
{
    internal sealed class WinNTDEUpdates
    {
        internal const string BusyMessage = "Wait for file operations and Windows Update to finish, then try again.";
        internal bool Busy { get; private set; }
        internal string Status { get; private set; } = "";
        internal event EventHandler Changed;

        private void SetStatus(string text, bool busy = false)
        {
            Status = text;
            Busy = busy;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void Check(Window owner = null)
        {
            if (Busy) return;
            var app = (App)Application.Current;
            SetStatus("Checking GitHub for WinNTDE updates…", true);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var release = WinNTDERelease.Check();
                    if (app.Dispatcher.HasShutdownStarted) return;
                    app.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (release == null) SetStatus("WinNTDE is up to date.");
                        else Offer(app, owner, release);
                    }));
                }
                catch (Exception error)
                {
                    var web = error as WebException;
                    string reason = web != null && web.Status == WebExceptionStatus.SecureChannelFailure ?
                        "GitHub requires a secure connection with TLS 1.2 support." : error.Message;
                    if (!app.Dispatcher.HasShutdownStarted)
                        app.Dispatcher.BeginInvoke(new Action(() => SetStatus("Could not check for updates. " + reason)));
                }
            });
        }

        private void Offer(App app, Window owner, WinNTDERelease release)
        {
            string available = "WinNTDE " + release.Version.ToString(3) + " is available.";
            SetStatus(available, true);
            if ((owner != null && !owner.IsVisible) || MessageBox.Show(owner ?? app.MainWindow,
                available + "\n\nDownload and install it now? WinNTDE will close its windows and restart. " +
                "Other applications will stay open.", "WinNTDE update", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                SetStatus(available);
                return;
            }

            if (owner == null) app.OpenSettings("About");
            if (app.Updates.Busy || DesktopFiles.HasFileOperations)
            {
                SetStatus(BusyMessage);
                return;
            }
            SetStatus("Downloading and verifying WinNTDE " + release.Version.ToString(3) + "…", true);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    UpdateInstaller.Prepare(release, commit => app.Dispatcher.Invoke(new Action(() =>
                    {
                        if (app.Dispatcher.HasShutdownStarted || app.Updates.Busy || DesktopFiles.HasFileOperations) return;
                        commit.Set();
                        app.Shutdown();
                    })));
                }
                catch (Exception error)
                {
                    if (!app.Dispatcher.HasShutdownStarted)
                        app.Dispatcher.BeginInvoke(new Action(() => SetStatus("Could not install the update. " +
                            error.GetBaseException().Message)));
                }
            });
        }
    }
}
