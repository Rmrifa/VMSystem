using VMSystem.AGV;
using VMSystem.Extensions;

namespace VMSystem.TrafficControl.VehiclePrioritySolver.Rules
{
    public class BodyRotaionConflicRule : IPriorityRule
    {
        public PrioritySolverResult? ResolvePriority(IReadOnlyList<IAGV> deadlockedVehicles)
        {

            //dealockedV

            var RotationConflicToOther = deadlockedVehicles.FirstOrDefault(vehicle => deadlockedVehicles.FilterOutAGVFromCollection(vehicle).Any(v => v.AGVCurrentPointGeometery.IsIntersectionTo(vehicle.AGVRotaionGeometry)));
            if (RotationConflicToOther == null)
                return null;
            var highPriorityVehicle = RotationConflicToOther;
            var lowPriorityVehicle = deadlockedVehicles.FilterOutAGVFromCollection(highPriorityVehicle).First();
            return new PrioritySolverResult(this)
            {
                lowPriorityVehicle = lowPriorityVehicle,
                highPriorityVehicle = highPriorityVehicle,
                IsAvoidUseParkablePort = false
            };
        }
    }
}
