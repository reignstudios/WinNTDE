using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace WinNTDE
{
    internal static class RecycleBin
    {
        internal const string Location = "shell:RecycleBinFolder";
        internal const string DisplayName = "Recycle Bin";
        private const int RecycleBinFolder = 10;
        private static readonly Guid TransferHandler = new Guid("D5E346A1-F753-4932-B403-4574800E2498");
        internal static event EventHandler Changed;

        internal static FileEntry[] Read(bool details)
        {
            var entries = new List<FileEntry>();
            VisitItems(item => entries.Add(ReadItem(item, details)));
            return entries.ToArray();
        }

        private static void VisitItems(Action<object> visit)
        {
            object shell = null, folder = null, items = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true));
                folder = ((dynamic)shell).NameSpace(RecycleBinFolder);
                if (folder == null) throw new IOException("Windows could not open the Recycle Bin.");
                items = ((dynamic)folder).Items();
                int count = ((dynamic)items).Count;
                for (int i = 0; i < count; i++)
                {
                    object item = null;
                    try
                    {
                        item = ((dynamic)items).Item(i);
                        if (item == null) continue;
                        visit(item);
                    }
                    catch (COMException) { } // A recycled item can disappear while the folder is being read.
                    finally { SystemSettings.Release(item); }
                }
            }
            finally
            {
                SystemSettings.Release(items);
                SystemSettings.Release(folder);
                SystemSettings.Release(shell);
            }
        }

        internal static void ApplySelection(string[] paths, bool restore)
        {
            // Resolve the selected recycle paths again in the worker's apartment.
            // Display names and original paths can both occur more than once.
            var wanted = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0) return;
            if (wanted.Contains(null) || wanted.Contains("") || wanted.Count != paths.Length)
                throw new IOException("The selected Recycle Bin items could not be identified.");
            var ids = new List<IntPtr>();
            IntPtr root = IntPtr.Zero;
            try
            {
                Marshal.ThrowExceptionForHR(SHGetSpecialFolderLocation(IntPtr.Zero, RecycleBinFolder, out root));
                VisitItems(item =>
                {
                    string path = ((dynamic)item).Path;
                    if (!wanted.Contains(path)) return;
                    if (SystemSettings.WindowsVersion.Major < 6)
                        ((dynamic)item).InvokeVerb(restore ? "undelete" : "delete");
                    else
                    {
                        IntPtr id;
                        Marshal.ThrowExceptionForHR(SHGetIDListFromObject(item, out id));
                        if (id == IntPtr.Zero) throw new IOException("Windows could not identify the recycled item.");
                        ids.Add(id);
                        if (!ILIsParent(root, id, true)) throw new IOException("The selection is no longer in the Recycle Bin.");
                    }
                    wanted.Remove(path);
                });
                if (wanted.Count != 0) throw new IOException("The Recycle Bin changed. Refresh and try again.");
                if (ids.Count == 0) return;
                if (restore) ShellFileMenu.RestoreRecycledItems(ids.ToArray());
                else DeleteRecycledItems(ids.ToArray());
            }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException error)
            {
                throw new IOException("Windows could not access the Recycle Bin.", error);
            }
            finally
            {
                foreach (var id in ids) Marshal.FreeCoTaskMem(id);
                Marshal.FreeCoTaskMem(root);
                NotifyChanged();
            }
        }

        private static void DeleteRecycledItems(IntPtr[] ids)
        {
            // Use the validated shell items, including their recycle metadata. The
            // context menu's delete verb prompts again even after our confirmation.
            object items = null;
            IFileOperation operation = null;
            try
            {
                Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)ids.Length, ids, out items));
                operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true));
                const uint NoConfirmation = 0x10, NoConnectedElements = 0x2000;
                operation.SetOperationFlags(NoConfirmation | NoConnectedElements);
                operation.DeleteItems(items);
                operation.PerformOperations();
            }
            finally
            {
                SystemSettings.Release(operation);
                SystemSettings.Release(items);
            }
        }

        private static FileEntry ReadItem(dynamic item, bool details)
        {
            string name = item.Name;
            string path = item.Path;
            bool isFolder = item.IsFolder;
            if (!details) return new FileEntry(name, path, isFolder);

            try
            {
                string kind = item.Type;
                object date = item.ModifyDate;
                string modified = date is DateTime ? ((DateTime)date).ToString("g", CultureInfo.CurrentCulture) : null;
                long size = isFolder ? 0 : Convert.ToInt64(item.Size, CultureInfo.InvariantCulture);
                return new FileEntry(name, path, isFolder, kind, modified,
                    !isFolder && size >= 0 ? (size / 1024.0).ToString("N1") + " KB" : null);
            }
            catch (COMException) { return new FileEntry(name, path, isFolder); }
        }

        internal static void MoveToBin(string[] paths)
        {
            try
            {
                if (SystemSettings.WindowsVersion.Major < 6)
                {
                    DesktopFiles.Delete(paths, true);
                    return;
                }

                // RecycleItem requests a recycle operation directly and has no permanent-delete fallback.
                IShellItem bin = OpenShellItem(Location);
                try
                {
                    foreach (string path in paths) RecycleItem(path, bin);
                }
                finally { SystemSettings.Release(bin); }
            }
            finally { NotifyChanged(); }
        }

        private static void RecycleItem(string path, IShellItem bin)
        {
            IShellItem item = null, parent = null, destination = null;
            ITransferSource transfer = null;
            try
            {
                item = OpenShellItem(path);
                parent = item.GetParent();
                Guid handler = TransferHandler;
                Guid id = typeof(ITransferSource).GUID;
                transfer = parent.BindToHandler(IntPtr.Zero, ref handler, ref id);
                transfer.RecycleItem(item, bin, 0, out destination);
                if (destination == null) throw new IOException("Windows did not return a recycled item.");
            }
            catch (COMException error)
            {
                throw new IOException("Windows could not move \"" + Path.GetFileName(path) + "\" to the Recycle Bin.", error);
            }
            finally
            {
                SystemSettings.Release(destination);
                SystemSettings.Release(transfer);
                SystemSettings.Release(parent);
                SystemSettings.Release(item);
            }
        }

        internal static void Empty()
        {
            try
            {
                const uint NoConfirmation = 1, NoSound = 4;
                Marshal.ThrowExceptionForHR(SHEmptyRecycleBin(IntPtr.Zero, null, NoConfirmation | NoSound));
            }
            finally { NotifyChanged(); }
        }

        private static void NotifyChanged()
        {
            if (Changed != null) Changed(null, EventArgs.Empty);
        }

        private static IShellItem OpenShellItem(string path)
        {
            Guid id = typeof(IShellItem).GUID;
            IShellItem item;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out item));
            return item;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, out IShellItem item);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHEmptyRecycleBin(IntPtr owner, string root, uint flags);

        [DllImport("shell32.dll")]
        private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out IntPtr id);
        [DllImport("shell32.dll")] private static extern bool ILIsParent(IntPtr parent, IntPtr child, bool immediate);
        [DllImport("shell32.dll")] private static extern int SHGetSpecialFolderLocation(IntPtr owner, int folder, out IntPtr id);
        [DllImport("shell32.dll")]
        private static extern int SHCreateShellItemArrayFromIDLists(uint count,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] ids, [MarshalAs(UnmanagedType.IUnknown)] out object items);

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            void Advise();
            void Unadvise();
            void SetOperationFlags(uint flags);
            void SetProgressMessage();
            void SetProgressDialog();
            void SetProperties();
            void SetOwnerWindow();
            void ApplyPropertiesToItem();
            void ApplyPropertiesToItems();
            void RenameItem();
            void RenameItems();
            void MoveItem();
            void MoveItems();
            void CopyItem();
            void CopyItems();
            void DeleteItem();
            void DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object items);
            void NewItem();
            void PerformOperations();
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            ITransferSource BindToHandler(IntPtr context, ref Guid handler, ref Guid id);
            IShellItem GetParent();
        }

        [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITransferSource
        {
            void Advise();
            void Unadvise();
            void SetProperties();
            void OpenItem();
            void MoveItem();
            void RecycleItem(IShellItem item, IShellItem bin, uint flags, out IShellItem destination);
        }
    }
}
