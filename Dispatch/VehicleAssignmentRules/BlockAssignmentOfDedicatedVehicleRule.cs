using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.VMS;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    public class BlockAssignmentOfDedicatedVehicleRule : VehicleAssignmentRuleBase
    {
        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {

            //撈出專用車而且其服務站點不包含目前任務起中站點之車輛


            return VMSManager.AllAGV.Where(vehicle => vehicle.options.IsDedicateVehicle
                                                && vehicle.options.DedicateServiceStations.Any()
                                                && !vehicle.options.DedicateServiceStations.Contains(_taskDto.From_Station_Tag)
                                                && !vehicle.options.DedicateServiceStations.Contains(_taskDto.To_Station_Tag))
                                                .ToHashSet();
        }
    }
}
