#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shiro.Http;
using Shiro.Services;
using Shiro.ViewModels;
using Xunit;

namespace Shiro.Tests
{
    [Collection("SerialGlobalState")]
    public class ServerListViewModelOperationsPart2Tests
    {
        private class TestHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public TestHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_responder(request));
        }

        private class AsyncTestHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
            public AsyncTestHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) => _responder = responder;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _responder(request, cancellationToken);
        }

        [Fact]
        public async Task RefreshServersAsync_RapidSuccessiveCalls_DoesNotThrowObjectDisposedExceptionAndKeepsLatestResults()
        {
            var prevSelected = AppServices.SelectionState.SelectedAccount;
            var prevLastValid = AppServices.SelectionState.LastValidAccount;
            var logger = Substitute.For<IAppLogger>();
            try
            {
                AppServices.SelectionState.SelectedAccount = null;
                AppServices.SelectionState.LastValidAccount = null;

                int callCount = 0;
                var firstStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gamesHandler = new AsyncTestHttpHandler(async (_, ct) =>
                {
                    int call = Interlocked.Increment(ref callCount);
                    if (call == 1)
                    {
                        firstStarted.TrySetResult(ct);
                        await Task.Delay(Timeout.Infinite, ct);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"data\":[{\"id\":\"srv-latest-2\",\"maxPlayers\":12,\"playing\":3}],\"nextPageCursor\":null}")
                    };
                });

                using var gamesClient = new RestClient(new HttpClient(gamesHandler), "https://games.roblox.com/");
                var apiMock = Substitute.For<IRobloxApiClient>();
                apiMock.Games.Returns(gamesClient);
                using var apiScope = AppServices.Override<IRobloxApiClient>(apiMock);

                using var vm = new ServerListViewModel(null, logger) { PlaceIdInput = "1818" };
                Task firstTask = vm.RefreshServersAsync();
                CancellationToken firstCt = await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Task secondTask = vm.RefreshServersAsync();
                await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(firstCt.IsCancellationRequested);
                Assert.False(vm.IsLoadingServers);
                Assert.Equal(1, vm.BrowserTab.TotalServersCount);
                Assert.Equal("srv-latest-2", vm.BrowserTab.Servers[0].JobId);
                logger.DidNotReceive().Error(Arg.Any<string>());
            }
            finally
            {
                AppServices.SelectionState.SelectedAccount = prevSelected;
                AppServices.SelectionState.LastValidAccount = prevLastValid;
            }
        }

        [Fact]
        public async Task RefreshServersAsync_WhenPublicServersFailButVipServersSucceed_PreservesLastLoadedPlaceId()
        {
            var prevSelected = AppServices.SelectionState.SelectedAccount;
            var prevLastValid = AppServices.SelectionState.LastValidAccount;
            var prevFactory = RobloxAccountSessionClient.TestHttpClientFactory;
            try
            {
                var acc = new Account { Username = "VipOnlyUser", SecurityToken = "_|WARNING:-vip-only", Valid = true };
                AppServices.SelectionState.SelectedAccount = acc;

                int publicRequestCount = 0;
                var gamesHandler = new TestHttpHandler(_ =>
                {
                    Interlocked.Increment(ref publicRequestCount);
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                });
                using var gamesClient = new RestClient(new HttpClient(gamesHandler), "https://games.roblox.com/");
                var apiMock = Substitute.For<IRobloxApiClient>();
                apiMock.Games.Returns(gamesClient);
                using var apiScope = AppServices.Override<IRobloxApiClient>(apiMock);

                RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(new TestHttpHandler(_ =>
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"data\":[{\"id\":\"vip-1\",\"accessCode\":\"vip-only-code\",\"maxPlayers\":10,\"playing\":1,\"region\":\"US-East\",\"ip\":\"1.2.3.4\"}]}")
                    }));

                using var vm = new ServerListViewModel { PlaceIdInput = "2753915549" };
                var statuses = new List<string>();
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ServerListViewModel.LoadingStatus))
                        statuses.Add(vm.LoadingStatus);
                };

                await vm.RefreshServersAsync();

                Assert.Equal(1, vm.BrowserTab.TotalServersCount);
                Assert.Equal("VIP:vip-only-code", vm.BrowserTab.Servers[0].JobId);
                Assert.Contains(LocalizationService.Format("ServerList.LoadedServersSuccess", 1), statuses);
                Assert.Equal(LocalizationService.Get("ServerList.RegionsLoadedComplete"), vm.LoadingStatus);

                int beforeEnsure = Volatile.Read(ref publicRequestCount);
                vm.EnsureServersLoadedForCurrentPlaceId();
                Assert.Equal(beforeEnsure, Volatile.Read(ref publicRequestCount));
                Assert.False(vm.IsLoadingServers);
            }
            finally
            {
                RobloxAccountSessionClient.TestHttpClientFactory = prevFactory;
                AppServices.SelectionState.SelectedAccount = prevSelected;
                AppServices.SelectionState.LastValidAccount = prevLastValid;
            }
        }

        [Fact]
        public async Task LoadAllRegions_PreventsOverlappingExecutionAndResetsIsLoadingRegionsDeterministically()
        {
            var prevSelected = AppServices.SelectionState.SelectedAccount;
            var prevLastValid = AppServices.SelectionState.LastValidAccount;
            try
            {
                var acc = new Account { Username = "RegionOverlapUser", SecurityToken = "tok", Valid = true };
                AppServices.SelectionState.SelectedAccount = acc;

                var gamesHandler = new TestHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"srv-overlap-1\",\"maxPlayers\":12,\"playing\":4}],\"nextPageCursor\":null}")
                });
                using var gamesClient = new RestClient(new HttpClient(gamesHandler), "https://games.roblox.com/");
                var apiMock = Substitute.For<IRobloxApiClient>();
                apiMock.Games.Returns(gamesClient);
                using var apiScope = AppServices.Override<IRobloxApiClient>(apiMock);

                int queryCalls = 0;
                var queryStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var queryGate = new TaskCompletionSource<ServerRegionPingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var queryMock = Substitute.For<IRobloxServerQueryService>();
                queryMock.QueryServerRegionAndPingAsync(Arg.Any<Account>(), 1818L, "srv-overlap-1", Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        Interlocked.Increment(ref queryCalls);
                        queryStarted.TrySetResult(true);
                        return queryGate.Task;
                    });
                using var queryScope = AppServices.Override<IRobloxServerQueryService>(queryMock);

                using var vm = new ServerListViewModel { PlaceIdInput = "1818" };
                var regionsCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ServerListViewModel.IsLoadingRegions) && !vm.IsLoadingRegions)
                        regionsCompleted.TrySetResult(true);
                };

                await vm.RefreshServersAsync();
                await queryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(vm.IsLoadingRegions);
                Assert.False(vm.LoadAllRegionsCommand.CanExecute(null));

                // Overlapping invocation via LoadAllRegionsCommand is blocked while auto-region load is active
                await ((IAsyncRelayCommand)vm.LoadAllRegionsCommand).ExecuteAsync(null);
                Assert.Equal(1, Volatile.Read(ref queryCalls));

                queryGate.SetResult(new ServerRegionPingResult
                {
                    Success = true,
                    Ip = "1.2.3.4",
                    PingMs = 20,
                    CountryCode = "US",
                    FlagEmoji = "🇺🇸",
                    Region = "US-East"
                });

                await regionsCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(vm.IsLoadingRegions);

                // CanExecute unlocks once IsLoadingRegions finishes
                for (int i = 0; i < 200 && !vm.LoadAllRegionsCommand.CanExecute(null); i++)
                    await Task.Delay(10);
                Assert.True(vm.LoadAllRegionsCommand.CanExecute(null));
            }
            finally
            {
                AppServices.SelectionState.SelectedAccount = prevSelected;
                AppServices.SelectionState.LastValidAccount = prevLastValid;
            }
        }
    }
}
