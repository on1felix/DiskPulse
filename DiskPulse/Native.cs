using System.Runtime.InteropServices;
using System.Text;

namespace DiskPulse;

/// <summary>
/// Все вызовы Windows, которые нужны DiskPulse: процессы, диски, ETW и счётчики
/// подкачки. Структуры описаны ровно так, как их ждёт система (x64).
/// </summary>
internal static class Native
{
    // ------------------------------------------------------------- процессы
    // Только минимальное право, с которым работает Диспетчер задач.
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessIoCounters(IntPtr process, out IO_COUNTERS counters);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit,
                                              out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags,
                                                         StringBuilder name, ref uint size);

    // ---------------------------------------------------------------- диски
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint OPEN_EXISTING = 3;
    public const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x2D1080;
    public const uint IOCTL_DISK_PERFORMANCE = 0x00070020;

    [StructLayout(LayoutKind.Sequential)]
    public struct STORAGE_DEVICE_NUMBER
    {
        public uint DeviceType;
        public uint DeviceNumber;
        public uint PartitionNumber;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security,
                                            uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(IntPtr device, uint code, IntPtr inBuffer,
                                              uint inSize, IntPtr outBuffer, uint outSize,
                                              out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryDosDeviceW(string name, StringBuilder target, uint max);

    // ------------------------------------------------------------------ ETW
    public const uint ETW_REAL_TIME = 0x00000100;
    public const uint ETW_SYSTEM_LOGGER = 0x02000000;
    public const uint ETW_BUFFERING_MODE = 0x00400000;
    public const uint ETW_MODE_EVENT_RECORD = 0x10000000;
    public const uint ETW_FLAG_DISK_FILE_IO = 0x00000200;
    public const uint ETW_FLAG_FILE_IO = 0x02000000;
    public const uint ETW_FLAG_FILE_IO_INIT = 0x04000000;
    public const uint ETW_CONTROL_STOP = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    /// <summary>Пустой блок правильного размера: EVENT_TRACE в объединении логфайла (88 байт).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 88)]
    public struct EVENT_TRACE_BLOB { }

    /// <summary>
    /// EVENT_TRACE_LOGFILEW. Хвост логфайла описан байтами: читаем только
    /// LoggerName, ProcessTraceMode и EventRecordCallback, но смещения должны
    /// совпадать с системными — иначе обратный вызов не зарегистрируется.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct EVENT_TRACE_LOGFILEW
    {
        public IntPtr LogFileName;              //   0
        public IntPtr LoggerName;               //   8
        public long CurrentTime;                //  16
        public uint BuffersRead;                //  24
        public uint ProcessTraceMode;           //  28
        public EVENT_TRACE_BLOB CurrentEvent;   //  32 (88 байт)
        public fixed byte LogfileHeader[280];   // 120
        public IntPtr BufferCallback;           // 400
        public uint BufferSize;                 // 408
        public uint Filled;                     // 412
        public uint EventsLost;                 // 416
        public IntPtr EventRecordCallback;      // 420
        public uint IsKernelTrace;              // 428
        public IntPtr Context;                  // 432
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR Descriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public uint BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void EventRecordCallback(IntPtr record);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int StartTraceW(out ulong session, string name, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int ControlTraceW(ulong session, string name, IntPtr properties, uint control);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    public static extern int ProcessTrace([In] ulong[] handles, uint count, IntPtr start, IntPtr end);

    [DllImport("advapi32.dll")]
    public static extern int CloseTrace(ulong session);

    // ------------------------------------------------------------ подкачка
    public const uint PDH_FMT_DOUBLE = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    public struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern int PdhOpenQueryW(string source, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData,
                                                   out IntPtr counter);

    [DllImport("pdh.dll")]
    public static extern int PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    public static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format,
                                                         IntPtr type, out PDH_FMT_COUNTERVALUE value);

    [DllImport("pdh.dll")]
    public static extern int PdhCloseQuery(IntPtr query);

    // ------------------------------------------------------------- прочее
    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsUserAnAdmin();
}
