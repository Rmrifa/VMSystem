using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.PathFinder;
using static VMSystem.TrafficControl.Parameters.clsTrafficControlParameters;

namespace VMSystem.Dispatch
{
    public class VehicleExecuteOrderCostCalculator
    {
        //double taskRatio = Math.Min(pendingTasksCount / 50.0, 1.0); // 任務越多，分流重要性越高
        //double vehicleRatio = Math.Min(activeVehicleCount / 20.0, 1.0); // 車越多，熱點擁塞越重要
        //weights.completionTimeCostWeight = baseCompletionTimeWeight * (1 - taskRatio * 0.5);
        //weights.congestionConstWeight = baseCongestionWeight + taskRatio * 0.5 + vehicleRatio * 0.3;
        CostCalculateWeights weights => TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy.costWeights;
        DynamicWeightAdjustRatio dynamicWeightAdjustRatio => TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy.dynamicWeightAdjustRatio;

        /// <summary>
        /// 任務越多，分流重要性越高 
        /// </summary>
        double currentTaskRatio
        {
            get
            {
                int pendingTaskCount = DatabaseCaches.TaskCaches.InCompletedTasks.Count;
                return Math.Min((double)pendingTaskCount / (double)dynamicWeightAdjustRatio.TASK_COUNT_FOR_FULL_PRESSURE, 1.0);
            }
        }
        /// <summary>
        ///  車越多，熱點擁塞越重要
        /// </summary>
        double vehicleRatio
        {
            get
            {
                int currentActiveVehicleCount = VMSManager.AllAGV.Count(vehicle => vehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING);
                return Math.Min((double)currentActiveVehicleCount / (double)dynamicWeightAdjustRatio.VEHICLE_COUNT_FOR_FULL_TRAFFIC, 1.0); // 車越多，熱點擁塞越重要
            }
        }
        double completionTimeConstWeight
        {
            get
            {
                return weights.completionTimeCostWeight * (1 - currentTaskRatio * dynamicWeightAdjustRatio.MAX_COMPLETION_REDUCE); ;
            }
        }
        double congestionConstWeight
        {
            //weights.congestionConstWeight = baseCongestionWeight + taskRatio * 0.5 + vehicleRatio * 0.3;

            get
            {
                return weights.congestionConstWeight + currentTaskRatio * dynamicWeightAdjustRatio.MAX_COMPLETION_REDUCE + vehicleRatio * dynamicWeightAdjustRatio.MAX_CONGESTION_INCREASE;
            }
        }
        /// <summary>
        /// 越前面成本越低
        /// </summary>
        /// <param name="order"></param>
        /// <param name="cadidates"></param>
        /// <returns></returns>
        public IReadOnlyList<IAGV> GetAGVSortByCost(clsTaskDto order, IReadOnlyList<IAGV> cadidates)
        {
            var snapshots = new List<(IAGV agv, double distance, int congestion)>();

            foreach (var agv in cadidates)
            {
                Dictionary<int, int> currentTagHeatMap = GetCurrentTagHeatMap(noIncludeAgv: agv);

                (double totalTravelingDistanceCost, int congestionCost) = GetCostWhenOrderAdd(currentTagHeatMap, agv, order);

                snapshots.Add((agv, totalTravelingDistanceCost, congestionCost));
            }


            // 3️⃣ Normalize
            double avgDist = snapshots.Average(s => s.distance);
            double avgCong = snapshots.Average(s => s.congestion);

            List<(IAGV agv, double distance, int congestion)> orded = snapshots.OrderBy(s =>
            {
                double normDist = avgDist == 0 ? 0 : s.distance / avgDist;
                double normCong = avgCong == 0 ? 0 : s.congestion / avgCong;

                double cost = completionTimeConstWeight * normDist +
                              congestionConstWeight * normCong;

                return cost;
            }).ToList();

            var agvList = orded.Select(s => s.agv).ToList();
            return agvList;
        }

        public IAGV GetBestAGV(clsTaskDto order, IReadOnlyList<IAGV> cadidates)
        {
            var agvList = GetAGVSortByCost(order, cadidates);
            return agvList.FirstOrDefault();
        }

