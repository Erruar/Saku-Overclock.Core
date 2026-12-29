using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Saku_Overclock.Core.Helpers;

public sealed unsafe class NvidiaGpuMonitor
{
    private NvApi.NvPhysicalGpuHandle _handle;
    private NvApi.NvDisplayHandle _displayHandle;
    private uint _clockVersion;
    private bool _hasDisplayHandle;
    private readonly int _adapterIndex;
    private readonly uint? _busNumber;

    // Состояние питания: в D3 драйвер не опрашивается, чтобы не будить видеокарту
    private readonly uint _devNode;
    private readonly bool _throttleIdlePolling;
    private bool _driverReady;
    private long _nextDriverInitTimestamp;
    private long _lastDriverPollTimestamp;
    private RuntimeData _lastData;
    private static readonly long IdlePollInterval = Stopwatch.Frequency * 5;
    private static readonly long DriverInitRetryInterval = Stopwatch.Frequency * 5;
    private const float IdleUsageThreshold = 1f;

    // D3D Usage (3D движок через D3DKMT)
    private D3DKmt.Luid _d3dLuid;
    private uint[]? _d3dNodes;
    private long[]? _d3dPrevRunningTime;
    private long _d3dPrevTimestamp;

    // Мощность (NVML)
    private nint _nvmlDevice;
    private bool _nvmlPowerUnsupported;

    // Напряжение (NvAPI, недокументированные функции)
    private bool _voltRailsUnsupported;
    private bool _voltDomainsUnsupported;

    public struct RuntimeData
    {
        public float GpuLoad; // %
        public float GpuCoreClock; // MHz
        public float GpuTemperature; // °C
        public float MemoryClock; // MHz
        public float GpuVoltage; // V, NaN если недоступно
        public float GpuPower; // W, NaN если недоступно
    }

    public struct StaticData
    {
        public double TotalMemory; // GB
        public string MemoryType;
        public int MemoryBitWidth; // bits
        public string DriverVersion;
        public string GpuName;
    }

    public NvidiaGpuMonitor(int adapterIndex = 0)
    {
        _devNode = DevicePowerState.FindNvidiaDevNode(null);
        if (_devNode == 0)
        {
            throw new Exception("Nvidia GPU not found");
        }

        _adapterIndex = adapterIndex;
        _busNumber = DevicePowerState.GetBusNumber(_devNode);

        // Редкий опрос в простое нужен только там, где видеокарта умеет засыпать (ноутбуки)
        // На ПК без батареи опрос каждый тик
        _throttleIdlePolling = HasSystemBattery();
    }

