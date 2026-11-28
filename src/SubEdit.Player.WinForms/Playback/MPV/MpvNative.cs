using System.Runtime.InteropServices;
using System.Text;

namespace SubEdit.Player.WinForms.Playback.MPV;

/// <summary>
/// Formaty wartości właściwości i węzłów drzewa <c>mpv_node</c> zgodnie z oficjalnym nagłówkiem <c>mpv/client.h</c>.
/// </summary>
internal enum MpvFormat
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5,
    Node = 6,
    NodeArray = 7,
    NodeMap = 8,
    ByteArray = 9
}

/// <summary>
/// Identyfikatory zdarzeń pętli <c>mpv_wait_event</c> zgodnie z <c>mpv/client.h</c>.
/// </summary>
internal enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    GetPropertyReply = 3,
    SetPropertyReply = 4,
    CommandReply = 5,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    Idle = 11,
    Tick = 14,
    ClientMessage = 16,
    VideoReconfig = 17,
    AudioReconfig = 18,
    Seek = 20,
    PlaybackRestart = 21,
    PropertyChange = 22,
    QueueOverflow = 24,
    Hook = 25
}

/// <summary>
/// Powód zakończenia odtwarzania pliku (<c>mpv_end_file_reason</c> z <c>mpv/client.h</c>).
/// </summary>
internal enum MpvEndFileReason
{
    Eof = 0,
    Stop = 2,
    Quit = 3,
    Error = 4,
    Redirect = 5
}

