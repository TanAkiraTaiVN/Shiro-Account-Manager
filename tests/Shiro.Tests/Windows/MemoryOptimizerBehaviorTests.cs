#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shiro.Services;
using Shiro.ViewModels;
using Xunit;

namespace Shiro.Tests
{
    [Collection("SerialGlobalState")]
    public class MemoryOptimizerBehaviorTests
    {
        [Fact]
        public void ShouldTriggerPeriodicTrim_CoversAllLogicBranches()
        {
            long maxFg = MemoryOptimizer.ForegroundMaxMemoryThresholdBytes;
            long bgLimit = 350L * 1024 * 1024;

            // 1. Foreground > threshold => true
            Assert.True(MemoryOptimizer.ShouldTriggerPeriodicTrim(maxFg + 1024, ProcessPriorityClass.Normal, isForeground: true, lowerPriorityEnabled: true, bgLimit));

            // 2. Foreground <= threshold => false
            Assert.False(MemoryOptimizer.ShouldTriggerPeriodicTrim(maxFg - 1024, ProcessPriorityClass.Normal, isForeground: true, lowerPriorityEnabled: true, bgLimit));

            // 3. Background > backgroundThreshold => true
            Assert.True(MemoryOptimizer.ShouldTriggerPeriodicTrim(bgLimit + 1024, ProcessPriorityClass.BelowNormal, isForeground: false, lowerPriorityEnabled: false, bgLimit));

            // 4. Background <= threshold, lowerPriorityEnabled = true, priority not BelowNormal => true
            Assert.True(MemoryOptimizer.ShouldTriggerPeriodicTrim(bgLimit - 1024, ProcessPriorityClass.Normal, isForeground: false, lowerPriorityEnabled: true, bgLimit));

            // 5. Background <= threshold, lowerPriorityEnabled = true, priority is BelowNormal => false
            Assert.False(MemoryOptimizer.ShouldTriggerPeriodicTrim(bgLimit - 1024, ProcessPriorityClass.BelowNormal, isForeground: false, lowerPriorityEnabled: true, bgLimit));

            // 6. Background <= threshold, lowerPriorityEnabled = false => false
            Assert.False(MemoryOptimizer.ShouldTriggerPeriodicTrim(bgLimit - 1024, ProcessPriorityClass.Normal, isForeground: false, lowerPriorityEnabled: false, bgLimit));
        }

        [Fact]
        public void ShouldTriggerPeriodicTrim_SkipsMemoryThresholdSpin_WhenAggressiveTrimDisabled()
        {
            long maxFg = MemoryOptimizer.ForegroundMaxMemoryThresholdBytes;
            long bgLimit = 350L * 1024 * 1024;

            // When aggressiveTrimEnabled == false, background client > 350MB already at BelowNormal must NOT spin every 30s:
            Assert.False(MemoryOptimizer.ShouldTriggerPeriodicTrim(
                bgLimit + (100L * 1024 * 1024),
                ProcessPriorityClass.BelowNormal,
                isForeground: false,
                lowerPriorityEnabled: true,
                bgLimit,
                aggressiveTrimEnabled: false));

            // Priority drift (Normal instead of BelowNormal) still triggers immediate optimization even when aggressiveTrimEnabled == false:
            Assert.True(MemoryOptimizer.ShouldTriggerPeriodicTrim(
                bgLimit + (100L * 1024 * 1024),
                ProcessPriorityClass.Normal,
                isForeground: false,
                lowerPriorityEnabled: true,
                bgLimit,
                aggressiveTrimEnabled: false));

            // Foreground extreme RAM also skips 30s EmptyWorkingSet spin when aggressiveTrimEnabled == false:
            Assert.False(MemoryOptimizer.ShouldTriggerPeriodicTrim(
                maxFg + 1024,
                ProcessPriorityClass.Normal,
                isForeground: true,
                lowerPriorityEnabled: true,
                bgLimit,
                aggressiveTrimEnabled: false));
        }