    /// <summary>
    ///     Обращения к драйверу, которые могут разбудить видеокарту. Вызывается только когда она не в D3. При неудаче (драйвер ещё не загружен) повторяется не чаще раза в 5 секунд.
    /// </summary>
    private bool EnsureDriverReady()
    {
        if (_driverReady) return true;

        var now = Stopwatch.GetTimestamp();
        if (now < _nextDriverInitTimestamp) return false;
        _nextDriverInitTimestamp = now + DriverInitRetryInterval;

        try
        {
            if (!NvApi.IsAvailable)
            {
                NvApi.Initialize();
            }

            if (!NvApi.IsAvailable || !TryAcquireNvApiHandles())
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        _driverReady = true;

        for (uint ver = 1; ver <= 3; ver++)
        {
            var clockFreq = new NvApi.NvGpuClockFrequencies
            {
                Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvGpuClockFrequencies>(ver)
            };

            // Передаем по указателю
            if (NvApi.NvApiGpuGetAllClockFrequencies != null &&
                NvApi.NvApiGpuGetAllClockFrequencies(_handle, &clockFreq) == NvApi.NvStatus.Ok)
            {
                _clockVersion = ver;
                break;
            }
        }

        try
        {
            if (D3DKmt.TryFindNvidiaAdapter(_busNumber, out var luid, out var nodes))
            {
                _d3dLuid = luid;
                _d3dPrevRunningTime = new long[nodes.Length];
                Array.Fill(_d3dPrevRunningTime, -1L);
                _d3dNodes = nodes;
                GetD3DUsage(); // Первый замер как точка отсчёта
            }
        }
        catch
        {
            _d3dNodes = null;
        }

        try
        {
            if (NvMl.Initialize())
            {
                _nvmlDevice = NvMl.GetDevice(_busNumber, _adapterIndex);
            }
        }
        catch
        {
            _nvmlDevice = 0;
        }

        return true;
    }

    /// <summary>
    ///     Находит NvAPI хендл той же видеокарты, что и в диспетчере устройств (по номеру PCI шины)
    /// </summary>
    private bool TryAcquireNvApiHandles()
    {
        var handles = stackalloc NvApi.NvPhysicalGpuHandle[NvApi.MaxPhysicalGpus];
        var count = 0;

        if (NvApi.NvApiEnumPhysicalGpUs == null ||
            NvApi.NvApiEnumPhysicalGpUs(handles, &count) != NvApi.NvStatus.Ok || count == 0)
        {
            return false;
        }

        var index = Math.Min(_adapterIndex, count - 1);

        if (_busNumber.HasValue && NvApi.NvApiGpuGetBusId != null)
        {
            for (var i = 0; i < count; i++)
            {
                uint busId = 0;
                if (NvApi.NvApiGpuGetBusId(handles[i], &busId) == NvApi.NvStatus.Ok && busId == _busNumber.Value)
                {
                    index = i;
                    break;
                }
            }
        }

        _handle = handles[index];

        NvApi.NvDisplayHandle tempHandle = default;
        _hasDisplayHandle = NvApi.NvApiEnumNvidiaDisplayHandle != null &&
                            NvApi.NvApiEnumNvidiaDisplayHandle(index, &tempHandle) == NvApi.NvStatus.Ok;
        if (_hasDisplayHandle)
        {
            _displayHandle = tempHandle;
        }

        return true;
    }

    private static bool HasSystemBattery()
    {
        var status = new SystemPowerStatus();
        // BatteryFlag 128 — батареи нет, 255 — неизвестно
        return GetSystemPowerStatus(&status) != 0 && status.BatteryFlag != 128 && status.BatteryFlag != 255;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern int GetSystemPowerStatus(SystemPowerStatus* status);

    /// <summary>
    ///     Максимальная загрузка 3D движков за время с прошлого замера, NaN если недоступно
    /// </summary>
    private float GetD3DUsage()
    {
        if (_d3dNodes == null || _d3dPrevRunningTime == null)
            return float.NaN;

        var now = Stopwatch.GetTimestamp();
        var elapsed100Ns = (now - _d3dPrevTimestamp) * 10_000_000.0 / Stopwatch.Frequency;
        _d3dPrevTimestamp = now;

        var anyValid = false;
        var maxUsage = 0.0;

        for (var i = 0; i < _d3dNodes.Length; i++)
        {
            var runningTime = D3DKmt.GetNodeRunningTime(_d3dLuid, _d3dNodes[i]);
            if (runningTime < 0) continue;

            var prev = _d3dPrevRunningTime[i];
            _d3dPrevRunningTime[i] = runningTime;
            anyValid = true;

            if (prev < 0 || runningTime < prev || elapsed100Ns <= 0) continue;

            var usage = (runningTime - prev) * 100.0 / elapsed100Ns;
            if (usage > maxUsage) maxUsage = usage;
        }

        return anyValid ? (float)Math.Min(maxUsage, 100.0) : float.NaN;
    }

    private float GetCoreVoltage()
    {
        // Pascal и новее
        if (!_voltRailsUnsupported && NvApi.NvApiGpuClientVoltRailsGetStatus != null)
        {
            var rails = new NvApi.NvGpuClientVoltRailsStatus
            {
                Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvGpuClientVoltRailsStatus>(1)
            };

            var status = NvApi.NvApiGpuClientVoltRailsGetStatus(_handle, &rails);
            if (status == NvApi.NvStatus.Ok && IsValidVoltage(rails.CoreMicrovolts))
                return rails.CoreMicrovolts / 1_000_000f;

            if (IsUnsupportedStatus(status))
                _voltRailsUnsupported = true;
        }

        // Kepler / Maxwell
        if (!_voltDomainsUnsupported && NvApi.NvApiGpuGetVoltageDomainsStatus != null)
        {
            var domains = new NvApi.NvVoltageDomainsStatus
            {
                Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvVoltageDomainsStatus>(1)
            };

            var status = NvApi.NvApiGpuGetVoltageDomainsStatus(_handle, &domains);
            if (status == NvApi.NvStatus.Ok && IsValidVoltage(domains.CoreMicrovolts))
                return domains.CoreMicrovolts / 1_000_000f;

            if (IsUnsupportedStatus(status))
                _voltDomainsUnsupported = true;
        }

        return float.NaN;
    }

    private float GetBoardPower()
    {
        if (_nvmlDevice == 0 || _nvmlPowerUnsupported)
            return float.NaN;

        var status = NvMl.GetPowerUsage(_nvmlDevice, out var milliwatts);
        if (status == NvMl.Success)
            return milliwatts / 1000f;

        // Нет датчика мощности на плате (например, GTX 750 Ti) — больше не опрашиваем
        if (status == NvMl.ErrorNotSupported)
            _nvmlPowerUnsupported = true;

        return float.NaN;
    }

    private static bool IsValidVoltage(uint microvolts) => microvolts is >= 200_000 and <= 2_000_000;

    private static bool IsUnsupportedStatus(NvApi.NvStatus status) => status is
        NvApi.NvStatus.NotSupported or NvApi.NvStatus.NoImplementation or
        NvApi.NvStatus.IncompatibleStructVersion or NvApi.NvStatus.InvalidArgument or
        NvApi.NvStatus.FunctionNotFound;

    /// <summary>
    ///     Получить данные реального времени (выделений в куче: 0 байт)
    /// </summary>
    public RuntimeData GetRuntimeData()
    {
        // D3D счётчики читаем всегда: видеокарту они не будят, а база для расчёта остаётся свежей
        var d3dUsage = GetD3DUsage();

        // Видеокарта спит (D3) или драйвер ещё не загружен — драйвер не трогаем, иначе разбудим её.
        // Первое пробуждение (например, пользователь запустил игру) само инициализирует всё нужное.
        if (DevicePowerState.IsSleeping(_devNode) || !EnsureDriverReady())
        {
            _lastData = GetSleepingData();
            return _lastData;
        }

        // Видеокарта не спит, но простаивает — опрашиваем драйвер редко, чтобы не мешать ей уснуть
        var now = Stopwatch.GetTimestamp();
        if (_throttleIdlePolling && d3dUsage < IdleUsageThreshold &&
            now - _lastDriverPollTimestamp < IdlePollInterval)
        {
            var cached = _lastData;
            cached.GpuLoad = d3dUsage;
            return cached;
        }

        _lastDriverPollTimestamp = now;
        _lastData = ReadDriverData(d3dUsage);
        return _lastData;
    }

    private RuntimeData GetSleepingData() => new()
    {
        GpuVoltage = _voltRailsUnsupported && _voltDomainsUnsupported ? float.NaN : 0f,
        GpuPower = _nvmlPowerUnsupported ? float.NaN : 0f
    };

    private RuntimeData ReadDriverData(float d3dUsage)
    {
        var data = new RuntimeData();

        // 1. Загрузка GPU: D3D Usage, если недоступно — загрузка ядра из NvAPI
        if (!float.IsNaN(d3dUsage))
        {
            data.GpuLoad = d3dUsage;
        }
        else
        {
            var pStatesInfo = new NvApi.NvDynamicPStatesInfo
            {
                Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvDynamicPStatesInfo>(1)
            };

            if (NvApi.NvApiGpuGetDynamicPstatesInfoEx != null &&
                NvApi.NvApiGpuGetDynamicPstatesInfoEx(_handle, &pStatesInfo) == NvApi.NvStatus.Ok)
            {
                var util = pStatesInfo.GetUtilizations();
                if (util[0].IsPresent)
                {
                    data.GpuLoad = util[0].Percentage;
                }
            }
        }

        // 2. Частоты (GPU Core и Memory)
        var clockFreq = new NvApi.NvGpuClockFrequencies
        {
            Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvGpuClockFrequencies>(_clockVersion)
        };

        if (_clockVersion != 0 && NvApi.NvApiGpuGetAllClockFrequencies != null &&
            NvApi.NvApiGpuGetAllClockFrequencies(_handle, &clockFreq) == NvApi.NvStatus.Ok)
        {
            var clocks = clockFreq.GetClocks();
            
            if (clocks[(int)NvApi.NvGpuPublicClockId.Graphics].IsPresent)
                data.GpuCoreClock = clocks[(int)NvApi.NvGpuPublicClockId.Graphics].Frequency / 1000f / 1000f;

            if (clocks[(int)NvApi.NvGpuPublicClockId.Memory].IsPresent)
                data.MemoryClock = clocks[(int)NvApi.NvGpuPublicClockId.Memory].Frequency / 1000f / 1000f;
        }

        // 3. Температура GPU
        var thermalSettings = new NvApi.NvThermalSettings
        {
            Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvThermalSettings>(2),
            Count = NvApi.MaxThermalSensorsPerGpu
        };

        if (NvApi.NvApiGpuGetThermalSettings != null &&
            NvApi.NvApiGpuGetThermalSettings(_handle, (int)NvApi.NvThermalTarget.All, &thermalSettings) == NvApi.NvStatus.Ok)
        {
            if (thermalSettings.Count > 0)
            {
                data.GpuTemperature = thermalSettings.Sensor0.CurrentTemp;
            }
        }

        // 4. Напряжение ядра и мощность
        data.GpuVoltage = GetCoreVoltage();
        data.GpuPower = GetBoardPower();

        return data;
    }

    public StaticData GetStaticData()
    {
        var data = new StaticData();

        // Всё берётся из ключа драйвера этого устройства в реестре если видеокарта спит или драйвер ещё не готов
        var canUseDriver = _driverReady && !DevicePowerState.IsSleeping(_devNode);
        var deviceInfo = GetDeviceRegistryInformation();

        if (canUseDriver && NvApi.NvAPI_GPU_GetFullName(_handle, out var gpuName) == NvApi.NvStatus.Ok)
        {
            data.GpuName = gpuName.Trim();
        }
        else
        {
            data.GpuName = !string.IsNullOrWhiteSpace(deviceInfo.Name)
                ? deviceInfo.Name
                : DevicePowerState.GetDeviceDescription(_devNode);
        }

        if (string.IsNullOrWhiteSpace(data.GpuName))
            data.GpuName = "NVIDIA GPU";
        else if (!data.GpuName.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase))
            data.GpuName = "NVIDIA " + data.GpuName;

        if (canUseDriver && _hasDisplayHandle)
        {
            var memoryInfo = new NvApi.NvMemoryInfo
            {
                Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvMemoryInfo>(2)
            };

            if (NvApi.NvApiGpuGetMemoryInfo != null &&
                NvApi.NvApiGpuGetMemoryInfo(_displayHandle, &memoryInfo) == NvApi.NvStatus.Ok)
            {
                data.TotalMemory = ClampValue((double)memoryInfo.DedicatedVideoMemory / 1024 / 1024);
            }

            var driverVersion = new NvApi.NvDisplayDriverVersion
            {
                Version = NvApi.MAKE_NVAPI_VERSION<NvApi.NvDisplayDriverVersion>(1)
            };

            if (NvApi.NvApiGetDisplayDriverVersion != null &&
                NvApi.NvApiGetDisplayDriverVersion(_displayHandle, &driverVersion) == NvApi.NvStatus.Ok)
            {
                var major = driverVersion.DriverVersion / 100;
                var minor = driverVersion.DriverVersion % 100;
                data.DriverVersion = $"{major}.{minor:00}";
            }
        }

        data.MemoryType = DetermineMemoryType(data.GpuName);
        data.MemoryBitWidth = EstimateMemoryBusWidth(data.GpuName);

        if (string.IsNullOrWhiteSpace(data.DriverVersion) && !string.IsNullOrEmpty(deviceInfo.DriverVersion))
            data.DriverVersion = deviceInfo.DriverVersion;

        if (data.TotalMemory == 0 && deviceInfo.MemoryGb > 0)
            data.TotalMemory = ClampValue(deviceInfo.MemoryGb);

        if (string.IsNullOrWhiteSpace(data.DriverVersion) || data.TotalMemory == 0)
        {
            var regInfo = GetRegistryGpuInformation(data.GpuName);
            
            if (string.IsNullOrWhiteSpace(data.DriverVersion) && !string.IsNullOrEmpty(regInfo.DriverVersion))
                data.DriverVersion = regInfo.DriverVersion;

            if (data.TotalMemory == 0 && regInfo.MemoryGb > 0)
                data.TotalMemory = ClampValue(regInfo.MemoryGb);
        }

        return data;
    }

    /// <summary>
    ///     Имя, память и версия драйвера из ключа драйвера именно этого устройства (не будит видеокарту)
    /// </summary>
    private (string Name, double MemoryGb, string DriverVersion) GetDeviceRegistryInformation()
    {
        try
        {
            var driverKey = DevicePowerState.GetDriverKey(_devNode);
            if (string.IsNullOrEmpty(driverKey)) return (string.Empty, 0, string.Empty);

            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driverKey);
            if (key == null) return (string.Empty, 0, string.Empty);

            var name = (key.GetValue("DriverDesc") as string)?.Trim() ?? string.Empty;
            var driverVersion = ParseNvidiaDriverVersion(key.GetValue("DriverVersion") as string);
            var memoryGb = ParseMemoryGb(key.GetValue("HardwareInformation.qwMemorySize") ??
                                         key.GetValue("HardwareInformation.MemorySize"));

            return (name, memoryGb, driverVersion);
        }
        catch
        {
            return (string.Empty, 0, string.Empty);
        }
    }

