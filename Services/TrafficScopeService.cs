
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Utilis;
using Microsoft.AspNetCore.SignalR;
using System.Collections.Concurrent;

namespace VMSystem.Services
{
    public class TrafficScopeService : IHostedService
    {
        private AGVSDbContext dbContext;
        private IHubContext<FrontEndDataHub>? fronentHub;
        private Debouncer debouncer = new Debouncer();
        public TrafficScopeService(IServiceScopeFactory factory, IHubContext<FrontEndDataHub> fronentHub)
        {
            dbContext = factory.CreateScope().ServiceProvider.GetRequiredService<AGVSDbContext>();
            this.fronentHub = fronentHub;

            StaMap.OnRegistedPointStatusChanged += HandleMapRegistStateChanged;
        }

        private void HandleMapRegistStateChanged(object? sender, ConcurrentDictionary<int, AGVSystemCommonNet6.MAP.clsPointRegistInfo> e)
        {

            if (fronentHub == null)
                return;
            debouncer.Debounce(async () =>
            {
                await Task.Factory.StartNew(async () =>
                 {
                     try
                     {
                         await fronentHub.Clients.All.SendAsync("MapRegistState", e);
                     }
                     catch (Exception ex)
                     {
                     }
                 });
            }, 300);
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            TrafficControl.TrafficControlCenter.AGVDbContext = dbContext;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }
    }
}
