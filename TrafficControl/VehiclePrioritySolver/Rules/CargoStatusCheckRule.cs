using AGVSystemCommonNet6.Notify;
using VMSystem.AGV;
using VMSystem.Extensions;

namespace VMSystem.TrafficControl.VehiclePrioritySolver.Rules
{
    public class CargoStatusCheckRule : IPriorityRule
    {
        public PrioritySolverResult? ResolvePriority(IReadOnlyList<IAGV> deadlockedVehicles)
        {
            bool allVehicleHasCargo = deadlockedVehicles.All(agv => agv.states.Cargo_Status == 1);
            bool allVehicleNoCargo = deadlockedVehicles.All(agv => agv.states.Cargo_Status == 0);
            if (allVehicleHasCargo || allVehicleNoCargo)
                return null;

            var highPriorityVehicle = deadlockedVehicles.First(agv => agv.states.Cargo_Status == 1);
            var lowPriorityVehicle = deadlockedVehicles.First(agv => agv != highPriorityVehicle);

            NotifyServiceHelper.INFO($"無載貨車輛-{lowPriorityVehicle.Name} 應優先避讓給載貨車輛-{highPriorityVehicle.Name}");


            return new PrioritySolverResult(this)
            {
                lowPriorityVehicle = lowPriorityVehicle,
                highPriorityVehicle = highPriorityVehicle,
                IsAvoidUseParkablePort = false
            };
        }
    }
}
