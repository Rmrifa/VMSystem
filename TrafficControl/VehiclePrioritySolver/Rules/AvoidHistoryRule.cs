using AGVSystemCommonNet6.AGVDispatch;
using System.Collections.Generic;
using VMSystem.AGV;

namespace VMSystem.TrafficControl.VehiclePrioritySolver.Rules
{
    public class AvoidHistoryRule : IPriorityRule
    {

        public readonly DeadLockSolveRecord deadLockSolveRecord;
        public AvoidHistoryRule(DeadLockSolveRecord deadLockSolveRecord)
        {
            this.deadLockSolveRecord = deadLockSolveRecord;
        }
        public PrioritySolverResult? ResolvePriority(IReadOnlyList<IAGV> deadlockedVehicles)
        {
            throw new NotImplementedException();
        }
    }
}
