using System.Globalization;
using System.Text;

namespace Saku_Overclock.Core.Adaptive.Features.Power;

/// <summary>
///     Beta diagnostics: CSV samples (once per second and on every apply) and a text event log.
///     Files are rotated by size. Any IO failure silently disables tracing
/// </summary>
public sealed class AdaptivePowerTrace : IDisposable
{
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private const double FlushIntervalSeconds = 10;

    public const string CsvHeader =
        "time,state,source,class,target,stapm,slow,fast,stt,power,avg_power,usage,freq,temp,temp_limit,skin," +
        "slope,resistance,samples,sustainable,idle_power,sweet_spot,boost_used,calibration,floor,ceiling," +
        "throttle,reason,applied";

    public const string UndervoltCsvHeader =
        "time,stage,phase,mode,core,level,cores(stable;floor;cap;done;failures/),confirm,boost_s,low_s,probes,whea,crashes";

    private readonly string _csvPath;
    private readonly string _logPath;
    private readonly string _undervoltCsvPath;
    private readonly Lock _lock = new();
    private StreamWriter? _csv;
    private StreamWriter? _log;
    private StreamWriter? _undervoltCsv;
    private bool _disabled;
    private double _sinceFlush;

    public AdaptivePowerTrace(string directory)
    {
        _csvPath = Path.Combine(directory, "AdaptivePower.csv");
        _logPath = Path.Combine(directory, "AdaptivePower.log");
        _undervoltCsvPath = Path.Combine(directory, "AdaptiveUndervolt.csv");
    }

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Saku Overclock", "Logs");

    public void Sample(string line, double dt)
    {
        lock (_lock)
        {
            if (_disabled)
            {
                return;
            }

            try
            {
                _csv ??= Open(_csvPath, CsvHeader);
                _csv.WriteLine(line);
                _sinceFlush += dt;
                if (_sinceFlush >= FlushIntervalSeconds)
                {
                    _sinceFlush = 0;
                    _csv.Flush();
                    _log?.Flush();
                    _csv = RotateIfNeeded(_csv, _csvPath, CsvHeader);
                }
            }
            catch
            {
                Disable();
            }
        }
    }

    /// <summary>
    ///     Undervolt calibration samples: separate file, the columns have nothing in common with power tuning
    /// </summary>
    public void UndervoltSample(string line, double dt)
    {
        lock (_lock)
        {
            if (_disabled)
            {
                return;
            }

            try
            {
                _undervoltCsv ??= Open(_undervoltCsvPath, UndervoltCsvHeader);
                _undervoltCsv.WriteLine(line);
                _sinceFlush += dt;
                if (_sinceFlush >= FlushIntervalSeconds)
                {
                    _sinceFlush = 0;
                    _undervoltCsv.Flush();
                    _undervoltCsv = RotateIfNeeded(_undervoltCsv, _undervoltCsvPath, UndervoltCsvHeader);
                }
            }
            catch
            {
                Disable();
            }
        }
    }

    public void Event(string message)    {
        lock (_lock)
        {
            if (_disabled)
            {
                return;
            }

            try
            {
                _log ??= Open(_logPath, null);
                _log.WriteLine($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} {message}");
                _log.Flush();
                _log = RotateIfNeeded(_log, _logPath, null);
            }
            catch
            {
                Disable();
            }
        }
    }

    public void Flush()
    {
        lock (_lock)
        {
            try
            {
                _csv?.Flush();
                _log?.Flush();
                _undervoltCsv?.Flush();
            }
            catch
            {
                Disable();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            Close();
        }
    }

    private static StreamWriter Open(string path, string? header)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (header != null && File.Exists(path))
        {
            // Columns changed between versions: keep the old file aside instead of mixing formats
            string? firstLine;
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete)))
            {
                firstLine = reader.ReadLine();
            }

            if (firstLine != header)
            {
                File.Move(path, Path.ChangeExtension(path, ".old" + Path.GetExtension(path)), true);
            }
        }

        var exists = File.Exists(path) && new FileInfo(path).Length > 0;
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var writer = new StreamWriter(stream, new UTF8Encoding(false));
        if (!exists && header != null)
        {
            writer.WriteLine(header);
        }

        return writer;
    }

    private static StreamWriter RotateIfNeeded(StreamWriter writer, string path, string? header)
    {
        if (writer.BaseStream.Length < MaxFileBytes)
        {
            return writer;
        }

        writer.Dispose();
        var old = Path.ChangeExtension(path, ".old" + Path.GetExtension(path));
        File.Move(path, old, true);
        return Open(path, header);
    }

    private void Disable()
    {
        _disabled = true;
        Close();
    }

    private void Close()
    {
        try
        {
            _csv?.Dispose();
            _log?.Dispose();
            _undervoltCsv?.Dispose();
        }
        catch
        {
            // ignored
        }

        _csv = null;
        _log = null;
        _undervoltCsv = null;
    }
}
