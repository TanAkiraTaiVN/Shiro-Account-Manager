#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Shiro.Services
{
    /// <summary>
    /// Memory Optimizer for Multi-Roblox Farming.
    /// Roblox clients easily accumulate 1.5GB - 2.5GB of RAM each.
    /// By calling EmptyWorkingSet via psapi.dll on background/idle clients,
    /// physical memory consumption drops to 150MB - 300MB per client.
    /// This allows running 3x - 5x more Roblox instances on the same PC.
    /// </summary>
    public static partial class MemoryOptimizer
    {
        private static Timer? _autoTrimTimer;
        private static readonly System.Threading.Lock _gate = new();
        private static volatile bool _autoTrimEnabled = false;
        private static int _periodicCheckRunning;
        private static int _trimIntervalMinutes = 3;
        private static bool _dynamicThresholdEnabled = true;
        private static long _maxMemoryThresholdBytes = 350L * 1024 * 1024; // 350 MB threshold for background clients
        public const long ForegroundMaxMemoryThresholdBytes = 1200L * 1024 * 1024; // 1.2 GB threshold for active foreground client
        private static DateTime _lastFullTrim = DateTime.MinValue;
        private static long _totalBytesSaved = 0;
        private static int _lastForegroundRobloxPid = 0;

        public static bool AutoTrimEnabled => _autoTrimEnabled;
        public static long TotalBytesSaved => _totalBytesSaved;

        /// <summary>
        /// Immediately restores Normal CPU priority and disables EcoQoS on the newly focused Roblox client,
        /// while demoting the previously focused Roblox client to BelowNormal + EcoQoS in real time on Alt+Tab.
        /// </summary>
        public static bool IsAutoLowerPriorityActive()
        {
            if (!OperatingSystem.IsWindows()) return false;
            return AppServices.GeneralSettings?.Get<bool>(AppSettingsKeys.General.AutoLowerProcessPriority, false) ?? false;
        }

        public static void EvaluateWithPids(uint foregroundPid, List<int> runningPids)
        {
            if (!OperatingSystem.IsWindows() || !IsAutoLowerPriorityActive()) return;

            try
            {
                if (runningPids == null || runningPids.Count == 0)
                {
                    Interlocked.Exchange(ref _lastForegroundRobloxPid, 0);
                    return;
                }

                // Never downgrade CPU priority, EcoQoS, or working set when only 1 Roblox client is running.
                if (!ShouldApplyBackgroundFocusThrottle(runningPids.Count))
                {
                    int soloPid = runningPids[0];
                    int prevSolo = Interlocked.Exchange(ref _lastForegroundRobloxPid, soloPid);
                    if (prevSolo != soloPid || foregroundPid == (uint)soloPid)
                    {
                        ApplyProcessFocusProfile(soloPid, isForeground: true);
                    }
                    return;
                }

                int newRobloxPid = 0;
                if (foregroundPid > 0)
                {
                    for (int i = 0; i < runningPids.Count; i++)
                    {
                        if (runningPids[i] == (int)foregroundPid)
                        {
                            newRobloxPid = (int)foregroundPid;
                            break;
                        }
                    }
                }

                int prevRobloxPid = Interlocked.Exchange(ref _lastForegroundRobloxPid, newRobloxPid);
                if (prevRobloxPid == newRobloxPid)
                    return;

                if (newRobloxPid > 0)
                {
                    ApplyProcessFocusProfile(newRobloxPid, isForeground: true);
                }

                if (prevRobloxPid > 0 && prevRobloxPid != newRobloxPid)
                {
                    ApplyProcessFocusProfile(prevRobloxPid, isForeground: false);
                }
            }
            catch (Exception ex)
            {
                AppServices.Logger?.Debug($"[MemoryOptimizer.EvaluateWithPids] {ex.Message}");
            }
        }

        internal static void ApplyProcessFocusProfile(int pid, bool isForeground)
        {
            IntPtr hProcess = Win32NativeHelper.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION | PROCESS_SET_QUOTA, false, pid);
            if (hProcess == IntPtr.Zero) return;
            try
            {
                var throttler = RobloxBackgroundThrottlerService.Instance;
                uint targetPrio = ComputeTargetPriorityClass(isForeground, throttler.IsEnabled, throttler.TargetBackgroundFps);
                Win32NativeHelper.SetPriorityClass(hProcess, targetPrio);

                if (isForeground)
                {
                    DisableEcoQoS(hProcess);
                    SetProcessMemoryPriorityNative(hProcess, isForeground: true);
                }
                else
                {
                    EnableEcoQoS(hProcess);
                    SetProcessMemoryPriorityNative(hProcess, isForeground: false);
                    SoftRelaxWorkingSetNative(hProcess);
                }
            }
            finally
            {
                Win32NativeHelper.CloseHandle(hProcess);
            }
        }

        internal static bool ShouldTriggerPeriodicTrim(
            long workingSetBytes, ProcessPriorityClass currentPriority, bool isForeground,
            bool lowerPriorityEnabled, long backgroundThresholdBytes = 350L * 1024 * 1024, bool aggressiveTrimEnabled = true)
        {
            if (isForeground)
            {
                // Foreground client intentionally runs at Normal priority; only trim if its RAM is extreme
                return aggressiveTrimEnabled && workingSetBytes > ForegroundMaxMemoryThresholdBytes;
            }

            return (aggressiveTrimEnabled && workingSetBytes > backgroundThresholdBytes) ||
                   (lowerPriorityEnabled && currentPriority != ProcessPriorityClass.BelowNormal);
        }

        public static void ConfigureAutoTrim(bool enabled, int intervalMinutes = 3, bool dynamicThreshold = true)
        {
            lock (_gate)
            {
                _autoTrimEnabled = enabled;
                _trimIntervalMinutes = Math.Clamp(intervalMinutes, 1, 60);
                _dynamicThresholdEnabled = dynamicThreshold;

                if (_autoTrimEnabled)
                {
                    // Run continuous smart anti-lag check every 30 seconds, starting in 5 seconds
                    var checkInterval = TimeSpan.FromSeconds(30);
                    if (_autoTrimTimer == null)
                        _autoTrimTimer = new Timer(OnPeriodicCheck, null, TimeSpan.FromSeconds(5), checkInterval);
                    else
                        _autoTrimTimer.Change(TimeSpan.FromSeconds(5), checkInterval);
                }
                else
                {
                    _autoTrimTimer?.Dispose();
                    _autoTrimTimer = null;
                }
            }
        }

        private static void OnPeriodicCheck(object? state)
        {
            if (!_autoTrimEnabled || Interlocked.CompareExchange(ref _periodicCheckRunning, 1, 0) != 0)
                return;
            try
            {
                if (!RobloxProcessService.IsAnyRobloxRunning())
                    return;

                bool lowerPriority = IsAutoLowerPriorityActive();
                bool aggressiveTrim = IsAggressiveWorkingSetTrimEnabled();
                
                // If enough time has passed for full interval trim, or if any client exceeds 350MB, optimize!
                bool fullIntervalDue = (DateTime.UtcNow - _lastFullTrim).TotalMinutes >= _trimIntervalMinutes;
                bool needsThresholdTrim = false;
                var pids = RobloxProcessService.GetRunningRobloxPids();
                bool throttlerEnabled = RobloxBackgroundThrottlerService.Instance.IsEnabled;
                bool effectiveLowerPriority = !(pids.Count == 1 && throttlerEnabled)
                    && lowerPriority
                    && ShouldApplyBackgroundFocusThrottle(pids.Count);

                if (!fullIntervalDue && _dynamicThresholdEnabled)
                {
                    if (pids.Count > 0)
                    {
                        uint fgPid = TryGetForegroundWindowPid(Win32NativeHelper.GetForegroundWindow, hwnd =>
                        {
                            Win32NativeHelper.GetWindowThreadProcessId(hwnd, out uint procId);
                            return procId;
                        });

                        foreach (int pid in pids)
                        {
                            IntPtr hProcess = Win32NativeHelper.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                            if (hProcess == IntPtr.Zero) continue;
                            try
                            {
                                long ws = GetWorkingSetBytesNative(hProcess);
                                ProcessPriorityClass prio = GetProcessPriorityClassNative(hProcess);
                                bool isFg = fgPid > 0 && pid == (int)fgPid;
                                if (ShouldTriggerPeriodicTrim(ws, prio, isFg, effectiveLowerPriority, _maxMemoryThresholdBytes, aggressiveTrim))
                                {
                                    needsThresholdTrim = true;
                                    break;
                                }
                            }
                            finally
                            {
                                Win32NativeHelper.CloseHandle(hProcess);
                            }
                        }
                    }
                }

                if (fullIntervalDue || needsThresholdTrim)
                {
                    _lastFullTrim = DateTime.UtcNow;
                    OptimizeRobloxClients(effectiveLowerPriority);
                }
            }
            catch (Exception ex)
            {
                AppServices.Logger?.Debug($"[MemoryOptimizer.Check] {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _periodicCheckRunning, 0);
            }
        }

        internal static uint ResolveTrimTargetPriorityClass(bool isForeground)
        {
            var throttler = RobloxBackgroundThrottlerService.Instance;
            return ComputeTargetPriorityClass(isForeground, throttler.IsEnabled, throttler.TargetBackgroundFps);
        }

        /// <summary>
        /// Trims memory on all running Roblox processes right now.
        /// </summary>
        /// <param name="lowerPriority">Whether to lower process priority to BelowNormal to prevent system lag.</param>
        /// <returns>Bytes saved and count of clients trimmed.</returns>
        public static (long bytesSaved, int clientsCount) TrimRobloxClients(bool lowerPriority = true)
        {
            var res = OptimizeRobloxClients(lowerPriority, forceWorkingSetTrim: true);
            return (res.bytesSaved, res.clientsCount);
        }

        /// <summary>
        /// Comprehensive anti-lag optimization: trims RAM and sets BelowNormal CPU priority.
        /// </summary>
        public static (long bytesSaved, int clientsCount, int priorityChanged) OptimizeRobloxClients(bool lowerPriority = true, bool forceWorkingSetTrim = false)
        {
            if (!RobloxProcessService.IsAnyRobloxRunning())
                return (0, 0, 0);

            var pids = RobloxProcessService.GetRunningRobloxPids();
            if (pids.Count == 0)
                return (0, 0, 0);

            long beforeTotal = 0;
            long afterTotal = 0;
            int count = 0;
            int prioCount = 0;

            uint fgPid = TryGetForegroundWindowPid(Win32NativeHelper.GetForegroundWindow, hwnd =>
            {
                Win32NativeHelper.GetWindowThreadProcessId(hwnd, out uint procId);
                return procId;
            });

            bool allowEmptyWorkingSet = forceWorkingSetTrim || IsAggressiveWorkingSetTrimEnabled();
            bool throttlerEnabled = RobloxBackgroundThrottlerService.Instance.IsEnabled;
            bool isSoloRestore = ShouldRestoreFullPerformanceOnSolo(pids.Count, throttlerEnabled);
            bool effectiveLowerPriority = lowerPriority
                && IsAutoLowerPriorityActive()
                && ShouldApplyBackgroundFocusThrottle(pids.Count);
            foreach (int pid in pids)
            {
                IntPtr hProcess = Win32NativeHelper.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA | PROCESS_SET_INFORMATION, false, pid);
                if (hProcess == IntPtr.Zero)
                {
                    AppServices.Logger?.Debug($"[MemoryOptimizer.TrimClient] OpenProcess failed for PID {pid} (err={Marshal.GetLastWin32Error()}).");
                    continue;
                }

                try
                {
                    bool isForeground = fgPid > 0 && pid == (int)fgPid;
                    bool treatAsForegroundForCpu = isForeground || isSoloRestore;

                    if (effectiveLowerPriority || isSoloRestore)
                    {
                        uint targetRawPrio = ResolveTrimTargetPriorityClass(treatAsForegroundForCpu);
                        uint currentRawPrio = Win32NativeHelper.GetPriorityClass(hProcess);
                        if (currentRawPrio != 0 && currentRawPrio != targetRawPrio)
                        {
                            if (Win32NativeHelper.SetPriorityClass(hProcess, targetRawPrio))
                                prioCount++;
                        }
                    }

                    long before = GetWorkingSetBytesNative(hProcess);

                    // Avoid forcing the working set to disk with EmptyWorkingSet unless specifically opted into,
                    // preventing page-fault micro-stutters and unnecessary paging overhead.
                    if (ShouldEmptyWorkingSet(before, isForeground, allowEmptyWorkingSet, forceWorkingSetTrim, _maxMemoryThresholdBytes))
                    {
                        if (effectiveLowerPriority && !treatAsForegroundForCpu)
                            SetProcessMemoryPriorityNative(hProcess, isForeground: false);

                        if (Win32NativeHelper.EmptyWorkingSet(hProcess))
                            count++;
                        else
                            AppServices.Logger?.Debug($"[MemoryOptimizer.TrimClient] EmptyWorkingSet failed for PID {pid} (err={Marshal.GetLastWin32Error()}).");
                    }
                    else if (!allowEmptyWorkingSet && !treatAsForegroundForCpu)
                    {
                        if (effectiveLowerPriority)
                            SetProcessMemoryPriorityNative(hProcess, isForeground: false);
                        if (SoftRelaxWorkingSetNative(hProcess)) count++;
                    }

                    if (isSoloRestore)
                    {
                        SetProcessMemoryPriorityNative(hProcess, isForeground: true);
                        DisableEcoQoS(hProcess);
                    }
                    else if (effectiveLowerPriority)
                    {
                        if (isForeground)
                        {
                            SetProcessMemoryPriorityNative(hProcess, isForeground: true);
                            DisableEcoQoS(hProcess);
                        }
                        else
                        {
                            EnableEcoQoS(hProcess);
                        }
                    }

                    long after = GetWorkingSetBytesNative(hProcess);
                    if (before > 0 && after > 0)
                    {
                        beforeTotal += before;
                        afterTotal += after;
                    }
                }
                catch (Exception ex)
                {
                    AppServices.Logger?.Debug($"[MemoryOptimizer.TrimClient] {pid}: {ex.Message}");
                }
                finally
                {
                    Win32NativeHelper.CloseHandle(hProcess);
                }
            }

            long saved = Math.Max(0, beforeTotal - afterTotal);
            Interlocked.Add(ref _totalBytesSaved, saved);

            if (count > 0 || prioCount > 0)
            {
                double savedMb = saved / (1024.0 * 1024.0);
                AppServices.Logger?.Info($"[MemoryOptimizer] Anti-Lag optimization: Freed ~{savedMb:F1} MB across {count} client(s), set BelowNormal priority on {prioCount} client(s).");
            }

            if (count > 0 || prioCount > 0)
            {
                SafeExecuteHelper.Try(() => AppServices.HostUiBridge?.NotifyLiveProcessStatusChanged(), "MemoryOptimizer.NotifyLiveProcessStatusChanged");
            }

            return (saved, count, prioCount);
        }

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint PROCESS_SET_QUOTA = 0x0100;
        private const uint PROCESS_SET_INFORMATION = 0x0200;

        private static unsafe long GetWorkingSetBytesNative(IntPtr hProcess)
        {
            Win32NativeHelper.PROCESS_MEMORY_COUNTERS counters = default;
            counters.cb = (uint)sizeof(Win32NativeHelper.PROCESS_MEMORY_COUNTERS);
            if (Win32NativeHelper.K32GetProcessMemoryInfo(hProcess, out counters, counters.cb))
                return (long)counters.WorkingSetSize;
            return 0;
        }

        private static ProcessPriorityClass GetProcessPriorityClassNative(IntPtr hProcess)
        {
            uint raw = Win32NativeHelper.GetPriorityClass(hProcess);
            return raw switch
            {
                RobloxProcessOptimizer.IDLE_PRIORITY_CLASS => ProcessPriorityClass.Idle,
                RobloxProcessOptimizer.BELOW_NORMAL_PRIORITY_CLASS => ProcessPriorityClass.BelowNormal,
                RobloxProcessOptimizer.NORMAL_PRIORITY_CLASS => ProcessPriorityClass.Normal,
                RobloxProcessOptimizer.ABOVE_NORMAL_PRIORITY_CLASS => ProcessPriorityClass.AboveNormal,
                RobloxProcessOptimizer.HIGH_PRIORITY_CLASS => ProcessPriorityClass.High,
                _ => ProcessPriorityClass.Normal
            };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
        private const int ProcessPowerThrottling = 4;

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref PROCESS_POWER_THROTTLING_STATE processInformation, uint processInformationSize);

        internal static bool EnableEcoQoS(IntPtr hProcess)
        {
            try
            {
                var state = new PROCESS_POWER_THROTTLING_STATE
                {
                    Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED
                };
                return SetProcessInformation(hProcess, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
            {
                return false;
            }
        }

        internal static bool DisableEcoQoS(IntPtr hProcess)
        {
            try
            {
                var state = new PROCESS_POWER_THROTTLING_STATE
                {
                    Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask = 0
                };
                return SetProcessInformation(hProcess, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
            {
                return false;
            }
        }
    }
}
