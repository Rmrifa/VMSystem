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
        public class DeadLockParams
        {

            /// <summary>
            /// 是否使用歷史避車結果來決定誰要避車與避讓點
            /// </summary>
            public bool useAvoidHistoryRecordToDetermineAvoidVehicleAndDestine { get; set; } = false;

            /// <summary>
            /// 搜尋避讓點時的漸進範圍擴張(預設:5 => 20 => 35 => 50)
            /// </summary>
            public double[] searchRadiiForAvoidPoint { get; set; } = new double[] { 5, 20, 35, 50 };

        }
    }


}
