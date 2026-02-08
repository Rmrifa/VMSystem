using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.VMS;
using static AGVSystemCommonNet6.clsEnums;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    /// <summary>
    /// AGV IDLE 但車上有貨物不可接任物
    /// </summary>
    public class BlockAssignmentOfAGVIdleButHasCargo : VehicleAssignmentRuleBase
    {
        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {
            return VMSManager.AllAGV.Where(agv => agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING && (agv.states.Cargo_Status == 1 || agv.states.CSTID.Any(id => id != string.Empty)))
                                    .ToHashSet();
        }
    }
}
