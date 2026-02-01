using VMSystem.AGV;

namespace VMSystem.TrafficControl.VehiclePrioritySolver.Rules
{
    public class HasAvoidFailRule : IPriorityRule
    {
        public PrioritySolverResult? ResolvePriority(IReadOnlyList<IAGV> deadlockedVehicles)
        {
            IAGV highProrityAGV = deadlockedVehicles.FirstOrDefault(agv => agv.NavigationState.AvoidActionState.AvoidFailFlag);
            if (highProrityAGV == null)
                return null;

            IAGV logProrityAGV = deadlockedVehicles.First(v => v.Name != highProrityAGV.Name);

            if (logProrityAGV.NavigationState.AvoidActionState.AvoidFailFlag)
            {
                return null;
            }
            return new PrioritySolverResult(this)
            {
                highPriorityVehicle = highProrityAGV,
                lowPriorityVehicle = logProrityAGV,
                IsAvoidUseParkablePort = false,
                IsWaitingEnterRegionVehicleShouldYield = false
            };
            //throw new NotImplementedException();
        }
    }
}
