using AGVSystemCommonNet6.Configuration;
using VMSystem;
using VMSystem.AGV.TaskDispatch.OrderHandler.OrderTransferSpace;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.Parameters;
using static AGVSystemCommonNet6.MAP.PathFinder;

namespace VMSystem.TrafficControl.Parameters
{
    public partial class clsTrafficControlParameters
    {
        public clsAGVTaskControlConfigs Basic { get; set; } = new clsAGVTaskControlConfigs();

        public clsNavigationConfigs Navigation { get; set; } = new clsNavigationConfigs();

        public VehicleAssignmentPolicy vehicleAssignmentPolicy { get; set; } = new VehicleAssignmentPolicy();

        public bool DisableChargeStationEntryPointWhenNavigation { get; set; } = true;

        public DeadLockParams DeadLockUse { get; set; } = new DeadLockParams();

        /// <summary>
        /// 實驗性功能
        /// </summary>
        public clsExperimentalFeatureSettings Experimental { get; set; } = new clsExperimentalFeatureSettings();
    }


}
