using System.Runtime.InteropServices;
using System.Text;

namespace Saku_Overclock.Core.Helpers;

internal static unsafe class NvMl
{
    public const int Success = 0;
    public const int ErrorNotSupported = 3;

    private static delegate* unmanaged[Cdecl]<int> _init;
    private static delegate* unmanaged[Cdecl]<byte*, nint*, int> _getHandleByPciBusId;
    private static delegate* unmanaged[Cdecl]<uint, nint*, int> _getHandleByIndex;
    private static delegate* unmanaged[Cdecl]<nint, uint*, int> _getPowerUsage;

    private static bool _initAttempted;

    public static bool IsAvailable { get; private set; }

    public static bool Initialize()
    {
        if (_initAttempted) return IsAvailable;
        _initAttempted = true;

        try
        {
            // Новые драйверы кладут nvml.dll в System32, старые — в NVSMI
            if (!NativeLibrary.TryLoad("nvml.dll", typeof(NvMl).Assembly, DllImportSearchPath.System32, out var lib) &&
                !NativeLibrary.TryLoad(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    @"NVIDIA Corporation\NVSMI\nvml.dll"), out lib))
            {
                return false;
            }

            if (!NativeLibrary.TryGetExport(lib, "nvmlInit_v2", out var init) ||
                !NativeLibrary.TryGetExport(lib, "nvmlDeviceGetPowerUsage", out var power))
            {
                return false;
            }

            NativeLibrary.TryGetExport(lib, "nvmlDeviceGetHandleByPciBusId_v2", out var byBusId);
            NativeLibrary.TryGetExport(lib, "nvmlDeviceGetHandleByIndex_v2", out var byIndex);

            _init = (delegate* unmanaged[Cdecl]<int>)init;
            _getPowerUsage = (delegate* unmanaged[Cdecl]<nint, uint*, int>)power;
            _getHandleByPciBusId = (delegate* unmanaged[Cdecl]<byte*, nint*, int>)byBusId;
            _getHandleByIndex = (delegate* unmanaged[Cdecl]<uint, nint*, int>)byIndex;

            IsAvailable = _init() == Success;
        }
        catch
        {
            IsAvailable = false;
        }

        return IsAvailable;
    }

    /// <summary>
    ///     Находит устройство по номеру PCI шины или по индексу
    /// </summary>
    public static nint GetDevice(uint? busNumber, int index)
    {
        if (!IsAvailable) return 0;

        nint device = 0;

        if (busNumber.HasValue && _getHandleByPciBusId != null)
        {
            // Формат "bus:device.function" в hex поддерживается NVML
            var busId = Encoding.ASCII.GetBytes($"{busNumber.Value:X2}:00.0\0");
            fixed (byte* p = busId)
            {
                if (_getHandleByPciBusId(p, &device) == Success && device != 0)
                    return device;
            }
        }

        if (_getHandleByIndex != null && _getHandleByIndex((uint)index, &device) == Success)
            return device;

        return 0;
    }

    /// <summary>
    ///     Потребляемая мощность всей видеокарты в милливаттах
    /// </summary>
    public static int GetPowerUsage(nint device, out uint milliwatts)
    {
        uint value = 0;
        var status = _getPowerUsage(device, &value);
        milliwatts = value;
        return status;
    }
}