        [Fact]
        public void IsAggressiveWorkingSetTrimEnabled_ReadsAggressiveRamTrimming_WithLegacyFallback()
        {
            var mock = Substitute.For<ISettingsService>();
            using (AppServices.Override<ISettingsService>(mock))
            {
                mock.Exists(AppSettingsKeys.General.AggressiveRamTrimming).Returns(true);
                mock.Get<bool>(AppSettingsKeys.General.AggressiveRamTrimming, false).Returns(true);
                Assert.True(MemoryOptimizer.IsAggressiveWorkingSetTrimEnabled());

                mock.Get<bool>(AppSettingsKeys.General.AggressiveRamTrimming, false).Returns(false);
                Assert.False(MemoryOptimizer.IsAggressiveWorkingSetTrimEnabled());

                mock.Exists(AppSettingsKeys.General.AggressiveRamTrimming).Returns(false);
                mock.Exists("AllowEmptyWorkingSetTrimming").Returns(true);
                mock.Get<bool>("AllowEmptyWorkingSetTrimming", false).Returns(true);
                Assert.True(MemoryOptimizer.IsAggressiveWorkingSetTrimEnabled());

                mock.Exists("AllowEmptyWorkingSetTrimming").Returns(false);
                Assert.False(MemoryOptimizer.IsAggressiveWorkingSetTrimEnabled());
            }
        }

        [Fact]
        public void ConfigureAutoTrim_StartsAndStopsTimer()
        {
            // Start auto trim
            MemoryOptimizer.ConfigureAutoTrim(enabled: true, intervalMinutes: 2, dynamicThreshold: true);

            // Reconfigure while running
            MemoryOptimizer.ConfigureAutoTrim(enabled: true, intervalMinutes: 5, dynamicThreshold: false);

            // Disable auto trim
            MemoryOptimizer.ConfigureAutoTrim(enabled: false);

            long total = MemoryOptimizer.TotalBytesSaved;
            Assert.InRange(total, 0, long.MaxValue);
            Assert.Equal(0, total);
        }

        [Fact]
        public void OptimizeRobloxClients_NoClients_And_WithTargetProcess_CoversExecution()
        {
            var prevPidsOverride = RobloxProcessService.TestGetRunningRobloxPidsOverride;
            bool prevThrottlerEnabled = RobloxBackgroundThrottlerService.Instance.IsEnabled;
            int prevThrottlerFps = RobloxBackgroundThrottlerService.Instance.TargetBackgroundFps;
            using var selfProc = Process.GetCurrentProcess();
            var origPrio = selfProc.PriorityClass;
            var mockSettings = Substitute.For<ISettingsService>();
            mockSettings.Exists(AppSettingsKeys.General.AggressiveRamTrimming).Returns(true);
            mockSettings.Get<bool>(AppSettingsKeys.General.AggressiveRamTrimming, false).Returns(false);
            using var settingsScope = AppServices.Override<ISettingsService>(mockSettings);
            try
            {
                RobloxBackgroundThrottlerService.Instance.IsEnabled = false;
                if (OperatingSystem.IsWindows())
                {
                    selfProc.PriorityClass = ProcessPriorityClass.Normal;
                    MemoryOptimizer.DisableEcoQoS(selfProc.Handle);
                    MemoryOptimizer.SetProcessMemoryPriorityNative(selfProc.Handle, isForeground: true);
                }

                // 1. When no Roblox processes are running => returns (0, 0, 0)
                RobloxProcessService.TestGetRunningRobloxPidsOverride = () => Array.Empty<int>();
                var (saved0, count0, prio0) = MemoryOptimizer.OptimizeRobloxClients(lowerPriority: true);
                Assert.Equal(0, saved0);
                Assert.Equal(0, count0);
                Assert.Equal(0, prio0);

                var (trimSaved0, trimCount0) = MemoryOptimizer.TrimRobloxClients(lowerPriority: true);
                Assert.Equal(0, trimSaved0);
                Assert.Equal(0, trimCount0);

                // 2. When solo process is running => skips soft trim / throttling (restores full performance)
                RobloxProcessService.TestGetRunningRobloxPidsOverride = () => new[] { Environment.ProcessId };
                var (soloSaved, soloCount, soloPrio) = MemoryOptimizer.OptimizeRobloxClients(lowerPriority: true);
                Assert.InRange(soloSaved, 0, long.MaxValue);
                Assert.Equal(0, soloCount);
                Assert.Equal(0, soloPrio);

                // 3. When multiple processes are running => exercises SoftRelaxWorkingSetNative on background client
                RobloxProcessService.TestGetRunningRobloxPidsOverride = () => new[] { Environment.ProcessId, 999999 };
                var (saved1, count1, prio1) = MemoryOptimizer.OptimizeRobloxClients(lowerPriority: false);
                Assert.InRange(saved1, 0, long.MaxValue);
                Assert.Equal(1, count1);
                Assert.Equal(0, prio1);

                var (saved2, count2, prio2) = MemoryOptimizer.OptimizeRobloxClients(lowerPriority: true);
                Assert.InRange(saved2, 0, long.MaxValue);
                Assert.Equal(1, count2);
                Assert.InRange(prio2, 0, 1);
            }
            finally
            {
                RobloxProcessService.TestGetRunningRobloxPidsOverride = prevPidsOverride;
                RobloxBackgroundThrottlerService.Instance.IsEnabled = prevThrottlerEnabled;
                RobloxBackgroundThrottlerService.Instance.TargetBackgroundFps = prevThrottlerFps;
                if (OperatingSystem.IsWindows())
                {
                    selfProc.PriorityClass = origPrio;
                    MemoryOptimizer.DisableEcoQoS(selfProc.Handle);
                    MemoryOptimizer.SetProcessMemoryPriorityNative(selfProc.Handle, isForeground: true);
                }
                MemoryOptimizer.ResetStatsForTests();
            }
        }

