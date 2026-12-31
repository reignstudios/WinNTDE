using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WinNTDE
{
    internal sealed class NetworkIndicator : IDisposable
    {
        private readonly Button button;
        private readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
        private bool busy, pending, disposed;
        private string displayed;

        internal NetworkIndicator(Button button)
        {
            this.button = button;
            try
            {
                NetworkChange.NetworkAddressChanged += Changed;
                NetworkChange.NetworkAvailabilityChanged += Changed;
            }
            catch (NetworkInformationException) { }
            // Signal strength and Internet access can change without an address change.
            timer.Interval = TimeSpan.FromSeconds(30);
            timer.Tick += (s, e) => Refresh();
            timer.Start();
            Refresh();
        }

        public void Dispose()
        {
            disposed = true;
            timer.Stop();
            NetworkChange.NetworkAddressChanged -= Changed;
            NetworkChange.NetworkAvailabilityChanged -= Changed;
        }

        private void Changed(object sender, EventArgs e)
        {
            if (!button.Dispatcher.HasShutdownStarted)
                button.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Refresh));
        }

        private void Refresh()
        {
            if (disposed) return;
            if (busy) { pending = true; return; }
            busy = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var state = new Status();
                try { state.Read(); }
                catch (Exception error) when (DesktopFiles.IsOperationError(error) || error is TypeLoadException ||
                    error is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                if (button.Dispatcher.HasShutdownStarted) return;
                button.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    busy = false;
                    if (disposed) return;
                    if (displayed != state.Text)
                    {
                        displayed = state.Text;
                        button.ToolTip = displayed;
                        AutomationProperties.SetName(button, displayed);
                        button.Content = state.Icon();
                    }
                    if (pending) { pending = false; Refresh(); }
                }));
            });
        }

        private sealed class Status
        {
            internal string Text = "Network status unavailable";
            private bool connected, wifi, limited;
            private int? signal;

            internal void Read()
            {
                var adapter = NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                    n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    n.NetworkInterfaceType != NetworkInterfaceType.Tunnel).OrderByDescending(n =>
                        n.GetIPProperties().GatewayAddresses.Count != 0).FirstOrDefault();
                if (adapter == null) { Text = "Disconnected"; return; }
                connected = true;
                wifi = adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                Text = wifi ? "Wi-Fi" : adapter.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? "Ethernet" : "Network";
                if (!string.Equals(Text, adapter.Name, StringComparison.OrdinalIgnoreCase)) Text += " · " + adapter.Name;
                if (SystemSettings.WindowsVersion.Major >= 6)
                {
                    object manager = null;
                    try
                    {
                        manager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), true));
                        int connectivity = (int)((dynamic)manager).GetConnectivity();
                        if (connectivity == 0) { connected = false; Text = "Disconnected"; return; }
                        limited = (connectivity & (0x40 | 0x400)) == 0; // NLM IPv4 / IPv6 Internet
                        Text += limited ? " · No Internet" : " · Internet access";
                    }
                    catch (Exception error) when (DesktopFiles.IsOperationError(error) ||
                        error is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                    finally { SystemSettings.Release(manager); }
                }
                Guid id;
                if (wifi && Guid.TryParse(adapter.Id, out id))
                {
                    signal = Wireless.SignalQuality(id);
                    if (signal.HasValue) Text += " · " + signal.Value + "% signal";
                }
            }

            internal UIElement Icon()
            {
                var canvas = new Canvas { Width = 22, Height = 20 };
                if (!connected)
                {
                    Draw(canvas, "M11,1 A9,9 0 1 1 10.99,1 M2,10 H20 M11,1 C4,6 4,14 11,19 C18,14 18,6 11,1 M2,1 L20,19");
                }
                else if (wifi)
                {
                    Draw(canvas, "M10.5,17 L11.5,17");
                    Draw(canvas, "M7,13 Q11,9.5 15,13", signal < 25);
                    Draw(canvas, "M4,9 Q11,3 18,9", signal < 50);
                    Draw(canvas, "M1,5 Q11,-3 21,5", signal < 75);
                }
                else Draw(canvas, "M2,2 H20 V14 H2 Z M11,14 V18 M6,18 H16");
                if (limited)
                {
                    var badge = new TextBlock { Text = "!", Width = 8, FontSize = 12, FontWeight = FontWeights.Bold,
                        TextAlignment = TextAlignment.Center, Foreground = Brushes.Black, Background = Brushes.Gold };
                    Canvas.SetLeft(badge, 14);
                    Canvas.SetTop(badge, 5);
                    canvas.Children.Add(badge);
                }
                return canvas;
            }

            private static void Draw(Canvas canvas, string data, bool dim = false)
            {
                var path = new Path { Data = Geometry.Parse(data), StrokeThickness = 1.7,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = dim ? 0.25 : 1 };
                path.SetResourceReference(Shape.StrokeProperty, "Text");
                canvas.Children.Add(path);
            }
        }
    }
}
