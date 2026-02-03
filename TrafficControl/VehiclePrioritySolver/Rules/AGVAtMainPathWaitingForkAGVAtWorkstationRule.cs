using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.Extensions;

namespace VMSystem.TrafficControl.VehiclePrioritySolver.Rules
{
    public class AGVAtMainPathWaitingForkAGVAtWorkstationRule : IPriorityRule
    {
        public PrioritySolverResult? ResolvePriority(IReadOnlyList<IAGV> deadlockedVehicles)
        {
            //dealockedV
            bool isAllVehicleAtMainPath = deadlockedVehicles.All(v => v.currentMapPoint.StationType == AGVSystemCommonNet6.MAP.MapPoint.STATION_TYPE.Normal);
            if (isAllVehicleAtMainPath)
                return null;

            bool isAllVehicleAtWorkStation = deadlockedVehicles.All(v => v.currentMapPoint.StationType != AGVSystemCommonNet6.MAP.MapPoint.STATION_TYPE.Normal);
            if (isAllVehicleAtWorkStation)
                return null;

            var atMainPathVehicle = deadlockedVehicles.First(v => v.currentMapPoint.StationType == AGVSystemCommonNet6.MAP.MapPoint.STATION_TYPE.Normal);
            var atWorkstationVehicle = deadlockedVehicles.FilterOutAGVFromCollection(atMainPathVehicle).First();


            if (atMainPathVehicle.NavigationState.AvoidActionState.AvoidFailFlag)
                return null;

            return new PrioritySolverResult(this)
            {
                lowPriorityVehicle = atMainPathVehicle,
                highPriorityVehicle = atWorkstationVehicle,
                IsAvoidUseParkablePort = false
            };
        }
    }
}
