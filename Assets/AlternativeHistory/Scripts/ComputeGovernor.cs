using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AlternativeHistory
{
    public readonly struct ComputeSnapshot
    {
        public readonly double? CpuPercent;
        public readonly double? GpuPercent;
        public readonly int CpuRatePercent;
        public readonly double GpuDutyCycle;
        public readonly bool CpuRateActive;
        public readonly bool CpuJobRateActive;
        public readonly bool CpuAffinityActive;
        public readonly bool GpuDutyActive;
        public bool CpuLimitApplied => CpuRateActive;

        internal ComputeSnapshot(double? cpu, double? gpu, int rate, double duty,
            bool cpuJobActive, bool cpuAffinityActive, bool gpuActive)
        {
            CpuPercent = cpu;
            GpuPercent = gpu;
            CpuRatePercent = rate;
            GpuDutyCycle = duty;
            CpuJobRateActive = cpuJobActive;
            CpuAffinityActive = cpuAffinityActive;
            CpuRateActive = cpuJobActive || cpuAffinityActive;
            GpuDutyActive = gpuActive;
        }
    }

    public sealed class ComputeGovernor
    {
        private const int TargetPercent = 90;
        private const int TickMilliseconds = 150;
        private const int MeasurementTicks = 6;

        public static ComputeGovernor Shared { get; } = new ComputeGovernor();

        private readonly object gate = new object();
        private readonly List<Worker> workers = new List<Worker>();
        private readonly Timer timer;
        private int ticks;
        private int budget = TargetPercent;
        private double? cpu;
        private double? gpu;
        private double duty = TargetPercent / 100.0;
        private double cpuDuty = 1;
        private ulong lastIdle;
        private ulong lastTotal;
        private IntPtr nvmlDevice;
        private bool nvmlProbed;
        private bool nvmlInitialized;
        private bool suspendAvailable = true;
        private bool closing;

        private ComputeGovernor()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                timer = new Timer(Tick, null, 0, TickMilliseconds);
                AppDomain.CurrentDomain.ProcessExit += OnShutdown;
                AppDomain.CurrentDomain.DomainUnload += OnShutdown;
            }
        }

        public ComputeSnapshot Snapshot
        {
            get
            {
                lock (gate)
                {
                    bool gpuActive = gpu.HasValue && suspendAvailable
                        && workers.Exists(worker => worker.UsesGpu && worker.CanSuspend);
                    return new ComputeSnapshot(cpu, gpu, budget, gpuActive ? duty : 1,
                        workers.Exists(worker => worker.JobRateActive),
                        workers.Exists(worker => worker.AffinityActive), gpuActive);
                }
            }
        }

        public int SuggestedCpuThreads =>
            Math.Max(1, Environment.ProcessorCount * Snapshot.CpuRatePercent / 100);

        public bool CpuLimitApplied => Snapshot.CpuLimitApplied;

        public async Task WaitForCapacityAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ComputeSnapshot current = Snapshot;
                if (current.CpuPercent.GetValueOrDefault() < TargetPercent
                    && current.GpuPercent.GetValueOrDefault() < TargetPercent)
                    return;
                await Task.Delay(250, token).ConfigureAwait(false);
            }
        }

        public IDisposable Attach(Process process, bool usesGpu)
        {
            if (process == null) throw new ArgumentNullException(nameof(process));
            if (timer == null) return EmptyLease.Instance;
            try
            {
                IntPtr handle = process.Handle;
                lock (gate)
                {
                    if (closing) return EmptyLease.Instance;
                    foreach (Worker existing in workers)
                    {
                        if (existing.Job != IntPtr.Zero
                            && Native.IsProcessInJob(handle, existing.Job, out bool member) && member)
                            return EmptyLease.Instance;
                    }
                    if (!IsOwnDescendant(handle)) return EmptyLease.Instance;

                    IntPtr job = Native.CreateJobObject(IntPtr.Zero, null);
                    var limits = new Native.JobExtendedLimits();
                    limits.Basic.Flags = 0x2000;
                    bool killOnClose = job != IntPtr.Zero
                        && Native.SetExtendedLimits(job, 9, ref limits, (uint)Marshal.SizeOf<Native.JobExtendedLimits>());
                    if (job != IntPtr.Zero && !Native.AssignProcessToJobObject(job, handle))
                    {
                        Native.CloseHandle(job);
                        job = IntPtr.Zero;
                    }
                    var worker = new Worker(this, job, handle, usesGpu, killOnClose);
                    if (job == IntPtr.Zero && !worker.HasProcessHandle) return EmptyLease.Instance;
                    workers.Add(worker);
                    DistributeCpuBudget();
                    return worker;
                }
            }
            catch (InvalidOperationException) { return EmptyLease.Instance; }
            catch (Win32Exception) { return EmptyLease.Instance; }
        }

        private static bool IsOwnDescendant(IntPtr process)
        {
            uint owner = Native.GetCurrentProcessId();
            IntPtr ancestor = process;
            try
            {
                for (int generation = 0; generation < 16; generation++)
                {
                    if (Native.NtQueryInformationProcess(ancestor, 0, out Native.ProcessBasicInfo info,
                        Marshal.SizeOf<Native.ProcessBasicInfo>(), out _) != 0)
                        return false;
                    long parentId = info.ParentProcessId.ToInt64();
                    if (parentId == owner) return true;
                    if (parentId <= 0 || parentId > uint.MaxValue) return false;
                    IntPtr parent = Native.OpenProcess(Native.QueryLimited, false, (uint)parentId);
                    if (parent == IntPtr.Zero) return false;
                    bool validParent = Native.GetProcessTimes(ancestor, out Native.FileTime childStart, out _, out _, out _)
                        && Native.GetProcessTimes(parent, out Native.FileTime parentStart, out _, out _, out _)
                        && parentStart.Value <= childStart.Value;
                    if (ancestor != process) Native.CloseHandle(ancestor);
                    ancestor = parent;
                    if (!validParent) return false;
                }
                return false;
            }
            finally
            {
                if (ancestor != process) Native.CloseHandle(ancestor);
            }
        }

        private void Tick(object ignored)
        {
            if (!Monitor.TryEnter(gate)) return;
            try
            {
                if (closing) return;
                bool measure = ticks++ % MeasurementTicks == 0;
                foreach (Worker worker in workers)
                {
                    if (measure || !suspendAvailable || !worker.CanSuspend) worker.Resume();
                    else
                    {
                        double workerGpuDuty = worker.UsesGpu && gpu.HasValue ? duty : 1;
                        worker.UpdateDuty(Math.Min(cpuDuty, workerGpuDuty));
                    }
                }
                if (measure) Measure();
            }
            catch (EntryPointNotFoundException)
            {
                suspendAvailable = false;
                foreach (Worker worker in workers) worker.Resume();
            }
            finally
            {
                Monitor.Exit(gate);
            }
        }

        private void Measure()
        {
            if (Native.GetSystemTimes(out Native.FileTime idle, out Native.FileTime kernel, out Native.FileTime user))
            {
                ulong total = kernel.Value + user.Value;
                if (lastTotal != 0 && total > lastTotal)
                {
                    double elapsed = total - lastTotal;
                    double idleTime = idle.Value >= lastIdle ? idle.Value - lastIdle : 0;
                    cpu = ClampPercent(100 * (1 - idleTime / elapsed));
                    long managed = 0;
                    foreach (Worker worker in workers) managed += worker.ConsumedCpu();
                    double background = Math.Max(0, cpu.Value - 100 * managed / elapsed);
                    int available = Math.Max(1, (int)Math.Floor(TargetPercent - background));
                    if (background > TargetPercent) cpuDuty = Math.Max(0.55, cpuDuty - 0.12);
                    else if (background < TargetPercent - 5) cpuDuty = Math.Min(1, cpuDuty + 0.08);
                    if (cpu.Value >= TargetPercent)
                        budget = Math.Max(1, Math.Min(available, budget - 10));
                    else
                        budget += Math.Max(-15, Math.Min(5, available - budget));
                    DistributeCpuBudget();
                }
                lastTotal = total;
                lastIdle = idle.Value;
            }

            gpu = ReadGpu();
            if (gpu.HasValue && workers.Exists(worker => worker.UsesGpu))
            {
                if (gpu.Value >= TargetPercent) duty = Math.Max(0.55, duty - 0.10);
                if (gpu.Value < TargetPercent - 5) duty = Math.Min(1, duty + 0.03);
            }
            else duty = TargetPercent / 100.0;
        }

        private static double ClampPercent(double value) => Math.Max(0, Math.Min(100, value));

        private double? ReadGpu()
        {
            try
            {
                if (!nvmlProbed)
                {
                    nvmlProbed = true;
                    nvmlInitialized = Native.NvmlInit() == 0;
                    if (nvmlInitialized && Native.NvmlGetDevice(0, out IntPtr device) == 0)
                        nvmlDevice = device;
                }
                if (nvmlDevice != IntPtr.Zero && Native.NvmlUtilization(nvmlDevice, out Native.Utilization stats) == 0)
                    return ClampPercent(stats.Gpu);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return null;
        }

        private void DistributeCpuBudget()
        {
            if (workers.Count == 0) return;
            int rate = Math.Max(1, budget * 100 / workers.Count);
            foreach (Worker worker in workers) worker.SetRate(rate);
        }

        private void Release(Worker worker)
        {
            lock (gate)
            {
                if (!workers.Remove(worker)) return;
                worker.Close();
                DistributeCpuBudget();
            }
        }

        private void OnShutdown(object sender, EventArgs args)
        {
            timer.Dispose();
            lock (gate)
            {
                if (closing) return;
                closing = true;
                foreach (Worker worker in workers) worker.Close();
                workers.Clear();
                if (nvmlInitialized) Native.NvmlShutdown();
            }
        }

        private sealed class EmptyLease : IDisposable
        {
            public static EmptyLease Instance { get; } = new EmptyLease();
            public void Dispose() { }
        }

        private sealed class Worker : IDisposable
        {
            private readonly ComputeGovernor governor;
            private readonly List<IntPtr> paused = new List<IntPtr>();
            private readonly IntPtr process;
            private readonly UIntPtr originalAffinity;
            private readonly int coreCount;
            private long lastCpuTime;
            private double pauseCredit;
            private bool affinityChanged;
            public IntPtr Job { get; }
            public bool UsesGpu { get; }
            public bool CanSuspend { get; }
            public bool HasProcessHandle => process != IntPtr.Zero;
            public bool JobRateActive { get; private set; }
            public bool AffinityActive => affinityChanged;
            private int lastRate = -1;

            public Worker(ComputeGovernor governor, IntPtr job, IntPtr processHandle, bool usesGpu, bool killOnClose)
            {
                this.governor = governor;
                Job = job;
                UsesGpu = usesGpu;
                CanSuspend = job != IntPtr.Zero && killOnClose;
                IntPtr owner = Native.GetCurrentProcess();
                if (Native.DuplicateHandle(owner, processHandle, owner, out IntPtr duplicate, 0, false, 2))
                {
                    process = duplicate;
                    if (Native.GetProcessAffinityMask(process, out originalAffinity, out UIntPtr systemMask))
                    {
                        ulong mask = systemMask.ToUInt64();
                        while (mask != 0)
                        {
                            mask &= mask - 1;
                            coreCount++;
                        }
                    }
                }
                lastCpuTime = ReadCpuTime();
            }

            public void Dispose() => governor.Release(this);

            private long ReadCpuTime()
            {
                if (Job != IntPtr.Zero && Native.QueryAccounting(Job, 1, out Native.JobAccounting info,
                    (uint)Marshal.SizeOf<Native.JobAccounting>(), out _))
                    return info.UserTime + info.KernelTime;
                if (process != IntPtr.Zero && Native.GetProcessTimes(process, out _, out _,
                    out Native.FileTime kernel, out Native.FileTime user))
                    return (long)(kernel.Value + user.Value);
                return lastCpuTime;
            }

            public long ConsumedCpu()
            {
                long now = ReadCpuTime();
                long consumed = Math.Max(0, now - lastCpuTime);
                lastCpuTime = now;
                return consumed;
            }

            public void SetRate(int rate)
            {
                if (rate == lastRate) return;
                var rateControl = new Native.CpuRateControl { Flags = 5, Rate = (uint)rate };
                if (Job != IntPtr.Zero && Native.SetRate(Job, 15, ref rateControl, (uint)Marshal.SizeOf<Native.CpuRateControl>()))
                {
                    RestoreAffinity();
                    JobRateActive = true;
                    lastRate = rate;
                    return;
                }
                if (LimitAffinity(rate)) lastRate = rate;
            }

            private bool LimitAffinity(int rate)
            {
                if (coreCount == 0) return false;
                int allowed = Math.Max(1, coreCount * rate / 10000);
                ulong available = originalAffinity.ToUInt64();
                ulong limit = 0;
                while (allowed-- > 0 && available != 0)
                {
                    ulong next = available & (available - 1);
                    limit |= available ^ next;
                    available = next;
                }
                if (limit == 0 || !Native.SetProcessAffinityMask(process, new UIntPtr(limit))) return false;
                affinityChanged = limit != originalAffinity.ToUInt64();
                return true;
            }

            public void UpdateDuty(double dutyCycle)
            {
                pauseCredit += 1 - dutyCycle;
                if (paused.Count > 0)
                {
                    Resume();
                    return;
                }
                if (dutyCycle >= 1 || pauseCredit < 1) return;
                pauseCredit -= 1;
                SuspendMembers();
            }

            private void SuspendMembers()
            {
                int capacity = 8;
                while (capacity <= 4096)
                {
                    uint bytes = (uint)(8 + capacity * IntPtr.Size);
                    IntPtr list = Marshal.AllocHGlobal((int)bytes);
                    try
                    {
                        if (!Native.QueryMembers(Job, 3, list, bytes, out _))
                        {
                            if (Marshal.GetLastWin32Error() != 234) return;
                            capacity *= 2;
                            continue;
                        }
                        int count = Math.Min(capacity, Marshal.ReadInt32(list, 4));
                        for (int i = 0; i < count; i++)
                        {
                            uint pid = (uint)Marshal.ReadIntPtr(list, 8 + i * IntPtr.Size).ToInt64();
                            IntPtr handle = Native.OpenProcess(Native.QueryLimited | Native.SuspendResume, false, pid);
                            if (handle == IntPtr.Zero) continue;
                            bool keep = false;
                            try
                            {
                                keep = Native.IsProcessInJob(handle, Job, out bool member) && member
                                    && Native.NtSuspendProcess(handle) == 0;
                                if (keep) paused.Add(handle);
                            }
                            finally
                            {
                                if (!keep) Native.CloseHandle(handle);
                            }
                        }
                        return;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(list);
                    }
                }
            }

            public void Resume()
            {
                foreach (IntPtr handle in paused)
                {
                    Native.NtResumeProcess(handle);
                    Native.CloseHandle(handle);
                }
                paused.Clear();
            }

            private void RestoreAffinity()
            {
                if (!affinityChanged) return;
                Native.SetProcessAffinityMask(process, originalAffinity);
                affinityChanged = false;
            }

            public void Close()
            {
                Resume();
                RestoreAffinity();
                if (process != IntPtr.Zero) Native.CloseHandle(process);
                if (Job != IntPtr.Zero)
                {
                    var unlimited = new Native.CpuRateControl();
                    Native.SetRate(Job, 15, ref unlimited, (uint)Marshal.SizeOf<Native.CpuRateControl>());
                    Native.CloseHandle(Job);
                }
            }
        }

        private static class Native
        {
            internal const uint QueryLimited = 0x1000;
            internal const uint SuspendResume = 0x0800;

            [StructLayout(LayoutKind.Sequential)]
            internal struct FileTime
            {
                internal uint Low, High;
                internal ulong Value => ((ulong)High << 32) | Low;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct ProcessBasicInfo
            {
                internal IntPtr ExitStatus, Peb, Affinity, BasePriority, ProcessId, ParentProcessId;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct JobAccounting
            {
                internal long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
                internal uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct CpuRateControl
            {
                internal uint Flags, Rate;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct JobBasicLimits
            {
                internal long ProcessTime, JobTime;
                internal uint Flags;
                internal UIntPtr MinWorkingSet, MaxWorkingSet;
                internal uint ActiveProcesses;
                internal UIntPtr Affinity;
                internal uint Priority, Schedule;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct JobExtendedLimits
            {
                internal JobBasicLimits Basic;
                internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
                internal UIntPtr MaxProcessMemory, MaxJobMemory, PeakProcessMemory, PeakJobMemory;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct Utilization
            {
                internal uint Gpu, Memory;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool GetProcessTimes(IntPtr process, out FileTime creation, out FileTime exit,
                out FileTime kernel, out FileTime user);
            [DllImport("kernel32.dll")]
            internal static extern uint GetCurrentProcessId();
            [DllImport("kernel32.dll")]
            internal static extern IntPtr GetCurrentProcess();
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool DuplicateHandle(IntPtr source, IntPtr handle, IntPtr target,
                out IntPtr duplicate, uint access, bool inherit, uint options);
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool GetProcessAffinityMask(IntPtr process, out UIntPtr allowed, out UIntPtr available);
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool SetProcessAffinityMask(IntPtr process, UIntPtr mask);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            internal static extern IntPtr CreateJobObject(IntPtr security, string name);
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
            [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
            internal static extern bool SetRate(IntPtr job, int type, ref CpuRateControl info, uint length);
            [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
            internal static extern bool SetExtendedLimits(IntPtr job, int type, ref JobExtendedLimits info, uint length);
            [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
            internal static extern bool QueryAccounting(IntPtr job, int type, out JobAccounting info, uint length, out uint returned);
            [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
            internal static extern bool QueryMembers(IntPtr job, int type, IntPtr info, uint length, out uint returned);
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool CloseHandle(IntPtr handle);
            [DllImport("ntdll.dll")]
            internal static extern int NtQueryInformationProcess(IntPtr process, int type, out ProcessBasicInfo info,
                int length, out int returned);
            [DllImport("ntdll.dll")]
            internal static extern int NtSuspendProcess(IntPtr process);
            [DllImport("ntdll.dll")]
            internal static extern int NtResumeProcess(IntPtr process);
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlInit_v2")]
            internal static extern int NvmlInit();
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlShutdown")]
            internal static extern int NvmlShutdown();
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
            internal static extern int NvmlGetDevice(uint index, out IntPtr device);
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetUtilizationRates")]
            internal static extern int NvmlUtilization(IntPtr device, out Utilization stats);
        }
    }
}
