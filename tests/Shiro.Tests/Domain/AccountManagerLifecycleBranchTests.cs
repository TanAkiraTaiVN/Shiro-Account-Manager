#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shiro.Services;
using Xunit;

namespace Shiro.Tests
{
    [Collection("SerialGlobalState")]
    public class AccountManagerLifecycleBranchTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly IDisposable _dirScope;

        public AccountManagerLifecycleBranchTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"Shiro_LifecycleBranch_{Guid.NewGuid():N}");
            _dirScope = StoragePaths.OverrideDataDirectoryForTesting(_tempDir);
        }

        public void Dispose()
        {
            AccountManager.CancelDeferredSaveSettings();
            _dirScope.Dispose();
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch (IOException) { }
        }
        private sealed class StaticSettingsSnapshot
        {
            public AccountManager? Instance { get; init; }
            public IniFile IniSettings { get; init; } = null!;

            public static StaticSettingsSnapshot Capture()
            {
                var mgr = AccountManager.Instance ?? new AccountManager();
                return new StaticSettingsSnapshot
                {
                    Instance = mgr,
                    IniSettings = AppSettings.ActiveIniFile,
                };
            }

            public void Restore()
            {
                AppSettings.ActiveIniFile = IniSettings;
                AccountManager.Instance = Instance;
                if (Instance != null)
                {
                    AccountManager.EnsureBackendInitialized();
                }
            }
        }

        [Fact]
        public void EnsureBackendInitialized_WhenInstanceIsNull_CreatesAndInitializesInstance()
        {
            var snap = StaticSettingsSnapshot.Capture();
            bool prevSuppress = AccountManager.SuppressExitOnShutdown;
            AccountManager? created = null;

            try
            {
                AccountManager.SuppressExitOnShutdown = true;
                AccountManager.Instance = null;

                AccountManager.EnsureBackendInitialized();
                created = AccountManager.Instance;
                Assert.NotNull(created);
                Assert.False(created!.IsDisposed);
            }
            finally
            {
                if (created != null && !ReferenceEquals(created, snap.Instance))
                {
                    created.Dispose();
                }
                snap.Restore();
                AccountManager.SuppressExitOnShutdown = prevSuppress;
            }
        }

        [Fact]
        public async Task InitializeBackendServices_CoversMissingIniKeysAndValidWebServerPort()
        {
            var snap = StaticSettingsSnapshot.Capture();
            bool prevSuppress = AccountManager.SuppressExitOnShutdown;
            string prevPlaceId = AppServices.ServerBrowserState.CurrentPlaceId;

            AccountManager? temp1 = null;
            AccountManager? temp2 = null;
            try
            {
                AccountManager.SuppressExitOnShutdown = true;

                // 1. Missing SavedPlaceId + missing WebServerPort (with WebServer disabled to avoid port 7963 collision)
                temp1 = new AccountManager();
                AppSettings.General.RemoveProperty("SavedPlaceId");
                AppSettings.WebServer.RemoveProperty("WebServerPort");
                AppSettings.Developer.Set("EnableWebServer", "false");
                AppSettings.General.Set("ShowPresence", "false");
                AppSettings.General.Set("AutoCookieRefresh", "false");
                temp1.InitializeBackendServices();
                Assert.Equal("5315046213", AppServices.ServerBrowserState.CurrentPlaceId);

                // 2. Valid numeric WebServerPort + missing WebServerPort fallback when EnableWebServer=true
                int freePort;
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
                }

                temp2 = new AccountManager();
                AppSettings.Developer.Set("EnableWebServer", "true");
                AppSettings.WebServer.Set("WebServerPort", freePort.ToString());
                AppSettings.WebServer.Set("AllowExternalConnections", "false");
                temp2.InitializeBackendServices();
                await Task.Delay(50);
                await temp2.StopWebServerAsync();
                Assert.False(temp2.IsDisposed);

                // 3. Also exercise missing WebServerPort with EnableWebServer=true
                using var temp3 = new AccountManager();
                AppSettings.Developer.Set("EnableWebServer", "true");
                AppSettings.WebServer.RemoveProperty("WebServerPort");
                temp3.InitializeBackendServices();
                await Task.Delay(50);
                await temp3.StopWebServerAsync();
            }
            finally
            {
                temp1?.Dispose();
                temp2?.Dispose();
                AppServices.ServerBrowserState.CurrentPlaceId = prevPlaceId;
                snap.Restore();
                AccountManager.SuppressExitOnShutdown = prevSuppress;
            }
        }

        [Fact]
        public void InitializePostStartup_CoversMissingPropertiesAndDefaultIntervals()
        {
            var snap = StaticSettingsSnapshot.Capture();
            bool prevSuppress = AccountManager.SuppressExitOnShutdown;
            bool origSingletonEnabled = RobloxSingletonService.IsEnabled;

            AccountManager? tempMgr = null;
            try
            {
                AccountManager.SuppressExitOnShutdown = true;
                tempMgr = new AccountManager();

                // Pass A: all optional General keys removed -> exercises Exists(...) == false arms
                AppSettings.General.RemoveProperty("AutoCloseRobloxOnLaunch");
                AppSettings.General.Set("EnableMultiRbx", "false");
                AppSettings.General.RemoveProperty("EnableAntiAfk");
                AppSettings.General.RemoveProperty("AutoTrimMemory");
                AppSettings.General.Set(AppSettingsKeys.General.AggressiveRamTrimming, "false");
                AppSettings.General.RemoveProperty(AppSettingsKeys.General.AutoMuteBackgroundClients);
                AppSettings.General.RemoveProperty(AppSettingsKeys.General.MaxTotalRobloxCpuPercent);

                tempMgr.InitializePostStartup();
                Assert.False(AppSettings.General.Exists("AutoCloseRobloxOnLaunch"));

                // Pass B: EnableAntiAfk=true without AntiAfkIntervalMinutes, AggressiveRamTrimming=true without AutoTrimIntervalMinutes, cpuCap=0
                AppSettings.General.Set("EnableAntiAfk", "true");
                AppSettings.General.RemoveProperty("AntiAfkIntervalMinutes");
                AppSettings.General.RemoveProperty("AutoTrimMemory");
                AppSettings.General.Set(AppSettingsKeys.General.AggressiveRamTrimming, "true");
                AppSettings.General.RemoveProperty("AutoTrimIntervalMinutes");
                AppSettings.General.Set(AppSettingsKeys.General.MaxTotalRobloxCpuPercent, "0");

                tempMgr.InitializePostStartup();
                Assert.Equal(0, AppSettings.General.Get<int>(AppSettingsKeys.General.MaxTotalRobloxCpuPercent, -1));
            }
            finally
            {
                AntiAfkService.Stop();
                MemoryOptimizer.ConfigureAutoTrim(false);
                RobloxAudioService.ConfigureSmartMute(false);
                RobloxSingletonService.ResetForTest(origSingletonEnabled);
                tempMgr?.Dispose();
                snap.Restore();
                AccountManager.SuppressExitOnShutdown = prevSuppress;
            }
        }

        [Fact]
        public async Task OfferResumeReloginQueue_And_RestartWebServerCatch_CoverRemainingBranches()
        {
            var snap = StaticSettingsSnapshot.Capture();
            var dialogSub = Substitute.For<IDialogService>();
            using var _ = AppServices.Override<IDialogService>(dialogSub);
            bool prevSuppress = AccountManager.SuppressExitOnShutdown;
            int prevDelay = AccountManager.OfferResumeDelayMilliseconds;
            AccountManager.OfferResumeDelayMilliseconds = 1;
            AccountManager.SuppressExitOnShutdown = true;

            AccountManager? tempMgr = null;
            try
            {
                tempMgr = new AccountManager();

                // 1. Empty ReloginQueueStore -> hits pendingIds.Count == 0 early return
                ReloginQueueStore.Clear();
                await tempMgr.OfferResumeReloginQueue();
                Assert.Empty(ReloginQueueStore.Load());

                // 2. Non-empty ReloginQueueStore where candidates are either Valid (with non-empty token) or IsBannedOrLocked -> pending.Count == 0 clears store
                var validAcc = new Account
                {
                    Username = "AlreadyValid",
                    UserID = 9101,
                    SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--" + new string('A', 120),
                    Valid = true
                };
                var bannedAcc = new Account { Username = "BannedUser", UserID = 9102, Valid = false, AccountStatusIssue = "Banned" };
                AccountManager.ReplaceAccountsList(new List<Account> { validAcc, bannedAcc });
                ReloginQueueStore.Save(new long[] { 9101, 9102, 9103 });

                await tempMgr.OfferResumeReloginQueue();
                Assert.Empty(ReloginQueueStore.Load());

                // 3. RestartWebServerAsync with invalid port -> throws and hits catch cleanly
                await tempMgr.RestartWebServerAsync(-1, allowExternal: false);
                Assert.False(tempMgr.IsDisposed);

                // 4. Start on a free port and let ShutdownBackend stop non-null AltManagerWS
                int freePort;
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
                }
                await tempMgr.RestartWebServerAsync(freePort, allowExternal: false);
                tempMgr.Dispose();
                await tempMgr.StopWebServerAsync();
                Assert.True(tempMgr.IsDisposed);
            }
            finally
            {
                tempMgr?.Dispose();
                ReloginQueueStore.Clear();
                AccountManager.ReplaceAccountsList(new List<Account>());
                AccountManager.OfferResumeDelayMilliseconds = prevDelay;
                snap.Restore();
                AccountManager.SuppressExitOnShutdown = prevSuppress;
            }
        }

        [Fact]
        public async Task RestartWebServerAsync_AfterAndConcurrentWithShutdownBackend_LeavesNoOrphanedServer()
        {
            var snap = StaticSettingsSnapshot.Capture();
            bool prevSuppress = AccountManager.SuppressExitOnShutdown;
            AccountManager.SuppressExitOnShutdown = true;

            AccountManager? tempMgr = null;
            try
            {
                tempMgr = new AccountManager();

                int freePort;
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
                }

                var restartTask = Task.Run(() => tempMgr.RestartWebServerAsync(freePort, allowExternal: false));
                var shutdownTask = Task.Run(() => tempMgr.ShutdownBackend());
                await Task.WhenAll(restartTask, shutdownTask);

                await tempMgr.RestartWebServerAsync(freePort, allowExternal: false);
                Assert.True(tempMgr.IsDisposed);

                FieldInfo? wsField = typeof(AccountManager).GetField("AltManagerWS", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(wsField);
                Assert.Null(wsField!.GetValue(tempMgr));
            }
            finally
            {
                tempMgr?.Dispose();
                snap.Restore();
                AccountManager.SuppressExitOnShutdown = prevSuppress;
            }
        }

        [Fact]
        public async Task RefreshStaleCookiesAsync_WithDisposedGate_DoesNotThrowObjectDisposedException()
        {
            using var gate = new SemaphoreSlim(1, 1);
            gate.Dispose();

            Exception? ex = await Record.ExceptionAsync(() =>
                AccountSessionMaintenanceService.Default.RefreshStaleCookiesAsync(gate, CancellationToken.None));
            Assert.Null(ex);
        }
    }
}
