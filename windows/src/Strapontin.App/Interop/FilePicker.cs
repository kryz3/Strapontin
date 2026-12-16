using System.Runtime.InteropServices;

namespace Strapontin.App.Interop;

/// Boîte « Ouvrir » de Windows (comdlg32) : marche dans une app non empaquetée, sans dépendre d'une fenêtre WinUI.
static class FilePicker
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OPENFILENAME
    {
        public int StructSize;
        public IntPtr Owner, Instance;
        public string Filter;
        public string? CustomFilter;
        public int MaxCustomFilter, FilterIndex;
        public IntPtr File;
        public int MaxFile;
        public string? FileTitle;
        public int MaxFileTitle;
        public string? InitialDir, Title;
        public int Flags;
        public short FileOffset, FileExtension;
        public string? DefExt;
        public IntPtr CustData, Hook;
        public string? TemplateName;
        public IntPtr Reserved;
        public int Reserved2, FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetOpenFileNameW")]
    static extern bool GetOpenFileName(ref OPENFILENAME ofn);

    const int OFN_FILEMUSTEXIST = 0x1000, OFN_PATHMUSTEXIST = 0x800, OFN_NOCHANGEDIR = 0x8, OFN_EXPLORER = 0x80000;

    /// Un fichier choisi parmi les extensions données, ou null.
    public static string? Open(IntPtr owner, string label, IEnumerable<string> extensions)
    {
        var pattern = string.Join(";", extensions.Select(e => "*." + e));
        var buffer = Marshal.AllocHGlobal(32 * 1024 * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            var ofn = new OPENFILENAME
            {
                StructSize = Marshal.SizeOf<OPENFILENAME>(), Owner = owner,
                Filter = $"{label} ({pattern})\0{pattern}\0\0",
                File = buffer, MaxFile = 32 * 1024,
                Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR | OFN_EXPLORER,
            };
            return GetOpenFileName(ref ofn) ? Marshal.PtrToStringUni(buffer) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
