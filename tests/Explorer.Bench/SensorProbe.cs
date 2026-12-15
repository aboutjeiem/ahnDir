using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Explorer.Bench;

/// <summary>
/// What Windows 11 will tell a plain, unelevated program about the machine it runs on:
/// CPU, memory, disk and GPU load, and how much of the temperature question it answers.
/// </summary>
/// <remarks>
/// <para>
/// Written to settle whether a hardware monitor could live in this app without the
/// kernel driver that HWiNFO, LibreHardwareMonitor and Ryzen Master install. Everything
/// here is a call into a DLL that ships with Windows, from a normal user account. The
/// answer, measured on the development PC (Ryzen 5 9600X, RTX 5070, Windows 11 26300):
/// </para>
/// <list type="bullet">
/// <item>CPU, RAM, disk and GPU <b>load</b>: yes, all of it, for well under a millisecond.</item>
/// <item>GPU <b>temperature</b>, fan and power: yes -- 34.2 C on the 5070 -- through the
/// undocumented D3DKMT call Task Manager itself uses.</item>
/// <item>NVMe SSD <b>temperature</b> and wear: yes -- 38 C, 1 % used -- through a
/// documented IOCTL that needs no elevation.</item>
/// <item>SATA SSD and HDD temperature: no. ATA SMART needs an elevated handle.</item>
/// <item>CPU <b>temperature</b>: no. The only user-mode source Windows offers is the ACPI
/// thermal zone (<c>MSAcpi_ThermalZoneTemperature</c>), which this desktop reports as
/// unsupported, and a real core temperature means reading an MSR from a driver.</item>
/// </list>
/// <para>
/// Run it with <c>Explorer.Bench --sensors</c>. It only reads.
/// </para>
/// </remarks>
internal static class SensorProbe
{
    public static void Run()
    {
        CpuAndMemory();
        Counters();
        DriveTemperatures();
        GpuPerformance();
    }

