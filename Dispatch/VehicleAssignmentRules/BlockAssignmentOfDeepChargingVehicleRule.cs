using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.VMS;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    /// <summary>
    /// 深度充電中的車輛不接任務
    /// </summary>
    public class BlockAssignmentOfDeepChargingVehicleRule : VehicleAssignmentRuleBase
    {

        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {
            return VMSManager.AllAGV.Where(agv => agv.batteryStatus == IAGV.BATTERY_STATUS.DEEPCHARGING).ToHashSet();
        }
    }
}
