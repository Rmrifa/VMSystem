using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using VMSystem.BackgroundServices;
using VMSystem.Extensions;
using static VMSystem.BackgroundServices.VMSManageHostService;

namespace VMSystem.Services
{
    public class FrontEndDataHub : Hub
    {
        ILogger<FrontEndDataHub> logger;
        public FrontEndDataHub(ILogger<FrontEndDataHub> logger)
        {
            this.logger = logger;
        }


        public async Task SendMessage(string user, string message)
        {
            if (message == "fetch-data")
            {
                await Clients.All.SendAsync("ReceiveData", "VMS", FrontEndDataCollectionBackgroundService._previousData);
            }
            //return Clients.All.SendAsync("ReceiveMessage", user, message);
        }
        public override async Task OnConnectedAsync()
        {
            logger.LogTrace($"{this.Context.ConnectionId} Connected");
            var caller = Clients.Caller;
            caller.SendAsync("ReceiveData", "VMS", FrontEndDataCollectionBackgroundService._previousData);
            caller.SendAsync("MapRegistState", StaMap.RegistDictionary);
            caller.SendAsync("CancelingTaskRecordsChanged", VMSManageHostService.cancelingTaskRecords);

            VehicleExtension.SendAllVehicleNotClosedNotifications(caller);

            base.OnConnectedAsync();
        }
        public override Task OnDisconnectedAsync(Exception? exception)
        {
            logger.LogTrace($"{this.Context.ConnectionId} Disconnected {exception?.Message}");
            return base.OnDisconnectedAsync(exception);
        }
        public async Task SendData(string user, string message)
        {
            await Clients.All.SendAsync("ReceiveData", message);
        }
    }
}