    private static double ParseMemoryGb(object? value) => value switch
    {
        long memLong and > 0 => memLong / 1024.0 / 1024.0 / 1024.0,
        int memInt and > 0 => memInt / 1024.0 / 1024.0 / 1024.0,
        string memStr when long.TryParse(memStr, out var memStrLong) => memStrLong / 1024.0 / 1024.0 / 1024.0,
        byte[] { Length: >= 8 } bytes => BitConverter.ToUInt64(bytes) / 1024.0 / 1024.0 / 1024.0,
        byte[] { Length: >= 4 } bytes => BitConverter.ToUInt32(bytes) / 1024.0 / 1024.0 / 1024.0,
        _ => 0
    };

    /// <summary>
    ///     Универсальный метод, собирающий память и драйвер за один проход по реестру
    /// </summary>
    private static (double MemoryGb, string DriverVersion) GetRegistryGpuInformation(string targetGpuName)
    {
        try
        {
            using var videoKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\ControlSet001\Control\Video");
            if (videoKey == null) return (0, string.Empty);

            foreach (var provider in videoKey.GetSubKeyNames())
            {
                using var providerKey = videoKey.OpenSubKey(provider);
                if (providerKey == null) continue;

                foreach (var gpu in providerKey.GetSubKeyNames())
                {
                    using var gpuKey = providerKey.OpenSubKey(gpu);
                    if (gpuKey == null) continue;

                    // Смотрим, совпадает ли имя видеокарты
                    var adapterStr = gpuKey.GetValue("HardwareInformation.AdapterString") as string;
                    var driverDesc = gpuKey.GetValue("DriverDesc") as string;

                    if (!string.Equals(adapterStr, targetGpuName, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(driverDesc, targetGpuName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Совпадение найдено. Читаем драйвер
                    bool isNvidia = targetGpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
                    var rawDriverVer = gpuKey.GetValue(isNvidia ? "DriverVersion" : "RadeonSoftwareVersion") as string;
                    
                    var driverVersion = isNvidia ? ParseNvidiaDriverVersion(rawDriverVer) : (rawDriverVer ?? string.Empty);

                    // Читаем объем памяти
                    double memoryGb = 0;
                    var memObj = gpuKey.GetValue("HardwareInformation.qwMemorySize") ?? 
                                 gpuKey.GetValue("HardwareInformation.MemorySize");

                    if (memObj is long memLong and > 0)
                        memoryGb = memLong / 1024.0 / 1024.0 / 1024.0;
                    else if (memObj is int memInt and > 0)
                        memoryGb = memInt / 1024.0 / 1024.0 / 1024.0;
                    else if (memObj is string memStr && long.TryParse(memStr, out var memStrLong))
                        memoryGb = memStrLong / 1024.0 / 1024.0 / 1024.0;

                    if (memoryGb > 0 || !string.IsNullOrEmpty(driverVersion))
                    {
                        return (memoryGb, driverVersion);
                    }
                }
            }
        }
        catch
        {
            // Игнорируем ошибки прав доступа
        }

        return (0, string.Empty);
    }
    
    private static string ParseNvidiaDriverVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return string.Empty;

        var parts = version.Split('.');
        if (parts.Length != 4) return string.Empty;

        if (!int.TryParse(parts[2], out var c) || !int.TryParse(parts[3], out var dddd))
            return string.Empty;

        var internalMajor = c * 100 + (dddd / 100);
        var major = internalMajor - 1000;
        var minor = dddd % 100;

        return $"{major}.{minor:D2}";
    }

    private static double ClampValue(double input)
    {
        var truncated = Math.Truncate(input);
        var fractionalPart = input - truncated;
        return fractionalPart >= 0.95 ? Math.Ceiling(input) : input;
    }

    private static string DetermineMemoryType(string gpuName)
    {
        var name = gpuName.ToLowerInvariant();
        if (name.Contains("rtx 50")) return "GDDR7";
        if (name.Contains("rtx 40") || name.Contains("3090") || name.Contains("3080")) return "GDDR6X";
        if (name.Contains("rtx 30") || name.Contains("rtx 20") || name.Contains("gtx 16")) return "GDDR6";
        if (name.Contains("1080")) return "GDDR5X";
        if (name.Contains("gtx 7") || name.Contains("gtx 9") || name.Contains("gtx 10")) return "GDDR5";
        return "Unknown";
    }

    private static int EstimateMemoryBusWidth(string gpuName)
    {
        var name = gpuName.ToLowerInvariant();
        if (name.Contains("90") || name.Contains("80 ti")) return 384;
        if (name.Contains("80") || name.Contains("70 ti") || name.Contains("70") || name.Contains("60 ti")) return 256;
        return 128;
    }
}