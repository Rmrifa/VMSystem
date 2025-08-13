using AGVSystemCommonNet6.Versions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using VMSystem.BackgroundServices;
using VMSystem.Extensions;
using VMSystem.Services.FrontEndDataHubExtension;
using VMSystem.VMS;
using static VMSystem.BackgroundServices.VMSManageHostService;

namespace VMSystem.Services
{
    public class FrontEndDataHub : Hub
    {
        ILogger<FrontEndDataHub> logger;
        VersionCheckService _versionCheckService;
        IMemoryCache _memoryCache;
        public FrontEndDataHub(ILogger<FrontEndDataHub> logger, VersionCheckService versionCheckService, IMemoryCache memoryCache)
        {
            this.logger = logger;
            _versionCheckService = versionCheckService;
            _memoryCache = memoryCache;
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

            caller.SendVehicleVersionCheckResultAsync(_versionCheckService, _memoryCache);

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

namespace VMSystem.Services.FrontEndDataHubExtension
{
    public static class FrontEndDataHubExtension
    {
        public static async Task SendVehicleVersionCheckResultAsync(this ISingleClientProxy caller, VersionCheckService versionCheckService, IMemoryCache memoryCache = null)
        {

            if (memoryCache != null && memoryCache.TryGetValue("VehicleVersionCheckResult", out var cachedResult))
            {
                //從快取中取得結果
                caller.SendAsync("VehicleVersionCheckResult", cachedResult);
                return;
            }

            if (versionCheckService == null)
                return;

            try
            {
                var outdatedVehicles = VMSManager.AllAGV.Where(vehicle =>!vehicle.options.Simulation && !versionCheckService.IsVersionAtLeast(PLATFORM_OR_DEVICE_ITEMS.VEHICLE, vehicle.states.AppVersion)).ToList();
                if (outdatedVehicles.Any())
                {
                    string _mininumVersion = versionCheckService.MinimumVersionOfVehicle;

                    var outdatedData = outdatedVehicles.Select(v => new { vehicleName = v.Name, version = v.states.AppVersion }).ToList();
                    var resultData = new
                    {
                        minimumVersion = _mininumVersion,
                        outdatedVehicles = outdatedData
                    };

                    if (memoryCache != null)
                    {
                        memoryCache.Set("VehicleVersionCheckResult", resultData, TimeSpan.FromMinutes(1));
                    }

                    caller.SendAsync("VehicleVersionCheckResult", resultData);
                }
            }
            finally
            {

            }
        }
    }
}
