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
        /// <summary>
        /// 車輛指派策略相關參數
        /// </summary>
        public class VehicleAssignmentPolicy
        {
            public CostCalculateWeights costWeights { get; set; } = new CostCalculateWeights();

        }

        public class CostCalculateWeights
        {
            /// <summary>
            /// 完成時間成本權重
            /// </summary>
            public double completionTimeCostWeight { get; set; } = 1;

            /// <summary>
            /// 控制系統對「路徑同時間重疊」的敏感度。(精準減少互相等待)
            /// </summary>
            public double trafficOverlapTimeConstWeight { get; set; } = 1;

            /// <summary>
            /// 控制系統對「熱門路段 / 被多台車經過的 tag」的敏感度 (平衡路徑流量、避免擁擠)
            /// </summary>
            public double congestionConstWeight { get; set; } = 1;
        }
    }


}
