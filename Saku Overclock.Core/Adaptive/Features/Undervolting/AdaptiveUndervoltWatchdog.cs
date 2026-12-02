using System.Runtime.InteropServices;

namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

/// <summary>
///     Reads new WHEA hardware errors from the System event log (advapi32, no new dependencies).
///     A Curve Optimizer offset that is too weak shows up as a corrected / uncorrectable processor
///     hardware error long before a visible crash, so this is the main stability signal.
///     The log handle stays open, a poll is one ReadEventLog call from the last record
/// </summary>
public sealed class AdaptiveUndervoltWatchdog : IDisposable
{
    /// <summary>
    ///     WHEA-Logger: 18 corrected hardware error, 19 uncorrectable, 20 fatal, 46 boot time / PCIe
    /// </summary>
    private const int MaxRecordsPerPoll = 64;

    private const int BufferSize = 16384;

    private IntPtr _log;
    private int _lastRecord = -1;
    private bool _disabled;

    public int ProcessorErrors { get; private set; }
    public int InformationalErrors { get; private set; }
    public int LastNewErrors { get; private set; }
    public string LastDetail { get; private set; } = string.Empty;

    /// <summary>
    ///     Start counting from now: the log already contains old errors of other components
    /// </summary>
    public void Baseline()
    {
        LastNewErrors = 0;
        if (_disabled)
        {
            return;
        }

        try
        {
            Open();
            _lastRecord = ReadLastRecordNumber();
        }
        catch
        {
            _disabled = true;
        }
    }

    /// <summary>
    ///     New WHEA events since the previous call
    /// </summary>
    /// <returns>Total processor errors seen (0 when the log is not readable)</returns>
    public int Poll()
    {
        LastNewErrors = 0;
        if (_disabled)
        {
            return 0;
        }

        try
        {
            Open();
            LastNewErrors = ReadNewEvents();
            return ProcessorErrors;
        }
        catch
        {
            _disabled = true; // Event log access is a nice to have, never break the feature
            return 0;
        }
    }

    public void ResetCounters()
    {
        ProcessorErrors = 0;
        InformationalErrors = 0;
        LastNewErrors = 0;
        LastDetail = string.Empty;
    }

    private void Open()
    {
        if (_log != IntPtr.Zero)
        {
            return;
        }

        _log = OpenEventLog(null, "System");
        if (_log == IntPtr.Zero)
        {
            throw new InvalidOperationException("Cannot open the System event log");
        }
    }

    private int ReadLastRecordNumber()
    {
        var buffer = Marshal.AllocHGlobal(4096);
        try
        {
            // Backwards from the end: the first record is the newest one
            if (ReadEventLog(_log, ReadFlags.Sequential | ReadFlags.Backwards, 0, buffer, 4096,
                    out var bytesRead, out _) && bytesRead >= HeaderSize)
            {
                return Marshal.ReadInt32(buffer, RecordNumberOffset);
            }

            return -1;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private int ReadNewEvents()
    {
        var buffer = Marshal.AllocHGlobal(BufferSize);
        var newProcessorErrors = 0;
        try
        {
            var start = _lastRecord < 0 ? 1 : _lastRecord + 1;
            while (true)
            {
                var ok = ReadEventLog(_log, ReadFlags.Sequential | ReadFlags.Seek, start, buffer, BufferSize,
                    out var bytesRead, out _);
                if (!ok || bytesRead < HeaderSize)
                {
                    return newProcessorErrors;
                }

                var offset = 0;
                var records = 0;
                while (offset + HeaderSize <= bytesRead && records < MaxRecordsPerPoll)
                {
                    var recordPtr = buffer + offset;
                    var length = Marshal.ReadInt32(recordPtr, 0);
                    if (length <= 0 || offset + length > bytesRead)
                    {
                        return newProcessorErrors; // Record does not fit in the buffer: continue from the next one
                    }

                    offset += length;
                    records++;
                    _lastRecord = Marshal.ReadInt32(recordPtr, RecordNumberOffset);
                    start = _lastRecord + 1;

                    if (!IsWhea(recordPtr, out var detail, out var isError))
                    {
                        continue;
                    }

                    if (isError)
                    {
                        ProcessorErrors++;
                        newProcessorErrors++;
                        LastDetail = detail;
                    }
                    else
                    {
                        InformationalErrors++;
                    }
                }

                if (records < MaxRecordsPerPoll)
                {
                    return newProcessorErrors; // Log drained
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    ///     EVENTLOGRECORD: a fixed 24-byte header (Length, Reserved, RecordNumber, TimeGenerated, TimeWritten,
    ///     EventID), then the ANSI source name. The high word of the EventID DWORD is the event type:
    ///     1 = error, 2 = warning, 4 = information
    /// </summary>
    private static bool IsWhea(IntPtr recordPtr, out string detail, out bool isError)
    {
        isError = false;
        detail = string.Empty;

        var idAndType = Marshal.ReadInt32(recordPtr, EventIdOffset);
        var id = idAndType & 0xFFFF;
        if (id is not (18 or 19 or 20 or 46))
        {
            return false; // WHEA-Logger: 18 corrected, 19 uncorrectable, 20 fatal, 46 informational
        }

        var source = Marshal.PtrToStringAnsi(recordPtr + SourceNameOffset) ?? string.Empty;
        if (!source.Contains("WHEA", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var eventType = (idAndType >> 16) & 0xFFFF;
        detail = $"{source} #{id} type {eventType}";
        isError = eventType is 1 or 2;
        return true;
    }

    public void Dispose()
    {
        if (_log != IntPtr.Zero)
        {
            CloseEventLog(_log);
            _log = IntPtr.Zero;
        }
    }

    // EVENTLOGRECORD fixed header: 6 DWORDs, SourceName follows at offset 24
    private const int HeaderSize = 24;
    private const int RecordNumberOffset = 8;
    private const int EventIdOffset = 20;
    private const int SourceNameOffset = 24;

    [Flags]
    private enum ReadFlags
    {
        Sequential = 0x0001,
        SequentialLocate = 0x0002,
        Seek = 0x0004,
        Backwards = 0x0008
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenEventLog(string? lpUncServerName, string lpSourceName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ReadEventLog(
        IntPtr hEventLog,
        ReadFlags dwReadFlags,
        int dwRecordOffset,
        IntPtr lpBuffer,
        int nNumberOfBytesToRead,
        out int pnBytesRead,
        out int pnMinNumberOfBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseEventLog(IntPtr hEventLog);
}
