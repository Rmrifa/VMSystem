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
            public DynamicWeightAdjustRatio dynamicWeightAdjustRatio { get; set; } = new DynamicWeightAdjustRatio();
        }

        public class CostCalculateWeights
        {
            /// <summary>
            /// 完成時間成本權重
            /// </summary>
            public double completionTimeCostWeight { get; set; } = 1;

            /// <summary>
            /// 控制系統對「熱門路段 / 被多台車經過的 tag」的敏感度 (平衡路徑流量、避免擁擠)
            /// </summary>
            public double congestionConstWeight { get; set; } = 0;
            public double lodingConstWeight { get; set; } = 0;

        }

        public class DynamicWeightAdjustRatio
        {
            /// <summary>
            /// 當待處理任務數達到此數量時，
            /// 系統將視為進入「最高壓力狀態」，
            /// 壅塞避讓與分流權重將被調整至最大幅度。
            /// </summary>
            public int TASK_COUNT_FOR_FULL_PRESSURE { get; set; } = 6;

            /// <summary>
            /// 當同時活動車輛數達到此數量時，
            /// 系統視為交通密度進入最高狀態，
            /// 將大幅提高壅塞與熱點避讓權重。
            /// </summary>
            public int VEHICLE_COUNT_FOR_FULL_TRAFFIC { get; set; } = 2;
            /// <summary>
            /// 在任務量暴增或尖峰時段時，
            /// 系統最多允許「降低」完成時間優先程度的比例。
            /// 
            /// 數值範圍：0 ~ 1
            /// 例如：0.4 表示在高壓情況下，完成時間的重要性最多可降低 40%，
            /// 系統會更傾向於讓車輛分流，避免路線壅塞。
            /// </summary>
            public double MAX_COMPLETION_REDUCE { get; set; } = 0.4;

            /// <summary>
            /// 在任務量暴增或尖峰時段時，
            /// 系統最多允許「提高」路線壅塞避讓權重的比例。
            /// 
            /// 數值範圍：0 ~ 1
            /// 例如：0.3 表示在高壓情況下，壅塞避讓的重要性最多可提高 30%，
            /// 使車輛優先選擇較分散、較不擁擠的路線。
            public double MAX_CONGESTION_INCREASE { get; set; } = 0.3;

            /// <summary>
            /// 一台車身上累積到幾筆「等待中的 Carry 任務」時，視為「已經滿載」
            /// </summary>
            public int TASK_PER_AGV_FULL_LOAD { get; set; } = 3;
        }
    }


}
