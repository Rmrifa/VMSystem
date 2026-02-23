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
        /// 實驗性功能參數
        /// </summary>
        public class clsExperimentalFeatureSettings
        {
            /// <summary>
            /// 當派車拒絕VMS進行AGV取放貨動作後，是否要將車子轉向避車角度
            /// </summary>
            public bool TurnToAvoidDirectionWhenLDULDActionReject { get; set; } = false;

            /// <summary>
            /// 當退出工作站時，是否要轉向特定角度
            /// </summary>
            public bool TurnToSpecificThetaWhenLeaveWorkStation { get; set; } = true;


            /// <summary>
            /// 使用交管檢查點進行分段路徑導航
            /// </summary>
            public bool NavigationWithTrafficControlPoints { get; set; } = true;

            /// <summary>
            /// 停到RACK裡面避車
            /// </summary>
            public bool UseRackToAvoid { get; set; } = true;

            public bool NearRackPortParkable { get; set; } = false;


            public bool ChangeChargeStationWhenWaitTrafficControlTooLong { get; set; } = false;

            /// <summary>
            /// 在工作站內閒置的車輛不列為佔據區域的車輛數目計算
            /// </summary>
            public bool IgnoreIdleVehilceAtWorkStationWhenCalculateNumberOfCarInRegion { get; set; } = true;

            /// <summary>
            /// 訂單轉移參數配置
            /// </summary>
            public OrderTransferConfiguration OrderTransfer { get; set; } = new OrderTransferConfiguration();
            public bool CycleStopWithoutSendCmdToAGV { get; set; } = false;

            public double GoToChargeStationTimeAfterAvoidAtRackSec { get; set; } = 180.0;

            /// <summary>
            /// 使用分區管制導航時，若進入下一個區域並不會與其他車輛衝突時是否可直接進入該區
            /// </summary>
            public bool isGoNextRegionDirectlyWhenPathNoConflic { get; set; } = false;

            public LoadActionExtension loadActionExtension { get; set; } = new LoadActionExtension();
        }

        public class LoadActionExtension
        {
            /// <summary>
            /// 當完成 load 動作時是否要順便停車。
            /// </summary>
            public bool isParkWhenLoadActionFinish { get; set; } = false;

            /// <summary>
            /// 若此參數開啟，於可停車點完成 load 動作後可停車，否則只有 charge_buffer 站點在 load 動作完成後可停車。
            /// </summary>
            public bool isParkableStationAllowParkAfterLoadAction { get; set; } = false;
        }
    }


}
