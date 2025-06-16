
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.Configuration.Charge;
using AGVSystemCommonNet6.DATABASE;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using VMSystem.AGV.TaskDispatch.OrderHandler;
using VMSystem.Dispatch;
using VMSystem.Extensions;
using VMSystem.Services;
using VMSystem.VMS;

namespace VMSystem.BackgroundServices
{
    public class VMSManageHostService : IHostedService
    {
        IServiceProvider serviceProvider;
        AGVSDbContext dbContext;
        SECSConfigsService secsConfigService;
        public VMSManageHostService(IServiceScopeFactory scopeFactory, IOptions<ChargeConfigs> ChargeOptions, IHubContext<FrontEndDataHub> fronentHub)
        {
            serviceProvider = scopeFactory.CreateScope().ServiceProvider;
            dbContext = serviceProvider.GetRequiredService<AGVSDbContext>();
            secsConfigService = serviceProvider.GetRequiredService<SECSConfigsService>();
            VehicleExtension.frontendHubContext = fronentHub;
            DispatchCenter.ChargeStationDispatchConfigs = ChargeOptions.Value.ChargeStationDispatch;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            VMSManager.AGVSDbContext = dbContext;
            _ = VMSManager.Initialize().ContinueWith(tk =>
            {
                Dispatch.DispatchCenter.Initialize();
            });

            OrderHandlerBase.OnOrderStart += OrderHandlerBase_OnOrderStart;

        }

        private void OrderHandlerBase_OnOrderStart(object? sender, OrderHandlerBase.OrderStartEvnetArgs e)
        {
            SECSConfigsService.logger.Trace("Initialize Service configuration when OrderHandlerBase_OnOrderStart event invoking");
            ManualResetEventSlim manualResetEventSlim = new ManualResetEventSlim(false);
            Task.Factory.StartNew(async () =>
            {
                await secsConfigService.InitializeAsync();
                manualResetEventSlim.Set();
            });
            bool inTime = manualResetEventSlim.Wait(TimeSpan.FromSeconds(1));
            e.isSecsConfigServiceInitialized = inTime;

            if (!inTime)
                SECSConfigsService.logger.Warn("Wait SECSConfigsService InitializeAsync done Timeout!");
            else
                SECSConfigsService.logger.Trace("SECSConfigsService InitializeAsync done");

            e.secsConfigsService = this.secsConfigService;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }
    }
}
