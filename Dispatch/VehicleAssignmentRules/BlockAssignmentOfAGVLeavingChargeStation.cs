using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.VMS;
using static VMSystem.AGV.clsAGVTaskDisaptchModule;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    public class BlockAssignmentOfAGVLeavingChargeStation : VehicleAssignmentRuleBase
    {
        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {
            return VMSManager.AllAGV.Where(agv => agv.taskDispatchModule.OrderExecuteState == AGV_ORDERABLE_STATUS.EXECUTING)
                                                 .Where(agv => agv.IsLeavingFromChargeStationWhenExecutingTransferOrder())
                                                 .ToHashSet();
        }
    }
}
