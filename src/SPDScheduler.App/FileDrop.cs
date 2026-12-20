using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using IDataObject = System.Windows.Forms.IDataObject;

namespace SPDScheduler.App;

internal static class FileDrop
{
    private const string ShellIdList = "Shell IDList Array";
    private const short CfHDrop = 15;
    private const uint SigdnFileSysPath = 0x80058000;

    internal static void UpdateEffect(object? sender, DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        try
        {
            if (e.Data is not { } data || (!data.GetDataPresent(DataFormats.FileDrop) && !data.GetDataPresent(ShellIdList, false))) return;
            // Registering a path must never tell Explorer to move the original file.
            e.Effect = (e.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : e.AllowedEffect & DragDropEffects.Link;
        }
        catch (Exception ex) when (ex is ExternalException or UnauthorizedAccessException) { } // The source can disappear during a drag.
    }

    internal static string[] ReadPaths(IDataObject data)
    {
        try
        {
            string[] paths;
            if (data.TryGetData(DataFormats.FileDrop, out string[]? files) && files.Length > 0)
            {
                // WinForms 10 clips native CF_HDROP paths at MAX_PATH.
                paths = files.Any(p => p?.Length == 260) && data is ComDataObject source ? ReadFullPaths(source) : files;
            }
            else if (data is ComDataObject shell && data.GetDataPresent(ShellIdList, false)) paths = ReadShellItems(shell);
            else return [];
            return paths.All(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p)) ? paths : [];
        }
        catch (Exception ex) when (ex is ExternalException or NotSupportedException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string[] ReadFullPaths(ComDataObject source)
    {
        var format = new FORMATETC { cfFormat = CfHDrop, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        source.GetData(ref format, out var medium);
        try
        {
            if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == 0) return [];
            var paths = new string[DragQueryFileW(medium.unionmember, uint.MaxValue, null, 0)];
            for (uint i = 0; i < paths.Length; i++)
            {
                uint length = DragQueryFileW(medium.unionmember, i, null, 0);
                if (length is 0 or > 32767) return [];
                var path = new StringBuilder((int)length + 1);
                if (DragQueryFileW(medium.unionmember, i, path, length + 1) != length) return [];
                paths[i] = path.ToString();
            }
            return paths;
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    private static string[] ReadShellItems(ComDataObject source)
    {
        SHCreateShellItemArrayFromDataObject(source, typeof(IShellItemArray).GUID, out var items);
        try
        {
            var paths = new string[items.GetCount()];
            for (uint i = 0; i < paths.Length; i++)
            {
                var item = items.GetItemAt(i);
                try { paths[i] = item.GetDisplayName(SigdnFileSysPath); }
                finally { Marshal.ReleaseComObject(item); }
            }
            return paths;
        }
        finally { Marshal.ReleaseComObject(items); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DragQueryFileW(nint drop, uint index, StringBuilder? path, uint capacity);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateShellItemArrayFromDataObject(ComDataObject source, in Guid iid, out IShellItemArray items);

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler();
        void GetPropertyStore();
        void GetPropertyDescriptionList();
        void GetAttributes();
        uint GetCount();
        IShellItem GetItemAt(uint index);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint format);
    }
}
