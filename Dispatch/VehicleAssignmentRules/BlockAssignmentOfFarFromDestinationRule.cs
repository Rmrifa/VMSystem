using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.VMS;
using static VMSystem.AGV.clsAGVTaskDisaptchModule;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    /// <summary>
    /// AGV在執行任務但還離終點有一段距離時不接任務
    /// </summary>
    public class BlockAssignmentOfFarFromDestinationRule : VehicleAssignmentRuleBase
    {
        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {
            return VMSManager.AllAGV.Where(agv => agv.taskDispatchModule.OrderExecuteState == AGV_ORDERABLE_STATUS.EXECUTING)
                                                 .Where(agv => agv.IsTravalingToDestineWhenExecutingTransferOrder() && agv.GetDistanceToDestine() > 3.0)
                                                 .ToHashSet();
        }
    }
}