    // ---------------------------------------------------------------- CPU and memory

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
        public ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    /// <summary>
    /// The cheapest two readings there are, and the ones Task Manager's headline numbers
    /// come from. CPU load is a difference between two samples -- kernel and user time
    /// include idle time, so the busy share is (kernel + user - idle) / (kernel + user).
    /// </summary>
    private static void CpuAndMemory()
    {
        Console.WriteLine("CPU and RAM -- GetSystemTimes, GlobalMemoryStatusEx (documented, no elevation)");

        GetSystemTimes(out long idleBefore, out long kernelBefore, out long userBefore);
        Thread.Sleep(500);
        GetSystemTimes(out long idleAfter, out long kernelAfter, out long userAfter);

        double idle = idleAfter - idleBefore;
        double total = (kernelAfter - kernelBefore) + (userAfter - userBefore);
        Console.WriteLine($"  CPU over 500 ms            {(total <= 0 ? 0 : (total - idle) / total * 100),7:F1} %");

        var memory = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref memory);
        Console.WriteLine($"  RAM                        {memory.MemoryLoad,7} %   " +
            $"{(memory.TotalPhysical - memory.AvailablePhysical) / 1024.0 / 1024 / 1024:F1} of " +
            $"{memory.TotalPhysical / 1024.0 / 1024 / 1024:F1} GB");

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) GetSystemTimes(out _, out _, out _);
        Console.WriteLine($"  cost of one reading        {clock.Elapsed.TotalMilliseconds / 100,7:F3} ms");
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- performance counters

    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? source, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format,
        ref uint bufferSize, out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public IntPtr Name;
        public uint Status;
        public uint Padding;    // the union behind it is 8-byte aligned
        public double Value;
    }

    /// <summary>
    /// GPU load has no API of its own: it is a performance counter, the same one Task
    /// Manager reads, and <c>pdh.dll</c> is how a program gets at it without WMI.
    /// </summary>
    /// <remarks>
    /// <c>\GPU Engine(*)</c> has one instance per process per engine -- several hundred on
    /// an ordinary desktop -- and the figure people call "GPU usage" is the busiest engine
    /// type summed across processes, not the sum of everything. Counters that measure a
    /// rate need two collections separated in time; the second number here is the cost of
    /// one refresh once the query is open, which is what a running monitor would pay.
    /// </remarks>
    private static void Counters()
    {
        Console.WriteLine("Load -- performance counters through pdh.dll (documented, no elevation)");

        Counter(@"\Processor Information(_Total)\% Processor Utility");
        Counter(@"\PhysicalDisk(_Total)\% Disk Time");
        Counter(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
        Counter(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
        Counter(@"\GPU Engine(*)\Utilization Percentage");
        Counter(@"\GPU Adapter Memory(*)\Dedicated Usage");
        Console.WriteLine();
    }

    private static void Counter(string path)
    {
        if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query) != 0)
        {
            Console.WriteLine($"  {Shorten(path)} query could not be opened");
            return;
        }

        try
        {
            uint status = PdhAddEnglishCounterW(query, path, IntPtr.Zero, out IntPtr counter);
            if (status != 0)
            {
                Console.WriteLine($"  {Shorten(path)} not available on this PC (0x{status:x8})");
                return;
            }

            // A rate needs a baseline and a second sample a moment later.
            PdhCollectQueryData(query);
            Thread.Sleep(1000);
            PdhCollectQueryData(query);

            (uint instances, double sum) = Read(counter);

            // What a refresh costs with the query already open.
            var clock = Stopwatch.StartNew();
            const int rounds = 20;
            for (int i = 0; i < rounds; i++)
            {
                PdhCollectQueryData(query);
                Read(counter);
            }

            Console.WriteLine($"  {Shorten(path)} {sum,18:N2}   instances {instances,4}   " +
                $"{clock.Elapsed.TotalMilliseconds / rounds,6:F3} ms per refresh");
        }
        finally
        {
            PdhCloseQuery(query);
        }
    }

    private static (uint Instances, double Sum) Read(IntPtr counter)
    {
        uint size = 0;
        if (PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref size, out _, IntPtr.Zero) != PdhMoreData)
            return (0, 0);

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref size, out uint items, buffer) != 0)
                return (0, 0);

            double sum = 0;
            int stride = Marshal.SizeOf<CounterItem>();
            for (int i = 0; i < items; i++) sum += Marshal.PtrToStructure<CounterItem>(buffer + i * stride).Value;

            return (items, sum);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string Shorten(string path) => path.PadRight(52)[..52];

    // ---------------------------------------------------------------- drive temperature

    private const int IoctlStorageQueryProperty = 0x2D1400;

    /// <summary>StorageDeviceProtocolSpecificProperty: ask the drive in its own protocol.</summary>
    private const int ProtocolSpecificProperty = 50;

    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const int NvmeSmartLogPage = 0x02;

    /// <summary>Offset of STORAGE_PROTOCOL_SPECIFIC_DATA inside STORAGE_PROPERTY_QUERY.</summary>
    private const int SpecificOffset = 8;

    private const int SpecificSize = 40;
    private const int LogSize = 512;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr device, int code, byte[] input, int inputSize,
        byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// An NVMe drive's own SMART log: temperature, wear and warning flags.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handle is opened with <b>no</b> access rights at all, which is the whole trick:
    /// a query IOCTL needs none, and asking for GENERIC_READ on a physical drive is what
    /// would demand elevation. PowerShell's <c>Get-StorageReliabilityCounter</c> reports
    /// the same numbers and does require administrator, because it goes through WMI.
    /// </para>
    /// <para>
    /// SATA drives answer ERROR_INVALID_FUNCTION here: their SMART data is an ATA command,
    /// which does need an elevated handle. So on a mixed machine some drives report a
    /// temperature and some cannot, and a monitor has to be comfortable saying so.
    /// </para>
    /// </remarks>
    private static void DriveTemperatures()
    {
        Console.WriteLine("Drive temperature -- NVMe SMART log through IOCTL_STORAGE_QUERY_PROPERTY (documented, no elevation)");

        var request = new byte[SpecificOffset + SpecificSize];
        BitConverter.GetBytes(ProtocolSpecificProperty).CopyTo(request, 0);
        BitConverter.GetBytes(0).CopyTo(request, 4);                               // PropertyStandardQuery
        BitConverter.GetBytes(ProtocolTypeNvme).CopyTo(request, SpecificOffset);
        BitConverter.GetBytes(NvmeDataTypeLogPage).CopyTo(request, SpecificOffset + 4);
        BitConverter.GetBytes(NvmeSmartLogPage).CopyTo(request, SpecificOffset + 8);
        BitConverter.GetBytes(0).CopyTo(request, SpecificOffset + 12);
        BitConverter.GetBytes(SpecificSize).CopyTo(request, SpecificOffset + 16);  // data offset
        BitConverter.GetBytes(LogSize).CopyTo(request, SpecificOffset + 20);       // data length

        for (int drive = 0; drive < 16; drive++)
        {
            IntPtr handle = CreateFileW($@"\\.\PhysicalDrive{drive}", 0,
                3 /* share read and write */, IntPtr.Zero, 3 /* open existing */, 0, IntPtr.Zero);

            if (handle == new IntPtr(-1)) continue;

            try
            {
                var output = new byte[SpecificOffset + SpecificSize + LogSize];
                var clock = Stopwatch.StartNew();
                bool ok = DeviceIoControl(handle, IoctlStorageQueryProperty, request, request.Length,
                    output, output.Length, out int returned, IntPtr.Zero);
                double ms = clock.Elapsed.TotalMilliseconds;

                if (!ok || returned < SpecificOffset + SpecificSize + 8)
                {
                    int error = Marshal.GetLastWin32Error();
                    Console.WriteLine($"  PhysicalDrive{drive,-2}               no SMART log over NVMe " +
                        $"({(error == 1 ? "not an NVMe drive -- ATA SMART needs elevation" : "error " + error)})");
                    continue;
                }

                int log = SpecificOffset + SpecificSize;

                // Composite temperature is two bytes of Kelvin at offset 1 of the log page.
                int kelvin = BitConverter.ToUInt16(output, log + 1);
                byte warnings = output[log];
                byte used = output[log + 5];
                Console.WriteLine($"  PhysicalDrive{drive,-2}               {kelvin - 273,4} C      " +
                    $"wear {used,3} %   warnings 0x{warnings:x2}   {ms,6:F3} ms");
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- GPU temperature

    /// <summary>KMTQAITYPE_ADAPTERPERFDATA.</summary>
    private const int AdapterPerfData = 62;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo
    {
        public uint Adapter;
        public Luid AdapterLuid;
        public uint SourceCount;
        public int PrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters
    {
        public uint Count;
        public IntPtr Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint Adapter;
        public int Type;
        public IntPtr PrivateDriverData;
        public int PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct PerformanceData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOverclocked;
        public ulong MemoryBandwidth;
        public ulong PcieBandwidth;
        public uint FanRpm;
        public uint Power;          // tenths of a percent of the card's limit
        public uint Temperature;    // tenths of a degree Celsius
        public byte PowerStateOverride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterHandle { public uint Adapter; }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref EnumAdapters adapters);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo info);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref AdapterHandle adapter);

    /// <summary>
    /// GPU temperature, fan speed, power and memory clock, straight from the display
    /// kernel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one reading here that is <b>not documented</b>. There is no public
    /// Windows API for GPU temperature; Task Manager shows it anyway, and this is how --
    /// <c>D3DKMTQueryAdapterInfo</c> with a query type that is declared in the WDK header
    /// and described nowhere. It has been stable for years and costs about a microsecond,
    /// but a struct that is not contracted can change, so anything built on it reads the
    /// values defensively and does without them if the call fails.
    /// </para>
    /// <para>
    /// It fails for adapters that are not real cards -- a virtual display driver returns
    /// STATUS_INVALID_PARAMETER -- which is the normal case to skip, not an error to show.
    /// </para>
    /// </remarks>
    private static void GpuPerformance()
    {
        Console.WriteLine("GPU temperature -- D3DKMTQueryAdapterInfo (UNDOCUMENTED, no elevation)");

        var list = new EnumAdapters();
        if (D3DKMTEnumAdapters2(ref list) != 0)
        {
            Console.WriteLine("  adapters could not be counted");
            return;
        }

        int stride = Marshal.SizeOf<AdapterInfo>();
        IntPtr adapters = Marshal.AllocHGlobal(stride * (int)list.Count);
        try
        {
            list.Adapters = adapters;
            if (D3DKMTEnumAdapters2(ref list) != 0)
            {
                Console.WriteLine("  adapters could not be listed");
                return;
            }

            IntPtr data = Marshal.AllocHGlobal(Marshal.SizeOf<PerformanceData>());
            try
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var adapter = Marshal.PtrToStructure<AdapterInfo>(adapters + i * stride);
                    string name = $"luid 0x{adapter.AdapterLuid.High:x8}_0x{adapter.AdapterLuid.Low:x8}";

                    Marshal.StructureToPtr(default(PerformanceData), data, false);
                    var query = new QueryAdapterInfo
                    {
                        Adapter = adapter.Adapter,
                        Type = AdapterPerfData,
                        PrivateDriverData = data,
                        PrivateDriverDataSize = Marshal.SizeOf<PerformanceData>(),
                    };

                    var clock = Stopwatch.StartNew();
                    int status = D3DKMTQueryAdapterInfo(ref query);
                    double ms = clock.Elapsed.TotalMilliseconds;

                    // Enumerating opened these handles; close each one, answered or not.
                    var close = new AdapterHandle { Adapter = adapter.Adapter };
                    D3DKMTCloseAdapter(ref close);

                    if (status != 0)
                    {
                        Console.WriteLine($"  {name}   no performance data (0x{status:x8}, " +
                            "usually a virtual adapter)");
                        continue;
                    }

                    var performance = Marshal.PtrToStructure<PerformanceData>(data);
                    Console.WriteLine($"  {name}   {performance.Temperature / 10.0,5:F1} C   " +
                        $"fan {performance.FanRpm,5} rpm   power {performance.Power / 10.0,5:F1} %   " +
                        $"memory {performance.MemoryFrequency / 1_000_000.0,6:F0} of " +
                        $"{performance.MaxMemoryFrequency / 1_000_000.0:F0} MHz   {ms:F3} ms");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(adapters);
        }

        Console.WriteLine();
        Console.WriteLine("CPU temperature -- not available. The ACPI thermal zone");
        Console.WriteLine("  (MSAcpi_ThermalZoneTemperature, root\\wmi) reports \"not supported\" on this");
        Console.WriteLine("  desktop, and a real core temperature means reading an MSR from a kernel");
        Console.WriteLine("  driver -- which is what the hardware monitors install.");
    }
}
