using System.Reflection;
using System.Runtime.InteropServices;

namespace Strapontin.Mpv;

// Liaison minimale à l'API C de libmpv (client.h), juste ce dont l'app se sert.
// Windows : libmpv-2.dll livrée à côté de l'exe ; Linux (tests) : libmpv.so.2 ; macOS : libmpv.2.dylib.

public enum MpvFormat
{
    None = 0, String = 1, OsdString = 2, Flag = 3, Int64 = 4, Double = 5, Node = 6, NodeArray = 7, NodeMap = 8, ByteArray = 9,
}

public enum MpvEventId
{
    None = 0, Shutdown = 1, LogMessage = 2, GetPropertyReply = 3, SetPropertyReply = 4, CommandReply = 5, StartFile = 6,
    EndFile = 7, FileLoaded = 8, ClientMessage = 16, VideoReconfig = 17, AudioReconfig = 18, Seek = 20, PlaybackRestart = 21,
    PropertyChange = 22, QueueOverflow = 24, Hook = 25,
}

public enum MpvEndFileReason { Eof = 0, Stop = 2, Quit = 3, Error = 4, Redirect = 5 }

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEvent
{
    public MpvEventId EventId;
    public int Error;
    public ulong ReplyUserdata;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventProperty
{
    public IntPtr Name;
    public MpvFormat Format;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventEndFile
{
    public MpvEndFileReason Reason;
    public int Error;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventClientMessage
{
    public int NumArgs;
    public IntPtr Args;
}

[StructLayout(LayoutKind.Explicit)]
internal struct MpvNodeUnion
{
    [FieldOffset(0)] public IntPtr String;
    [FieldOffset(0)] public int Flag;
    [FieldOffset(0)] public long Int64;
    [FieldOffset(0)] public double Double;
    [FieldOffset(0)] public IntPtr List;
    [FieldOffset(0)] public IntPtr ByteArray;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvNode
{
    public MpvNodeUnion U;
    public MpvFormat Format;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvNodeList
{
    public int Num;
    public IntPtr Values;   // mpv_node*
    public IntPtr Keys;     // char**
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvByteArray
{
    public IntPtr Data;
    public nuint Size;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void MpvWakeup(IntPtr ctx);

internal static class Native
{
    const string Lib = "mpv";

    // avant tout appel : le nom « mpv » est traduit selon la plateforme (constructeur statique explicite :
    // il passe avant le premier appel à une fonction native)
    static Native() => NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);

    static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        string[] candidates = OperatingSystem.IsWindows() ? ["libmpv-2.dll", "mpv-2.dll", "mpv-1.dll"]
            : OperatingSystem.IsMacOS() ? ["libmpv.2.dylib", "libmpv.dylib"]
            : ["libmpv.so.2", "libmpv.so.1", "libmpv.so"];
        foreach (var c in candidates)
        {
            if (NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, c), out var h)) return h;
            if (NativeLibrary.TryLoad(c, asm, path, out h)) return h;
        }
        return IntPtr.Zero;
    }

    /// libmpv est-elle chargeable ? (Faux si la DLL manque.)
    public static bool Available()
    {
        try { _ = mpv_client_api_version(); return true; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [DllImport(Lib)] public static extern ulong mpv_client_api_version();
    [DllImport(Lib)] public static extern IntPtr mpv_create();
    [DllImport(Lib)] public static extern int mpv_initialize(IntPtr ctx);
    [DllImport(Lib)] public static extern void mpv_terminate_destroy(IntPtr ctx);
    [DllImport(Lib)] public static extern IntPtr mpv_error_string(int error);
    [DllImport(Lib)] public static extern void mpv_free(IntPtr data);
    [DllImport(Lib)] public static extern void mpv_free_node_contents(ref MpvNode node);
    [DllImport(Lib)] public static extern int mpv_set_option_string(IntPtr ctx, byte[] name, byte[] data);
    [DllImport(Lib)] public static extern int mpv_command(IntPtr ctx, IntPtr[] args);
    [DllImport(Lib)] public static extern int mpv_command_ret(IntPtr ctx, IntPtr[] args, out MpvNode result);
    [DllImport(Lib)] public static extern int mpv_set_property_string(IntPtr ctx, byte[] name, byte[] data);
    [DllImport(Lib)] public static extern IntPtr mpv_get_property_string(IntPtr ctx, byte[] name);
    [DllImport(Lib)] public static extern int mpv_get_property(IntPtr ctx, byte[] name, MpvFormat format, out long data);
    [DllImport(Lib)] public static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata, byte[] name, MpvFormat format);
    [DllImport(Lib)] public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);
    [DllImport(Lib)] public static extern void mpv_wakeup(IntPtr ctx);
    [DllImport(Lib)] public static extern void mpv_set_wakeup_callback(IntPtr ctx, MpvWakeup? cb, IntPtr d);
    [DllImport(Lib)] public static extern int mpv_request_log_messages(IntPtr ctx, byte[] minLevel);

    // chaînes UTF-8 terminées par un zéro
    public static byte[] U8(string s)
    {
        var n = System.Text.Encoding.UTF8.GetByteCount(s);
        var b = new byte[n + 1];
        System.Text.Encoding.UTF8.GetBytes(s, 0, s.Length, b, 0);
        return b;
    }

    public static string? Str(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);

    /// Tableau `const char**` terminé par NULL ; à libérer avec FreeArgs.
    public static IntPtr[] Args(IReadOnlyList<string> args)
    {
        var a = new IntPtr[args.Count + 1];
        for (var i = 0; i < args.Count; i++) a[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
        return a;
    }

    public static void FreeArgs(IntPtr[] a)
    {
        foreach (var p in a) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
    }

    public static string Error(int code) => Str(mpv_error_string(code)) ?? code.ToString();
}
