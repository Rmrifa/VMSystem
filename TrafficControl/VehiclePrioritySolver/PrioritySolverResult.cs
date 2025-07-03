using VMSystem.AGV;
using VMSystem.TrafficControl.VehiclePrioritySolver.Rules;

namespace VMSystem.TrafficControl.VehiclePrioritySolver
{
    public class PrioritySolverResult
    {
        public PrioritySolverResult(IPriorityRule? ruleBase)
        {
            this.ruleBase = ruleBase;
        }
        public readonly IPriorityRule? ruleBase;
        public IAGV highPriorityVehicle { get; set; }
        public IAGV lowPriorityVehicle { get; set; }
        public bool IsAvoidUseParkablePort { get; set; } = false;
        public bool IsWaitingEnterRegionVehicleShouldYield { get; set; } = false;

    }
}
