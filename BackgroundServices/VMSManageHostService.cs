
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.Configuration.Charge;
using AGVSystemCommonNet6.DATABASE;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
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

        /// <summary>
        /// 取消中的任務紀錄
        /// </summary>
        public class CancelingTaskRecord
        {
            public string taskName { get; private set; }
            public DateTime cancelTime { get; private set; }
            public CancelingTaskRecord(string taskName, DateTime cancelTime)
            {
                this.taskName = taskName;
                this.cancelTime = cancelTime;
            }
        }


        IServiceProvider serviceProvider;
        AGVSDbContext dbContext;
        SECSConfigsService secsConfigService;
        IHubContext<FrontEndDataHub> fronentHub;

        internal static HashSet<CancelingTaskRecord> cancelingTaskRecords = new HashSet<CancelingTaskRecord>();

        public VMSManageHostService(IServiceScopeFactory scopeFactory, IOptions<ChargeConfigs> ChargeOptions, IHubContext<FrontEndDataHub> fronentHub)
        {
            serviceProvider = scopeFactory.CreateScope().ServiceProvider;
            dbContext = serviceProvider.GetRequiredService<AGVSDbContext>();
            secsConfigService = serviceProvider.GetRequiredService<SECSConfigsService>();
            this.fronentHub = VehicleExtension.frontendHubContext = fronentHub;
            DispatchCenter.ChargeStationDispatchConfigs = ChargeOptions.Value.ChargeStationDispatch;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            VMSManager.AGVSDbContext = dbContext;
            _ = VMSManager.Initialize().ContinueWith(tk =>
            {
                Dispatch.DispatchCenter.Initialize(serviceProvider);
            });
            VMSManager.OnTaskCancelRequesting += VMSManager_OnTaskCancelRequesting;
            OrderHandlerBase.OnOrderStart += OrderHandlerBase_OnOrderStart;

        }

        private void VMSManager_OnTaskCancelRequesting(object? sender, string taskID)
        {
            Task.Factory.StartNew(async () =>
            {
                lock (cancelingTaskRecords)
                {
                    if (cancelingTaskRecords.Any(record => record.taskName == taskID))
                    {
                        SECSConfigsService.logger.Warn($"Task {taskID} is already canceling, ignore this request.");
                        return;
                    }
                    cancelingTaskRecords.Add(new CancelingTaskRecord(taskID, DateTime.Now));

                    Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(t =>
                    {
                        lock (cancelingTaskRecords)
                        {
                            cancelingTaskRecords.RemoveWhere(record => record.taskName == taskID);
                            SECSConfigsService.logger.Warn($"Task {taskID} canceling timeout, remove from records.");
                            fronentHub.Clients.All.SendAsync("CancelingTaskRecordsChanged", cancelingTaskRecords);
                        }
                    });

                    fronentHub.Clients.All.SendAsync("CancelingTaskRecordsChanged", cancelingTaskRecords);
                }
            });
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
