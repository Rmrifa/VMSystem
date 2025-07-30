using AGVSystemCommonNet6.DATABASE;
using System.Collections.Generic;
using VMSystem.AGV;
using VMSystem.VMS;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    /// <summary>
    ///  AGV已被指派任務但任務還在等待執行時不可接任務
    /// </summary>
    public class BlockAssignmentOfVehicleAssignedInWaitingExecuteOrderQueue : VehicleAssignmentRuleBase
    {
        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {
            return DatabaseCaches.TaskCaches.WaitExecuteTasks.Select(task => task.DesignatedAGVName).Distinct()
                                                             .Select(agvName => VMSManager.AllAGV.FirstOrDefault(agv => agv.Name == agvName))
                                                             .Where(agv => agv != null)
                                                             .ToHashSet();

        }
    }
}
