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
        public class clsNavigationConfigs
        {
            public Dictionary<string, string> Notes { get; set; } = new Dictionary<string, string>
            {
                { "PathPlanAlgorithm","0:Dijsktral, 1:DFS" }
            };
            /// <summary>
            /// 路徑規劃演算法(0:Dijsktral, 1:DFS)
            /// </summary>
            public PathFinderOption.ALGORITHM PathPlanAlgorithm { get; set; } = PathFinderOption.ALGORITHM.DFS;
            /// <summary>
            /// 等待因設備零件更換而無法通行的點位之等待時間上限 ,Unit:sec
            /// </summary>
            public int TimeoutWhenWaitPtPassableByEqPartReplacing { get; set; } = 30;
            /// <summary>
            /// 背景監視碰撞發生 
            /// </summary>
            public bool PathConflicBackgroundMonitor { get; set; } = false;

            /// <summary>
            /// 
            /// </summary>
            public int MinusPtWhenMoveToGoal { get; set; } = 2;
            public bool RotationForwardToNextPtWhenPathConflc { get; set; } = true;
        }
    }


}
