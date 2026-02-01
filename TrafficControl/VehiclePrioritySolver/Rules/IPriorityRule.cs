using VMSystem.AGV;

namespace VMSystem.TrafficControl.VehiclePrioritySolver.Rules
{
    public interface IPriorityRule
    {
        PrioritySolverResult? ResolvePriority(IReadOnlyList<IAGV> deadlockedVehicles);
    }
}
