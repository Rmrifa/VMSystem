using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Extensions;
using VMSystem.VMS;
using static VMSystem.AGV.clsAGVTaskDisaptchModule;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    /// <summary>
    /// 若當下是搬運動作且是還不是前往目的地放貨的 不可接任務
    /// </summary>
    public class BlockAssignmentOfGoSourceGetCargoVehicles : VehicleAssignmentRuleBase
    {
        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {
            return VMSManager.AllAGV.Where(agv => agv.taskDispatchModule.OrderExecuteState == AGV_ORDERABLE_STATUS.EXECUTING)
                                                 .Where(agv => agv.IsTravalingToSourceWhenExecutingTransferOrder() || agv.IsWorkingAtSourceEQWhenExecutingTransferOrder()) //to source . working
                                                 .ToHashSet();
        }
    }
}
