using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Forms;
using SPDScheduler.App;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace SPDScheduler.Tests;

internal static class FileDropTests
{
    internal static DataObject ShellOnly(string path)
    {
        var parent = ILCreateFromPathW(Path.GetDirectoryName(path)!);
        var file = ILCreateFromPathW(path);
        try
        {
            Check.That(parent != 0 && file != 0, "Resolve the test file and folder in Explorer");
            SHCreateDataObject(parent, 1, [ILFindLastID(file)], 0, typeof(ComDataObject).GUID, out var shell);
            try
            {
                const string format = "Shell IDList Array";
                if (!new DataObject(shell).TryGetData(format, false, out MemoryStream? ids))
                    throw new InvalidOperationException("Shell did not return an ID list");
                var data = new DataObject();
                data.SetData(format, false, ids);
                return data;
            }
            finally { Marshal.ReleaseComObject(shell); }
        }
        finally { Marshal.FreeCoTaskMem(file); Marshal.FreeCoTaskMem(parent); }
    }

    internal static void CheckLongPaths()
    {
        using var rig = new TestRig();
        Check.Equal(0, FileDrop.ReadPaths(new DataObject(DataFormats.FileDrop, new string[1])).Length, "Reject an unreadable path safely");
        string[] paths = [rig.CreateFile("short.spd"), Path.Combine(rig.DirectoryPath, new string('x', 140), new string('한', 100) + ".spd")];
        Directory.CreateDirectory(Path.GetDirectoryName(paths[1])!);
        File.WriteAllText(paths[1], "fixture");
        Check.That(paths[1].Length > 260, "Exercise native long path handling");
        // A managed DataObject alone bypasses WinForms' native file list conversion.
        var source = (ComDataObject)new DataObject(DataFormats.FileDrop, paths);
        var format = new FORMATETC { cfFormat = 15, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        SHCreateDataObject(0, 0, [], 0, typeof(ComDataObject).GUID, out var native);
        try
        {
            source.GetData(ref format, out var medium);
            native.SetData(ref format, ref medium, true);
            Check.That(FileDrop.ReadPaths(new DataObject(native)).SequenceEqual(paths), "Native file paths must not be truncated");
        }
        finally { Marshal.ReleaseComObject(native); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint ILCreateFromPathW(string path);

    [DllImport("shell32.dll")]
    private static extern nint ILFindLastID(nint item);

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateDataObject(nint folder, uint count, nint[] children, nint inner, in Guid iid, out ComDataObject data);
}
