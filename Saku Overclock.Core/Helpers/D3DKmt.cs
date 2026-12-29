using System.Runtime.InteropServices;

namespace Saku_Overclock.Core.Helpers;

internal static unsafe partial class D3DKmt
{
    private const int MaxAdapters = 32;
    private const int MaxNodes = 64;
    private const uint NvidiaVendorId = 0x10DE;

    private const int StatisticsSize = 0x328;
    private static readonly int ResultOffset = IntPtr.Size == 8 ? 24 : 16;
    private static readonly int QueryElementOffset = ResultOffset + 776;

    private const int StatisticsTypeAdapter = 0;
    private const int StatisticsTypeNode = 5;

    private const int QueryTypeAdapterAddress = 6;
    private const int QueryTypeNodeMetadata = 25;
    private const int QueryTypePhysicalAdapterDeviceIds = 31;

    private const uint EngineType3D = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo
    {
        public uint hAdapter;
        public Luid AdapterLuid;
        public uint NumOfSources;
        public int bPrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters2
    {
        public uint NumAdapters;
        public AdapterInfo* pAdapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint hAdapter;
        public int Type;
        public void* pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterAddress
    {
        public uint BusNumber;
        public uint DeviceNumber;
        public uint FunctionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryDeviceIds
    {
        public uint PhysicalAdapterIndex;
        public uint VendorId;
        public uint DeviceId;
        public uint SubVendorId;
        public uint SubSystemId;
        public uint RevisionId;
        public uint BusType;
    }

    // D3DKMT_NODEMETADATA (WDDM 2.0+)
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct NodeMetadata
    {
        public uint NodeOrdinalAndAdapterIndex;
        public uint EngineType;
        public fixed char FriendlyName[32];
        public uint Flags;
        public byte GpuMmuSupported;
        public byte IoMmuSupported;
    }

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTEnumAdapters2(EnumAdapters2* pAdapters);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTQueryAdapterInfo(QueryAdapterInfo* pAdapterInfo);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTQueryStatistics(byte* pStatistics);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTCloseAdapter(uint* pCloseAdapter);

    /// <summary>
    ///     Находит адаптер Nvidia и список его 3D движков
    /// </summary>
    public static bool TryFindNvidiaAdapter(uint? busNumber, out Luid luid, out uint[] nodes)
    {
        luid = default;
        nodes = [];

        var enumArgs = new EnumAdapters2();
        if (D3DKMTEnumAdapters2(&enumArgs) != 0 || enumArgs.NumAdapters == 0)
            return false;

        var capacity = Math.Min(enumArgs.NumAdapters, MaxAdapters);
        var adapters = stackalloc AdapterInfo[(int)capacity];
        enumArgs.NumAdapters = capacity;
        enumArgs.pAdapters = adapters;

        if (D3DKMTEnumAdapters2(&enumArgs) != 0)
            return false;

        var count = (int)Math.Min(enumArgs.NumAdapters, capacity);

        try
        {
            var found = -1;
            var vendorFallback = -1;

            for (var i = 0; i < count; i++)
            {
                var hAdapter = adapters[i].hAdapter;

                if (busNumber.HasValue)
                {
                    var address = new AdapterAddress();
                    if (QueryInfo(hAdapter, QueryTypeAdapterAddress, &address, (uint)sizeof(AdapterAddress)) &&
                        address.BusNumber == busNumber.Value)
                    {
                        found = i;
                        break;
                    }
                }

                if (vendorFallback < 0)
                {
                    var ids = new QueryDeviceIds();
                    if (QueryInfo(hAdapter, QueryTypePhysicalAdapterDeviceIds, &ids, (uint)sizeof(QueryDeviceIds)) &&
                        ids.VendorId == NvidiaVendorId)
                    {
                        vendorFallback = i;
                    }
                }
            }

            if (found < 0) found = vendorFallback;
            if (found < 0) return false;

            luid = adapters[found].AdapterLuid;
            nodes = Get3DNodes(adapters[found].hAdapter, luid);
            return nodes.Length > 0;
        }
        finally
        {
            // Хендлы полученные через D3DKMTEnumAdapters2 нужно закрыть
            for (var i = 0; i < count; i++)
            {
                var hAdapter = adapters[i].hAdapter;
                D3DKMTCloseAdapter(&hAdapter);
            }
        }
    }

    /// <summary>
    ///     Суммарное время работы движка в единицах 100 нс, -1 при ошибке
    /// </summary>
    public static long GetNodeRunningTime(Luid luid, uint nodeId)
    {
        var stats = stackalloc byte[StatisticsSize];
        new Span<byte>(stats, StatisticsSize).Clear();

        *(int*)stats = StatisticsTypeNode;
        *(Luid*)(stats + 4) = luid;
        *(uint*)(stats + QueryElementOffset) = nodeId;

        if (D3DKMTQueryStatistics(stats) != 0)
            return -1;

        // QueryResult.NodeInformation.GlobalInformation.RunningTime
        return *(long*)(stats + ResultOffset);
    }

    private static uint[] Get3DNodes(uint hAdapter, Luid luid)
    {
        var stats = stackalloc byte[StatisticsSize];
        new Span<byte>(stats, StatisticsSize).Clear();

        *(int*)stats = StatisticsTypeAdapter;
        *(Luid*)(stats + 4) = luid;

        if (D3DKMTQueryStatistics(stats) != 0)
            return [];

        // QueryResult.AdapterInformation.NodeCount
        var nodeCount = (int)Math.Min(*(uint*)(stats + ResultOffset + 4), MaxNodes);
        if (nodeCount == 0)
            return [];

        var result = stackalloc uint[nodeCount];
        var found = 0;

        for (uint node = 0; node < nodeCount; node++)
        {
            var metadata = new NodeMetadata { NodeOrdinalAndAdapterIndex = node };
            if (QueryInfo(hAdapter, QueryTypeNodeMetadata, &metadata, (uint)sizeof(NodeMetadata)) &&
                metadata.EngineType == EngineType3D)
            {
                result[found++] = node;
            }
        }

        if (found > 0)
            return new Span<uint>(result, found).ToArray();

        // Тип движков не удалось определить — берём максимум по всем, как диспетчер задач
        var all = new uint[nodeCount];
        for (uint node = 0; node < nodeCount; node++) all[node] = node;
        return all;
    }

    private static bool QueryInfo(uint hAdapter, int type, void* data, uint size)
    {
        var query = new QueryAdapterInfo
        {
            hAdapter = hAdapter,
            Type = type,
            pPrivateDriverData = data,
            PrivateDriverDataSize = size
        };

        return D3DKMTQueryAdapterInfo(&query) == 0;
    }
}