        [Fact]
        public void ShouldEmptyWorkingSet_AllowsUnfocusedSoloAndForceTrim_WhileProtectingActiveForegroundBelowLimit()
        {
            long bgLimit = 350L * 1024 * 1024;
            long fgLimit = MemoryOptimizer.ForegroundMaxMemoryThresholdBytes;

            // 1. Disabled -> never EmptyWorkingSet
            Assert.False(MemoryOptimizer.ShouldEmptyWorkingSet(fgLimit + 1024, isForeground: false, allowEmptyWorkingSet: false, forceWorkingSetTrim: true));

            // 2. Force trim -> trims even foreground below limit
            Assert.True(MemoryOptimizer.ShouldEmptyWorkingSet(100L * 1024 * 1024, isForeground: true, allowEmptyWorkingSet: true, forceWorkingSetTrim: true));

            // 3. Unfocused client > 350 MB -> trims (even when solo)
            Assert.True(MemoryOptimizer.ShouldEmptyWorkingSet(bgLimit + 1024, isForeground: false, allowEmptyWorkingSet: true, forceWorkingSetTrim: false));

            // 4. Unfocused client <= 350 MB -> skips redundant trim
            Assert.False(MemoryOptimizer.ShouldEmptyWorkingSet(bgLimit, isForeground: false, allowEmptyWorkingSet: true, forceWorkingSetTrim: false));

            // 5. Active foreground client <= 1.2 GB -> protected from micro-stutter
            Assert.False(MemoryOptimizer.ShouldEmptyWorkingSet(fgLimit, isForeground: true, allowEmptyWorkingSet: true, forceWorkingSetTrim: false));

            // 6. Active foreground client > 1.2 GB -> trims extreme memory
            Assert.True(MemoryOptimizer.ShouldEmptyWorkingSet(fgLimit + 1024, isForeground: true, allowEmptyWorkingSet: true, forceWorkingSetTrim: false));

            // 7. Unknown/failed working set query (workingSetBytes <= 0) -> trims unfocused, protects foreground
            Assert.True(MemoryOptimizer.ShouldEmptyWorkingSet(0, isForeground: false, allowEmptyWorkingSet: true, forceWorkingSetTrim: false));
            Assert.True(MemoryOptimizer.ShouldEmptyWorkingSet(-1, isForeground: false, allowEmptyWorkingSet: true, forceWorkingSetTrim: false));
            Assert.False(MemoryOptimizer.ShouldEmptyWorkingSet(0, isForeground: true, allowEmptyWorkingSet: true, forceWorkingSetTrim: false));
        }

