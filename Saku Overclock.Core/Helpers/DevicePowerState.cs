using System.Runtime.InteropServices;

namespace Saku_Overclock.Core.Helpers;

internal static unsafe partial class DevicePowerState
{
    private const uint CrSuccess = 0;
    private const uint CmGetIdListFilterPresent = 0x100;
    private const uint CmGetIdListFilterClass = 0x200;
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string NvidiaPrefix = @"PCI\VEN_10DE";

    private const uint PowerDeviceD3 = 4;

    private static readonly Guid DevicePropertiesFmtId = new("a45c254e-df1c-4efd-8020-67d146a850e0");

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CmPowerData
    {
        public uint Size;
        public uint MostRecentPowerState;
        public uint Capabilities;
        public uint D1Latency;
        public uint D2Latency;
        public uint D3Latency;
        public fixed uint PowerStateMapping[7];
        public uint DeepestSystemWake;
    }

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_List_Size(uint* pulLen, string pszFilter, uint ulFlags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_List(string pszFilter, char* buffer, uint bufferLen, uint ulFlags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW")]
    private static partial uint CM_Locate_DevNode(uint* pdnDevInst, char* pDeviceId, uint ulFlags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static partial uint CM_Get_DevNode_Property(uint dnDevInst, DevPropKey* propertyKey, uint* propertyType,
        byte* propertyBuffer, uint* propertyBufferSize, uint ulFlags);

    /// <summary>
    ///     Находит подключённую видеокарту Nvidia (по номеру PCI шины если он известен). 0 — не найдена
    /// </summary>
    public static uint FindNvidiaDevNode(uint? busNumber)
    {
        try
        {
            uint length = 0;
            const uint flags = CmGetIdListFilterClass | CmGetIdListFilterPresent;
            if (CM_Get_Device_ID_List_Size(&length, DisplayClassGuid, flags) != CrSuccess || length == 0)
                return 0;

            var buffer = new char[length];
            fixed (char* pBuffer = buffer)
            {
                if (CM_Get_Device_ID_List(DisplayClassGuid, pBuffer, length, flags) != CrSuccess)
                    return 0;

                uint fallback = 0;
                var start = 0;

                // Список строк, разделённых '\0' в конце двойной '\0'
                for (var i = 0; i < buffer.Length; i++)
                {
                    if (buffer[i] != '\0') continue;
                    if (i == start) break;

                    var id = new ReadOnlySpan<char>(buffer, start, i - start);
                    var pId = pBuffer + start;
                    start = i + 1;

                    if (!id.StartsWith(NvidiaPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    uint devInst = 0;
                    if (CM_Locate_DevNode(&devInst, pId, 0) != CrSuccess || devInst == 0)
                        continue;

                    // Отключена в диспетчере устройств или нет драйвера
                    if (TryGetUInt32(devInst, 27, out var problem) && problem != 0) // DEVPKEY_Device_ProblemCode
                        continue;

                    if (!busNumber.HasValue)
                        return devInst;

                    if (TryGetUInt32(devInst, 23, out var bus) && bus == busNumber.Value) // DEVPKEY_Device_BusNumber
                        return devInst;

                    if (fallback == 0) fallback = devInst;
                }

                return fallback;
            }
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    ///     Проверка видеокарты на сон
    /// <returns>true, если устройство сейчас в D3 (спит). При ошибке или неизвестном устройстве - false</returns>
    /// </summary>
    public static bool IsSleeping(uint devInst)
    {
        if (devInst == 0) return false;

        var key = new DevPropKey { FmtId = DevicePropertiesFmtId, Pid = 32 }; // DEVPKEY_Device_PowerData
        var data = new CmPowerData();
        uint type = 0;
        var size = (uint)sizeof(CmPowerData);

        if (CM_Get_DevNode_Property(devInst, &key, &type, (byte*)&data, &size, 0) != CrSuccess ||
            size < 8)
            return false;

        return data.MostRecentPowerState == PowerDeviceD3;
    }

    public static uint? GetBusNumber(uint devInst) =>
        devInst != 0 && TryGetUInt32(devInst, 23, out var bus) ? bus : null; // DEVPKEY_Device_BusNumber

    /// <summary>
    ///     Название устройства из диспетчера устройств
    /// </summary>
    public static string GetDeviceDescription(uint devInst) => GetStringProperty(devInst, 2); // (DEVPKEY_Device_DeviceDesc)

    /// <summary>
    ///     Ключ драйвера устройства относительно CurrentControlSet\Control\Class, (DEVPKEY_Device_Driver)
    /// </summary>
    public static string GetDriverKey(uint devInst) => GetStringProperty(devInst, 11);

    private static string GetStringProperty(uint devInst, uint pid)
    {
        if (devInst == 0) return string.Empty;

        var key = new DevPropKey { FmtId = DevicePropertiesFmtId, Pid = pid };
        var buffer = stackalloc char[256];
        uint type = 0;
        uint size = 256 * sizeof(char);

        if (CM_Get_DevNode_Property(devInst, &key, &type, (byte*)buffer, &size, 0) != CrSuccess)
            return string.Empty;

        return new string(buffer, 0, (int)(size / sizeof(char))).TrimEnd('\0').Trim();
    }

    private static bool TryGetUInt32(uint devInst, uint pid, out uint value)
    {
        var key = new DevPropKey { FmtId = DevicePropertiesFmtId, Pid = pid };
        uint result = 0;
        uint type = 0;
        var size = (uint)sizeof(uint);

        var ok = CM_Get_DevNode_Property(devInst, &key, &type, (byte*)&result, &size, 0) == CrSuccess &&
                 size == sizeof(uint);
        value = result;
        return ok;
    }
}