        public (double totalTravelingDistanceCost, int congestionCost) GetCostWhenOrderAdd(Dictionary<int, int> tagHeatMap, AGV.IAGV agv, AGVSystemCommonNet6.AGVDispatch.clsTaskDto taskDto)
        {

            if (taskDto.Action != AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry)
                return (1, 1);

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

                if (agv.CurrentRunningTask().OrderData.TaskName == taskDto.TaskName)
                {
                    break;
                }
                if (i == 0)
                {
                    totalTravelingDistance += _GetDistanceOfFromTo(agvNextStopPt, sourcePt); //AGV當前位置到第一個柱列任務的移動距離
                }


                totalTravelingDistance += _GetDistanceOfFromTo(sourcePt, destPt);

                if (i != 0 && i < taskSnapshot.Count - 2)
                {
                    //這筆訂單結束後，走到下一筆訂單的距離

                    clsTaskDto nextOrder = taskSnapshot[i];
                    MapPoint nextOrderSourcePt = nextOrder.From_Station_Tag.GetMapPoint();
                    totalTravelingDistance += _GetDistanceOfFromTo(destPt, nextOrderSourcePt);

                }
            }

            var candidatePath = GetFullTrajectoryPointOfOrdersSorted(agv, taskSnapshot);
            int congestionCost = 0;

            foreach (var p in candidatePath)
            {
                congestionCost += tagHeatMap.GetValueOrDefault(p.TagNumber, 0);
            }


            return (totalTravelingDistance, congestionCost);
        }

        /// <summary>
        /// 給定任務集合(已排序)，返回所有軌跡
        /// </summary>
        /// <param name="orders"></param>
        /// <returns></returns>
        List<MapPoint> GetFullTrajectoryPointOfOrdersSorted(IAGV agv, IEnumerable<clsTaskDto> orders)
        {
            var path = agv.NavigationState.NextNavigtionPoints.ToList();
            List<MapPoint> result = orders.SelectMany(order =>
             {
                 _GetDistanceOfFromTo(order, out List<MapPoint> points);
                 return points;
             }).ToList();
            path.AddRange(result);
            return path;
        }
        private Dictionary<int, int> GetCurrentTagHeatMap(IAGV noIncludeAgv)
        {
            Dictionary<int, int> heatMap = new();

            foreach (var vehicle in VMSManager.AllAGV.FilterOutAGVFromCollection(noIncludeAgv))
            {
                HashSet<int> visitedTags = new();   // ⭐ 每台車去重

                // 目前路徑
                foreach (var p in vehicle.NavigationState.NextNavigtionPoints)
                    visitedTags.Add(p.TagNumber);

                // 任務佇列路徑
                foreach (var order in vehicle.taskDispatchModule.TasksByPriority)
                {
                    _GetDistanceOfFromTo(order, out List<MapPoint> points);

                    foreach (var p in points)
                        visitedTags.Add(p.TagNumber);
                }

                // ⭐ 一台車對 Tag 只 +1 次
                foreach (var tag in visitedTags)
                {
                    if (heatMap.TryGetValue(tag, out int v))
                        heatMap[tag] = v + 1;
                    else
                        heatMap[tag] = 1;
                }
            }

            return heatMap;
        }



        double _GetDistanceOfFromTo(clsTaskDto order, out List<MapPoint> potins)
        {
            MapPoint sourcePt = order.From_Station_Tag.GetMapPoint();
            MapPoint destPt = order.To_Station_Tag.GetMapPoint();
            return _GetDistanceOfFromTo(sourcePt, destPt, out potins);
        }
        double _GetDistanceOfFromTo(MapPoint from, MapPoint to, out List<MapPoint> potins)
        {
            PathFinder pathFinder = new PathFinder();
            clsPathInfo pathInfo = pathFinder.FindShortestPath(from.TagNumber, to.TagNumber, new PathFinder.PathFinderOption
            {
                Algorithm = PathFinderOption.ALGORITHM.Dijsktra,
                Strategy = PathFinder.PathFinderOption.STRATEGY.SHORST_DISTANCE,
                OnlyNormalPoint = false,
            });
            potins = pathInfo.stations;
            double _distance = pathInfo.total_travel_distance;
            return _distance == double.MaxValue ? 9999999 : _distance;
        }
        double _GetDistanceOfFromTo(MapPoint from, MapPoint to)
        {
            return _GetDistanceOfFromTo(from, to, out _);
        }
    }
}
