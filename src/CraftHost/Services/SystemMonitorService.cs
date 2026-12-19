using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using CraftHost.Models;
using Microsoft.Win32;

namespace CraftHost.Services;

/// <summary>Мониторинг ресурсов ПК и процесса сервера (CPU, RAM, диск, сеть) без сторонних библиотек.</summary>
public sealed class SystemMonitorService : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    private readonly Func<int?> _serverProcessIdProvider;
    private readonly Func<string> _serverDirectoryProvider;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuSample;

    private long _prevNetDown;
    private long _prevNetUp;
    private DateTime _prevNetTime;

    private int _prevServerPid;
    private TimeSpan _prevServerCpu;
    private DateTime _prevServerTime;

    private string _cpuName = "";
    private int _processorCount = Environment.ProcessorCount;

    public ResourceSnapshot? Latest { get; private set; }

    public event Action<ResourceSnapshot>? SnapshotUpdated;

    public SystemMonitorService(Func<int?> serverProcessIdProvider, Func<string> serverDirectoryProvider)
    {
        _serverProcessIdProvider = serverProcessIdProvider;
        _serverDirectoryProvider = serverDirectoryProvider;
        _processorCount = Math.Max(1, Environment.ProcessorCount);
        _cpuName = ReadCpuName();
        SampleCpu(out _prevIdle, out _prevKernel, out _prevUser, out _);
        _hasCpuSample = true;
        (_prevNetDown, _prevNetUp) = ReadNetworkTotals();
        _prevNetTime = DateTime.UtcNow;
    }

    public void Start()
    {
        if (_loopTask != null) return;
        _loopTask = Task.Run(() => LoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        _cts.Cancel();
        if (_loopTask != null)
        {
            try { await _loopTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                ResourceSnapshot snapshot = TakeSnapshot();
                Latest = snapshot;
                SnapshotUpdated?.Invoke(snapshot);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SystemMonitor: {ex.Message}");
            }
        }
    }

    private ResourceSnapshot TakeSnapshot()
    {
        DateTime now = DateTime.UtcNow;
        double cpu = 0;
        if (SampleCpu(out ulong idle, out ulong kernel, out ulong user, out double total))
        {
            if (_hasCpuSample && total > 0)
            {
                ulong idleDelta = idle - _prevIdle;
                ulong kernelDelta = kernel - _prevKernel;
                ulong userDelta = user - _prevUser;
                ulong totalDelta = kernelDelta + userDelta;
                if (totalDelta > 0)
                {
                    cpu = Math.Clamp((1.0 - (double)idleDelta / totalDelta) * 100.0, 0, 100);
                }
            }
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuSample = true;
        }

        long ramTotal = 0, ramUsed = 0;
        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            ramTotal = (long)mem.TotalPhys;
            ramUsed = (long)(mem.TotalPhys - mem.AvailPhys);
        }

        long diskTotal = 0, diskUsed = 0;
        string diskName = "Диск";
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(_serverDirectoryProvider())) ?? Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var drive = new DriveInfo(root);
            if (drive.IsReady)
            {
                diskTotal = drive.TotalSize;
                diskUsed = drive.TotalSize - drive.AvailableFreeSpace;
                diskName = $"Диск {drive.Name.TrimEnd('\\')}";
            }
        }
        catch
        {
            // ignore
        }

        (long netDown, long netUp) = ReadNetworkTotals();
        double seconds = Math.Max(0.2, (now - _prevNetTime).TotalSeconds);
        double downSpeed = Math.Max(0, (netDown - _prevNetDown) / seconds);
        double upSpeed = Math.Max(0, (netUp - _prevNetUp) / seconds);
        _prevNetDown = netDown;
        _prevNetUp = netUp;
        _prevNetTime = now;

        double serverCpu = 0;
        long serverMemory = 0;
        bool serverRunning = false;
        int? pid = _serverProcessIdProvider();
        if (pid is > 0)
        {
            try
            {
                using Process process = Process.GetProcessById(pid.Value);
                if (!process.HasExited)
                {
                    serverRunning = true;
                    serverMemory = process.WorkingSet64;
                    TimeSpan cpuTime = process.TotalProcessorTime;
                    if (_prevServerPid == pid.Value && now > _prevServerTime)
                    {
                        double cpuSeconds = (cpuTime - _prevServerCpu).TotalSeconds;
                        double wallSeconds = (now - _prevServerTime).TotalSeconds;
                        if (wallSeconds > 0)
                        {
                            serverCpu = Math.Clamp(cpuSeconds / wallSeconds / _processorCount * 100.0, 0, 100);
                        }
                    }
                    _prevServerPid = pid.Value;
                    _prevServerCpu = cpuTime;
                    _prevServerTime = now;
                }
            }
            catch
            {
                _prevServerPid = 0;
            }
        }
        else
        {
            _prevServerPid = 0;
        }

        return new ResourceSnapshot
        {
            Timestamp = DateTime.Now,
            CpuPercent = cpu,
            RamUsedBytes = ramUsed,
            RamTotalBytes = ramTotal,
            DiskUsedBytes = diskUsed,
            DiskTotalBytes = diskTotal,
            DiskName = diskName,
            NetworkDownBytesPerSec = downSpeed,
            NetworkUpBytesPerSec = upSpeed,
            ServerRunning = serverRunning,
            ServerCpuPercent = serverCpu,
            ServerMemoryBytes = serverMemory,
            ProcessorCount = _processorCount,
            CpuName = _cpuName
        };
    }

    private static bool SampleCpu(out ulong idle, out ulong kernel, out ulong user, out double total)
    {
        idle = kernel = user = 0;
        total = 0;
        if (!GetSystemTimes(out FileTime idleFt, out FileTime kernelFt, out FileTime userFt))
        {
            return false;
        }
        idle = ToUlong(idleFt);
        kernel = ToUlong(kernelFt);
        user = ToUlong(userFt);
        total = kernel + user;
        return true;
    }

    private static ulong ToUlong(FileTime ft) => ((ulong)ft.HighDateTime << 32) | ft.LowDateTime;

    private static (long Down, long Up) ReadNetworkTotals()
    {
        long down = 0, up = 0;
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                try
                {
                    IPv4InterfaceStatistics stats = ni.GetIPv4Statistics();
                    down += stats.BytesReceived;
                    up += stats.BytesSent;
                }
                catch
                {
                    // Некоторые виртуальные адаптеры могут не отдавать статистику.
                }
            }
        }
        catch
        {
            // ignore
        }
        return (down, up);
    }

    private static string ReadCpuName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = key?.GetValue("ProcessorNameString") as string;
            return string.IsNullOrWhiteSpace(name) ? "Процессор" : name.Trim();
        }
        catch
        {
            return "Процессор";
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