/// <summary>
/// Struktura <c>mpv_event_property</c> przekazywana w zdarzeniu <see cref="MpvEventId.PropertyChange"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvEventProperty
{
    public byte* Name;
    public MpvFormat Format;
    public void* Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventStartFile
{
    public long PlaylistEntryId;
}

/// <summary>
/// Struktura <c>mpv_event_end_file</c> przekazywana w zdarzeniu <see cref="MpvEventId.EndFile"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventEndFile
{
    public MpvEndFileReason Reason;
    public int Error;
    public long PlaylistEntryId;
    public long PlaylistInsertId;
    public int PlaylistInsertNumEntries;
}

/// <summary>
/// Struktura <c>mpv_event</c> zwracana przez <see cref="MpvNative.mpv_wait_event"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvEvent
{
    public MpvEventId EventId;
    public int Error;
    public ulong ReplyUserdata;
    public void* Data;
}

/// <summary>
/// Struktura <c>mpv_node</c> używana do przekazywania map oraz tablic argumentów do <see cref="MpvNative.mpv_command_node"/>.
/// Na architekturze x64 unia zajmuje pierwsze 8 bajtów, a pole <see cref="Format"/> znajduje się pod offsetem 8.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
internal unsafe struct MpvNode
{
    [FieldOffset(0)]
    public byte* StringValue;

    [FieldOffset(0)]
    public int FlagValue;

    [FieldOffset(0)]
    public long Int64Value;

    [FieldOffset(0)]
    public double DoubleValue;

    [FieldOffset(0)]
    public MpvNodeList* ListValue;

    [FieldOffset(8)]
    public MpvFormat Format;
}

/// <summary>
/// Struktura <c>mpv_node_list</c> opisująca tablicę lub słownik (<see cref="MpvFormat.NodeMap"/>) węzłów <see cref="MpvNode"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvNodeList
{
    public int Num;
    public MpvNode* Values;
    public byte** Keys;
}

/// <summary>
/// Bezpośrednie wiązania P/Invoke do oficjalnego C API <c>libmpv-2.dll</c> (<c>mpv/client.h</c>).
/// Wszystkie napisy są przekazywane i odbierane w kodowaniu UTF-8 zgodnie ze specyfikacją libmpv.
/// </summary>
internal static unsafe class MpvNative
{
    private const string LibraryName = "libmpv-2.dll";

    static MpvNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(MpvNative).Assembly, (name, _, _) =>
        {
            if (string.Equals(name, LibraryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "libmpv-2", StringComparison.OrdinalIgnoreCase))
            {
                MpvBootstrap.EnsureInitialized();
                return MpvBootstrap.LibraryHandle;
            }

            return IntPtr.Zero;
        });
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint mpv_client_api_version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_create();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_initialize(IntPtr ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free(void* data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte* mpv_error_string(int error);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_option_string(IntPtr ctx, byte* name, byte* data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command(IntPtr ctx, byte** args);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_command_ret(IntPtr ctx, byte** args, MpvNode* result);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_async(IntPtr ctx, ulong replyUserdata, byte** args);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_node(IntPtr ctx, MpvNode* args, MpvNode* result);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free_node_contents(MpvNode* node);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(IntPtr ctx, byte* name, MpvFormat format, void* data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property_string(IntPtr ctx, byte* name, byte* data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_get_property(IntPtr ctx, byte* name, MpvFormat format, void* data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte* mpv_get_property_string(IntPtr ctx, byte* name);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata, byte* name, MpvFormat format);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern MpvEvent* mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_wakeup(IntPtr ctx);

    public static string GetErrorString(int error)
    {
        var ptr = mpv_error_string(error);
        return ptr is null ? $"Error {error}" : Marshal.PtrToStringUTF8((IntPtr)ptr) ?? $"Error {error}";
    }

    public static int SetOptionString(IntPtr ctx, string name, string value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        var valueBytes = Encoding.UTF8.GetBytes(value + '\0');
        fixed (byte* pName = nameBytes)
        fixed (byte* pValue = valueBytes)
        {
            return mpv_set_option_string(ctx, pName, pValue);
        }
    }

    public static int SetPropertyString(IntPtr ctx, string name, string value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        var valueBytes = Encoding.UTF8.GetBytes(value + '\0');
        fixed (byte* pName = nameBytes)
        fixed (byte* pValue = valueBytes)
        {
            return mpv_set_property_string(ctx, pName, pValue);
        }
    }

    public static int SetPropertyFlag(IntPtr ctx, string name, bool value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        int flag = value ? 1 : 0;
        fixed (byte* pName = nameBytes)
        {
            return mpv_set_property(ctx, pName, MpvFormat.Flag, &flag);
        }
    }

    public static int SetPropertyDouble(IntPtr ctx, string name, double value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        fixed (byte* pName = nameBytes)
        {
            return mpv_set_property(ctx, pName, MpvFormat.Double, &value);
        }
    }

    public static int SetPropertyInt64(IntPtr ctx, string name, long value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        fixed (byte* pName = nameBytes)
        {
            return mpv_set_property(ctx, pName, MpvFormat.Int64, &value);
        }
    }

    public static string? GetPropertyString(IntPtr ctx, string name)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        fixed (byte* pName = nameBytes)
        {
            var ptr = mpv_get_property_string(ctx, pName);
            if (ptr is null)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUTF8((IntPtr)ptr);
            }
            finally
            {
                mpv_free(ptr);
            }
        }
    }

    public static bool TryGetPropertyDouble(IntPtr ctx, string name, out double value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        double result = 0;
        fixed (byte* pName = nameBytes)
        {
            var err = mpv_get_property(ctx, pName, MpvFormat.Double, &result);
            if (err >= 0)
            {
                value = result;
                return true;
            }
        }

        value = 0;
        return false;
    }

    public static bool TryGetPropertyInt64(IntPtr ctx, string name, out long value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        long result = 0;
        fixed (byte* pName = nameBytes)
        {
            var err = mpv_get_property(ctx, pName, MpvFormat.Int64, &result);
            if (err >= 0)
            {
                value = result;
                return true;
            }
        }

        value = 0;
        return false;
    }

    public static bool TryGetPropertyFlag(IntPtr ctx, string name, out bool value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        int result = 0;
        fixed (byte* pName = nameBytes)
        {
            var err = mpv_get_property(ctx, pName, MpvFormat.Flag, &result);
            if (err >= 0)
            {
                value = result != 0;
                return true;
            }
        }

        value = false;
        return false;
    }

    public static int ObserveProperty(IntPtr ctx, ulong replyUserdata, string name, MpvFormat format)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        fixed (byte* pName = nameBytes)
        {
            return mpv_observe_property(ctx, replyUserdata, pName, format);
        }
    }

    public static int Command(IntPtr ctx, params string[] args) => Command(ctx, null, args);

    internal static long LoadFile(IntPtr ctx, string path, long initialPositionMilliseconds)
    {
        // The file-local start option is applied before the first frame, even while paused.
        string[] args = initialPositionMilliseconds > 0
            ? ["loadfile", path, "replace", "-1", FormattableString.Invariant($"start={initialPositionMilliseconds / 1000d:F3}")]
            : ["loadfile", path, "replace"];
        MpvNode result = default;
        var error = Command(ctx, &result, args);
        if (error < 0)
        {
            throw new InvalidOperationException($"libmpv: {GetErrorString(error)}");
        }

        try
        {
            if (result.Format == MpvFormat.NodeMap)
            {
                var map = result.ListValue;
                for (int i = 0; i < map->Num; i++)
                {
                    if (Marshal.PtrToStringUTF8((IntPtr)map->Keys[i]) == "playlist_entry_id" &&
                        map->Values[i].Format == MpvFormat.Int64 && map->Values[i].Int64Value > 0)
                    {
                        return map->Values[i].Int64Value;
                    }
                }
            }
            throw new InvalidOperationException("libmpv nie zwrócił identyfikatora otwieranego pliku.");
        }
        finally
        {
            mpv_free_node_contents(&result);
        }
    }

    private static int Command(IntPtr ctx, MpvNode* result, string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            ptrs[args.Length] = IntPtr.Zero;
            fixed (IntPtr* pArgs = ptrs)
            {
                return result is null ? mpv_command(ctx, (byte**)pArgs) : mpv_command_ret(ctx, (byte**)pArgs, result);
            }
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(ptrs[i]);
                }
            }
        }
    }

    public static int CommandAsync(IntPtr ctx, ulong replyUserdata, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            ptrs[args.Length] = IntPtr.Zero;
            fixed (IntPtr* pArgs = ptrs)
            {
                return mpv_command_async(ctx, replyUserdata, (byte**)pArgs);
            }
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(ptrs[i]);
                }
            }
        }
    }

    /// <summary>
    /// Wywołuje oficjalną komendę węzłową <c>osd-overlay</c> (<c>format="ass-events"</c> lub <c>format="none"</c>),
    /// która zleca bibliotece <c>libass</c> i rendererowi Direct3D 11 w <c>libmpv</c> wyrysowanie nakładki
    /// bezpośrednio w przebiegu kompozycji klatki wideo na GPU (Tryb B).
    /// </summary>
    public static int ExecuteOsdOverlayAss(IntPtr ctx, int id, string assEvents, int resX, int resY)
    {
        var keys = new IntPtr[6];
        var strName = IntPtr.Zero;
        var strFormat = IntPtr.Zero;
        var strData = IntPtr.Zero;

        try
        {
            keys[0] = Marshal.StringToCoTaskMemUTF8("name");
            keys[1] = Marshal.StringToCoTaskMemUTF8("id");
            keys[2] = Marshal.StringToCoTaskMemUTF8("format");
            keys[3] = Marshal.StringToCoTaskMemUTF8("data");
            keys[4] = Marshal.StringToCoTaskMemUTF8("res_x");
            keys[5] = Marshal.StringToCoTaskMemUTF8("res_y");

            strName = Marshal.StringToCoTaskMemUTF8("osd-overlay");
            strFormat = Marshal.StringToCoTaskMemUTF8(string.IsNullOrEmpty(assEvents) ? "none" : "ass-events");
            strData = Marshal.StringToCoTaskMemUTF8(assEvents ?? string.Empty);

            var values = stackalloc MpvNode[6];
            values[0].Format = MpvFormat.String;
            values[0].StringValue = (byte*)strName;

            values[1].Format = MpvFormat.Int64;
            values[1].Int64Value = id;

            values[2].Format = MpvFormat.String;
            values[2].StringValue = (byte*)strFormat;

            values[3].Format = MpvFormat.String;
            values[3].StringValue = (byte*)strData;

            values[4].Format = MpvFormat.Int64;
            values[4].Int64Value = Math.Max(1, resX);

            values[5].Format = MpvFormat.Int64;
            values[5].Int64Value = Math.Max(1, resY);

            fixed (IntPtr* pKeys = keys)
            {
                var list = new MpvNodeList
                {
                    Num = 6,
                    Values = values,
                    Keys = (byte**)pKeys
                };

                var root = new MpvNode
                {
                    Format = MpvFormat.NodeMap,
                    ListValue = &list
                };

                return mpv_command_node(ctx, &root, null);
            }
        }
        finally
        {
            for (var i = 0; i < keys.Length; i++)
            {
                if (keys[i] != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(keys[i]);
                }
            }

            if (strName != IntPtr.Zero) Marshal.FreeCoTaskMem(strName);
            if (strFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(strFormat);
            if (strData != IntPtr.Zero) Marshal.FreeCoTaskMem(strData);
        }
    }
}
