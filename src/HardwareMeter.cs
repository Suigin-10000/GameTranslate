using System;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed class HardwareMeter : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        internal uint Length, Load;
        internal ulong Physical, Available, Page, PageAvailable, Virtual, VirtualAvailable, Extended;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct CounterItem
    {
        [FieldOffset(8)] internal uint Status;
        [FieldOffset(16)] internal double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Load { internal uint Gpu, Memory; }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref Memory memory);
    [DllImport("pdh.dll")] private static extern uint PdhOpenQueryW(IntPtr source, IntPtr data, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr data, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format,
        ref uint bytes, out uint count, IntPtr items);
    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlShutdown();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensor, out uint temperature);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Load load);

    private volatile bool stopping;
    private Thread thread, temperatures;
    private volatile string latest = "CPU —  GPU —  RAM —";
    private volatile int cpuTemperature = -1, ramTemperature = -1, otherGpuTemperature = -1;
    internal string Latest { get { return latest; } }

    internal void Start()
    {
        thread = new Thread(Sample) { IsBackground = true };
        temperatures = new Thread(ReadSensors) { IsBackground = true };
        thread.Start();
        temperatures.Start();
    }

    private void Sample()
    {
        IntPtr query = IntPtr.Zero, counter = IntPtr.Zero;
        bool nvml = false;
        uint gpuCount = 0;
        ulong priorIdle, priorKernel, priorUser;
        bool previous = GetSystemTimes(out priorIdle, out priorKernel, out priorUser);
        try
        {
            if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out query) == 0)
                PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter);
            if (counter != IntPtr.Zero) PdhCollectQueryData(query);
            try
            {
                nvml = nvmlInit_v2() == 0;
                if (nvml) nvmlDeviceGetCount_v2(out gpuCount);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }

            while (!stopping)
            {
                Thread.Sleep(1000);
                if (stopping) break;
                ulong idle, kernel, user;
                int cpu = -1, gpu = -1, gpuTemperature = -1;
                if (GetSystemTimes(out idle, out kernel, out user))
                {
                    ulong total = kernel - priorKernel + user - priorUser;
                    if (previous && total > 0)
                        cpu = Clamp(100.0 - 100.0 * (idle - priorIdle) / total);
                    priorIdle = idle; priorKernel = kernel; priorUser = user; previous = true;
                }
                var memory = new Memory { Length = (uint)Marshal.SizeOf(typeof(Memory)) };
                int ram = GlobalMemoryStatusEx(ref memory) ? (int)memory.Load : -1;
                if (counter != IntPtr.Zero && PdhCollectQueryData(query) == 0) gpu = ReadGpu(counter);
                try
                {
                    int bestLoad = -1;
                    for (uint index = 0; index < gpuCount; index++)
                    {
                        IntPtr device;
                        Load load;
                        if (nvmlDeviceGetHandleByIndex_v2(index, out device) != 0 ||
                            nvmlDeviceGetUtilizationRates(device, out load) != 0 || load.Gpu <= bestLoad) continue;
                        bestLoad = (int)load.Gpu;
                        uint temp;
                        gpuTemperature = nvmlDeviceGetTemperature(device, 0, out temp) == 0 ? (int)temp : -1;
                    }
                    if (bestLoad >= 0) gpu = Math.Max(bestLoad, gpu);
                }
                catch (EntryPointNotFoundException) { gpuCount = 0; }
                latest = Item("CPU", cpu, cpuTemperature) + "  " + Item("GPU", gpu,
                    gpuTemperature >= 0 ? gpuTemperature : otherGpuTemperature) + "  " + Item("RAM", ram, ramTemperature);
            }
        }
        finally
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
            if (nvml) nvmlShutdown();
        }
    }

    private static int ReadGpu(IntPtr counter)
    {
        uint bytes = 0, count;
        const uint format = 0x200;
        if (PdhGetFormattedCounterArrayW(counter, format, ref bytes, out count, IntPtr.Zero) != 0x800007d2 ||
            bytes == 0 || bytes > 16 * 1024 * 1024) return -1;
        IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, format, ref bytes, out count, buffer) != 0) return -1;
            var engines = new System.Collections.Generic.Dictionary<string, double>();
            int size = Marshal.SizeOf(typeof(CounterItem));
            for (int i = 0; i < count; i++)
            {
                IntPtr address = IntPtr.Add(buffer, size * i);
                var item = (CounterItem)Marshal.PtrToStructure(address, typeof(CounterItem));
                if (item.Status > 1 || Double.IsNaN(item.Value)) continue;
                string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(address));
                int adapter = String.IsNullOrEmpty(name) ? -1 : name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                if (adapter < 0) continue;
                string engine = name.Substring(adapter);
                double value;
                engines.TryGetValue(engine, out value);
                engines[engine] = value + item.Value;
            }
            double peak = -1;
            foreach (double value in engines.Values) peak = Math.Max(peak, value);
            return peak < 0 ? -1 : Clamp(peak);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void ReadSensors()
    {
        while (!stopping)
        {
            int cpu = -1, ram = -1, gpu = -1;
            try
            {
                using (var query = new ManagementObjectSearcher(@"root\LibreHardwareMonitor",
                    "SELECT Identifier,Name,Value FROM Sensor WHERE SensorType='Temperature'"))
                using (ManagementObjectCollection sensors = query.Get())
                {
                    foreach (ManagementObject sensor in sensors)
                    using (sensor)
                    {
                        string id = Convert.ToString(sensor["Identifier"]);
                        string name = Convert.ToString(sensor["Name"]);
                        object reading = sensor["Value"];
                        if (reading == null) continue;
                        float value = Convert.ToSingle(reading, CultureInfo.InvariantCulture);
                        if (value <= 0 || value > 130) continue;
                        int temp = (int)Math.Round(value);
                        if (id.StartsWith("/intelcpu/") || id.StartsWith("/amdcpu/"))
                            cpu = Math.Max(cpu, temp);
                        else if (id.StartsWith("/gpu-")) gpu = Math.Max(gpu, temp);
                        else if (id.StartsWith("/ram/") || name.IndexOf("DIMM", StringComparison.OrdinalIgnoreCase) >= 0)
                            ram = Math.Max(ram, temp);
                    }
                }
            }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            cpuTemperature = cpu; ramTemperature = ram; otherGpuTemperature = gpu;
            for (int i = 0; i < 5 && !stopping; i++) Thread.Sleep(1000);
        }
    }

    private static int Clamp(double value) { return (int)Math.Round(Math.Max(0, Math.Min(100, value))); }
    private static string Item(string name, int percent, int temperature)
    {
        return name + " " + (percent < 0 ? "—" : percent + "%") + (temperature < 0 ? "" : " " + temperature + "°C");
    }

    public void Dispose() { stopping = true; }
}