        [Fact]
        public void OptimizeRobloxClients_SoloProcess_WithForceTrim_TrimsWithoutDowngradingCpuAndNotifiesLiveStatus()
        {
            if (!OperatingSystem.IsWindows())
                return;

            var prevPidsOverride = RobloxProcessService.TestGetRunningRobloxPidsOverride;
            bool prevThrottlerEnabled = RobloxBackgroundThrottlerService.Instance.IsEnabled;
            int prevThrottlerFps = RobloxBackgroundThrottlerService.Instance.TargetBackgroundFps;
            using var selfProc = Process.GetCurrentProcess();
            var origPrio = selfProc.PriorityClass;
            var mockSettings = Substitute.For<ISettingsService>();
            mockSettings.Exists(AppSettingsKeys.General.AggressiveRamTrimming).Returns(true);
            mockSettings.Get<bool>(AppSettingsKeys.General.AggressiveRamTrimming, false).Returns(false);
            var mockBridge = Substitute.For<IHostUiBridgeService>();

            using var settingsScope = AppServices.Override<ISettingsService>(mockSettings);
            using var bridgeScope = AppServices.Override<IHostUiBridgeService>(mockBridge);
            try
            {
                RobloxBackgroundThrottlerService.Instance.IsEnabled = false;
                selfProc.PriorityClass = ProcessPriorityClass.Normal;
                MemoryOptimizer.DisableEcoQoS(selfProc.Handle);
                MemoryOptimizer.SetProcessMemoryPriorityNative(selfProc.Handle, isForeground: true);

                RobloxProcessService.TestGetRunningRobloxPidsOverride = () => new[] { Environment.ProcessId };
                var (_, count, prio) = MemoryOptimizer.OptimizeRobloxClients(lowerPriority: true, forceWorkingSetTrim: true);

                Assert.Equal(1, count);
                Assert.Equal(0, prio);
                mockBridge.Received(1).NotifyLiveProcessStatusChanged();
            }
            finally
            {
                RobloxProcessService.TestGetRunningRobloxPidsOverride = prevPidsOverride;
                RobloxBackgroundThrottlerService.Instance.IsEnabled = prevThrottlerEnabled;
                RobloxBackgroundThrottlerService.Instance.TargetBackgroundFps = prevThrottlerFps;
                selfProc.PriorityClass = origPrio;
                MemoryOptimizer.DisableEcoQoS(selfProc.Handle);
                MemoryOptimizer.SetProcessMemoryPriorityNative(selfProc.Handle, isForeground: true);
                MemoryOptimizer.ResetStatsForTests();
            }
        }

        [Fact]
        public async Task ToolsStatusViewModel_AntiLagBoosterCommand_ForceTrimsAndRefreshesLiveStatus()
        {
            if (!OperatingSystem.IsWindows())
                return;

            var prevPidsOverride = RobloxProcessService.TestGetRunningRobloxPidsOverride;
            bool prevThrottlerEnabled = RobloxBackgroundThrottlerService.Instance.IsEnabled;
            int prevThrottlerFps = RobloxBackgroundThrottlerService.Instance.TargetBackgroundFps;
            using var selfProc = Process.GetCurrentProcess();
            var origPrio = selfProc.PriorityClass;
            var mockSettings = Substitute.For<ISettingsService>();
            mockSettings.Exists(AppSettingsKeys.General.AggressiveRamTrimming).Returns(true);
            mockSettings.Get<bool>(AppSettingsKeys.General.AggressiveRamTrimming, false).Returns(false);
            var mockBridge = Substitute.For<IHostUiBridgeService>();

            using var settingsScope = AppServices.Override<ISettingsService>(mockSettings);
            using var bridgeScope = AppServices.Override<IHostUiBridgeService>(mockBridge);

            int telemetryRefreshes = 0;
            var telemetryRefreshed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var vm = new Shiro.ViewModels.ToolsStatusViewModel(
                Substitute.For<IAppLogger>(),
                mockSettings,
                applyLiveProcessTelemetry: (_, _) =>
                {
                    Interlocked.Increment(ref telemetryRefreshes);
                    telemetryRefreshed.TrySetResult(true);
                });

            try
            {
                RobloxBackgroundThrottlerService.Instance.IsEnabled = false;
                selfProc.PriorityClass = ProcessPriorityClass.Normal;
                MemoryOptimizer.DisableEcoQoS(selfProc.Handle);
                MemoryOptimizer.SetProcessMemoryPriorityNative(selfProc.Handle, isForeground: true);

                RobloxProcessService.TestGetRunningRobloxPidsOverride = () => new[] { Environment.ProcessId };
                await ((AsyncRelayCommand)vm.AntiLagBoosterCommand).ExecuteAsync(null);
                await telemetryRefreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(Volatile.Read(ref telemetryRefreshes) >= 1);
                Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
            }
            finally
            {
                RobloxProcessService.TestGetRunningRobloxPidsOverride = prevPidsOverride;
                RobloxBackgroundThrottlerService.Instance.IsEnabled = prevThrottlerEnabled;
                RobloxBackgroundThrottlerService.Instance.TargetBackgroundFps = prevThrottlerFps;
                selfProc.PriorityClass = origPrio;
                MemoryOptimizer.DisableEcoQoS(selfProc.Handle);
                MemoryOptimizer.SetProcessMemoryPriorityNative(selfProc.Handle, isForeground: true);
                MemoryOptimizer.ResetStatsForTests();
            }
        }
    }
}
