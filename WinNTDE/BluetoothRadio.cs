using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Threading;

namespace WinNTDE
{
    internal static class BluetoothRadio
    {
        internal enum State { Unsupported, Missing, Disabled, Unknown, Off, On }

        // Late-bind the Windows 10 radio API so older systems can still load
        // the .NET 4.0 shell and use the classic Bluetooth device list.
        internal static State Refresh(bool? enabled, Dispatcher dispatcher, out string message)
        {
            message = null;
            if (SystemSettings.WindowsVersion.Major < 10) return State.Unsupported;
            try
            {
                var type = Type.GetType("Windows.Devices.Radios.Radio, Windows.Devices, ContentType=WindowsRuntime", false);
                if (type == null) return State.Unsupported;
                var kind = type.GetProperty("Kind");
                var state = type.GetProperty("State");
                var enumerate = type.GetMethod("GetRadiosAsync");
                var access = type.GetMethod("RequestAccessAsync");
                var change = type.GetMethod("SetStateAsync");
                if (kind == null || state == null || enumerate == null || access == null || change == null)
                    return State.Unsupported;
                var devices = (IEnumerable)WaitFor(enumerate, null);
                var radios = devices.Cast<object>().Where(r => kind.GetValue(r, null).ToString() == "Bluetooth").ToArray();
                if (radios.Length == 0) return State.Missing;

                if (enabled.HasValue)
                {
                    // Only initiate consent on the UI thread, and only for a user click.
                    var operation = dispatcher.Invoke(DispatcherPriority.Normal, new Func<object>(() => access.Invoke(null, null)));
                    if (operation == null || !Allowed(Complete(access, operation), out message))
                        return CurrentState(radios, state);

                    string desired = enabled.Value ? "On" : "Off";
                    var value = Enum.Parse(state.PropertyType, desired);
                    foreach (var radio in radios)
                    {
                        string current = state.GetValue(radio, null).ToString();
                        if (current == desired || (current != "On" && current != "Off")) continue;
                        if (!Allowed(WaitFor(change, radio, value), out message)) break;
                    }

                    // Allowed means Windows accepted the request. Hardware can take
                    // a moment to switch, or a physical switch can prevent it.
                    for (int i = 0; message == null; i++)
                    {
                        var states = radios.Select(r => state.GetValue(r, null).ToString()).ToArray();
                        if (states.Contains(desired) && states.All(s => s == desired || s == "Disabled")) break;
                        if (i == 30)
                        {
                            message = "Windows has not confirmed the Bluetooth change.";
                            break;
                        }
                        Thread.Sleep(100);
                    }
                }
                return CurrentState(radios, state);
            }
            catch (TargetInvocationException error)
            {
                throw new InvalidOperationException("Could not access Bluetooth. " + error.GetBaseException().Message, error);
            }
        }

        private static State CurrentState(object[] radios, PropertyInfo property)
        {
            var states = radios.Select(r => property.GetValue(r, null).ToString()).ToArray();
            if (states.Contains("On")) return State.On;
            if (states.Contains("Off")) return State.Off;
            return states.All(s => s == "Disabled") ? State.Disabled : State.Unknown;
        }

        private static bool Allowed(object result, out string message)
        {
            message = null;
            switch (result.ToString())
            {
                case "Allowed": return true;
                case "DeniedByUser": message = "Permission to change Bluetooth was denied."; break;
                default: message = "Windows does not allow this app to change Bluetooth."; break;
            }
            return false;
        }

        private static object WaitFor(MethodInfo method, object target, params object[] args)
        {
            return Complete(method, method.Invoke(target, args));
        }

        // IAsyncOperation<T> and IAsyncInfo are projected at runtime on Windows 10+.
        // This bounded wait runs on the Settings worker, never on the dispatcher.
        private static object Complete(MethodInfo method, object operation)
        {
            var info = method.ReturnType.GetInterface("Windows.Foundation.IAsyncInfo");
            var status = info?.GetProperty("Status");
            var results = method.ReturnType.GetMethod("GetResults");
            if (status == null || results == null || operation == null)
                throw new InvalidOperationException("Windows could not start the Bluetooth request.");
            var elapsed = Stopwatch.StartNew();
            while (status.GetValue(operation, null).ToString() == "Started")
            {
                if (elapsed.ElapsedMilliseconds >= 30000)
                {
                    info.GetMethod("Cancel")?.Invoke(operation, null);
                    throw new InvalidOperationException("Windows did not respond to the Bluetooth request.");
                }
                Thread.Sleep(40);
            }
            return results.Invoke(operation, null);
        }
    }
}
