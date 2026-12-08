#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Shiro.Services
{
    /// <summary>
    /// Serializes Kestrel web server lifecycle transitions (startup, restart, stop, and shutdown disposal)
    /// so concurrent toggles or late restarts cannot race with shutdown or leak listening instances.
    /// </summary>
    internal sealed class WebServerLifecycleCoordinator
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private KestrelWebServer? _server;

        public async Task RestartAsync(
            int port,
            bool allowExternal,
            Func<HttpContext, Task<string>> handler,
            Func<HttpContext, bool> authValidator,
            Func<bool> isShutdownRequested,
            Action<KestrelWebServer?> syncOwnerField)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopCoreAsync(syncOwnerField).ConfigureAwait(false);
                if (isShutdownRequested())
                    return;

                var ws = new KestrelWebServer(port, allowExternal, handler, authValidator);
                _server = ws;
                syncOwnerField(ws);
                try
                {
                    await ws.StartAsync().ConfigureAwait(false);
                    if (isShutdownRequested())
                    {
                        await StopCoreAsync(syncOwnerField).ConfigureAwait(false);
                        return;
                    }
                    AppServices.Logger?.Info($"[AccountManager] Kestrel WebServer started dynamically on port {port}.");
                }
                catch (Exception ex)
                {
                    AppServices.Logger?.Error($"[AccountManager] Dynamic WebServer startup failed: {ex.Message}");
                    await StopCoreAsync(syncOwnerField).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task StopAsync(Action<KestrelWebServer?> syncOwnerField)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopCoreAsync(syncOwnerField).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        internal SemaphoreSlim Gate => _gate;

        internal KestrelWebServer? DetachServer() => Interlocked.Exchange(ref _server, null);

        private async Task StopCoreAsync(Action<KestrelWebServer?> syncOwnerField)
        {
            KestrelWebServer? ws = Interlocked.Exchange(ref _server, null);
            syncOwnerField(null);
            if (ws != null)
            {
                try
                {
                    await ws.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppServices.Logger?.Debug($"[WebServerLifecycleCoordinator] StopAsync error: {ex.Message}");
                }
            }
        }
    }
}
