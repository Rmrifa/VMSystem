using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.MAP;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using static AGVSystemCommonNet6.MAP.PathFinder;

namespace VMSystem.Dispatch
{
    public class VehicleExecuteOrderCostCalculator
    {
        public double GetCostWhenOrderAdd(AGV.IAGV agv, AGVSystemCommonNet6.AGVDispatch.clsTaskDto taskDto)
        {
            if (taskDto.Action != AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry)
                return 1;

            List<clsTaskDto> taskSnapshot = agv.taskDispatchModule.TasksByPriority.Where(tk => tk.State == AGVSystemCommonNet6.AGVDispatch.Messages.TASK_RUN_STATUS.WAIT
                                                                                                && tk.Action == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry)
                                                                                  .ToList();

            //將新訂單嘗試加入然後重新依照權重排序
            taskSnapshot.Add(taskDto);
            taskSnapshot = taskSnapshot.OrderByDescending(tk => tk.Priority).ToList();

            //開始計算距離

            MapPoint agvNextStopPt = agv.taskDispatchModule.OrderExecuteState == AGV.clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING ?
                                     agv.CurrentRunningTask().OrderData.To_Station_Tag.GetMapPoint() : agv.currentMapPoint;

            double totalTravelingDistance = 0;
            for (int i = 0; i < taskSnapshot.Count; i++)
            {
                clsTaskDto order = taskSnapshot[i];
                MapPoint sourcePt = order.From_Station_Tag.GetMapPoint();
                MapPoint destPt = order.To_Station_Tag.GetMapPoint();
                if (i == 0)
                {
                    totalTravelingDistance += _GetDistanceOfFromTo(agvNextStopPt, sourcePt); //AGV當前位置到第一個柱列任務的移動距離
                }


                totalTravelingDistance += _GetDistanceOfFromTo(sourcePt, destPt);

                if (i != 0 && i < taskSnapshot.Count - 2)
                {
                    //這筆訂單結束後，走到下一筆訂單的距離

                    clsTaskDto nextOrder = taskSnapshot[i];
                    MapPoint nextOrderSourcePt = order.From_Station_Tag.GetMapPoint();
                    totalTravelingDistance += _GetDistanceOfFromTo(destPt, nextOrderSourcePt);

                }
                double _GetDistanceOfFromTo(MapPoint from, MapPoint to)
                {
                    PathFinder pathFinder = new PathFinder();
                    clsPathInfo pathInfo = pathFinder.FindShortestPath(from.TagNumber, to.TagNumber, new PathFinder.PathFinderOption
                    {
                        Algorithm = TrafficControlCenter.TrafficControlParameters.Navigation.PathPlanAlgorithm,
                        Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE,
                        OnlyNormalPoint = false,
                    });
                    double _distance = pathInfo.total_travel_distance;
                    return _distance == double.MaxValue ? 9999999 : _distance;
                }
            }
            return totalTravelingDistance;
        }
    }
}
