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
        CostCalculateWeights weights => TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy.costWeights;
        DynamicWeightAdjustRatio dynamicWeightAdjustRatio => TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy.dynamicWeightAdjustRatio;

        /// <summary>
        /// 任務越多，分流重要性越高 
        /// </summary>
        double currentTaskRatio
        {
            get
            {
                int pendingTaskCount = DatabaseCaches.TaskCaches.InCompletedTasks.Count - 1; //減去目前正在評估的這筆訂單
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
        double completionTimeConstWeight(IAGV agv)
        {
            //double load = GetAgvLoadFactor(agv);
            //return weights.completionTimeCostWeight * (1 + load);
            //return weights.completionTimeCostWeight * (1 - currentTaskRatio * dynamicWeightAdjustRatio.MAX_COMPLETION_REDUCE); ;
            return weights.completionTimeCostWeight;
        }
        double congestionConstWeight
        {
            get
            {
                return weights.congestionConstWeight + currentTaskRatio * dynamicWeightAdjustRatio.MAX_COMPLETION_REDUCE + vehicleRatio * dynamicWeightAdjustRatio.MAX_CONGESTION_INCREASE;
            }
        }
        double loadingConstWeight(IAGV agv)
        {
            double load = GetAgvLoadFactor(agv);
            return weights.lodingConstWeight * load;
        }

        double GetAgvLoadFactor(IAGV agv)
        {
            int queue = agv.taskDispatchModule.TasksByPriority.Count;
            return Math.Min((double)queue / (double)dynamicWeightAdjustRatio.TASK_PER_AGV_FULL_LOAD, 1.0);
        }

        public IReadOnlyList<(IAGV agv, double cost)> GetCostCalculateReulst(clsTaskDto order, IReadOnlyList<IAGV> cadidates)
        {
            var snapshots = new List<(IAGV agv, double distance, int congestion, double loading)>();

            foreach (var agv in cadidates)
            {
                Dictionary<int, int> currentTagHeatMap = GetCurrentTagHeatMap(noIncludeAgv: agv);

                (double totalTravelingDistanceCost, int congestionCost, double loadingCost) = GetCostWhenOrderAdd(currentTagHeatMap, agv, order);

                snapshots.Add((agv, totalTravelingDistanceCost, congestionCost, loadingCost));
            }


            // 3️⃣ Normalize
            double distNormBase = snapshots.Max(s => s.distance);
            double congNormBase = snapshots.Max(s => s.congestion);
            double loadNormBase = snapshots.Max(s => s.loading);


            Dictionary<IAGV, double> costSorted = snapshots.ToDictionary(s => s.agv, s =>
            {
                double normDist = distNormBase == 0 ? 0 : s.distance / distNormBase;
                double normCong = congNormBase == 0 ? 0 : s.congestion / congNormBase;
                double normLoading = loadNormBase == 0 ? 0 : s.loading / loadNormBase;

                double cost = completionTimeConstWeight(s.agv) * normDist +
                              congestionConstWeight * normCong +
                              loadingConstWeight(s.agv) * normLoading;
                return cost;
            }).OrderBy(p => p.Value).ToDictionary(p => p.Key, p => p.Value);

            var agvList = costSorted.Select(p => (p.Key, p.Value))
                                    .ToList();
            return agvList;
        }
        /// <summary>
        /// 越前面成本越低
        /// </summary>
        /// <param name="order"></param>
        /// <param name="cadidates"></param>
        /// <returns></returns>
        public IReadOnlyList<IAGV> GetAGVSortByCost(clsTaskDto order, IReadOnlyList<IAGV> cadidates)
        {
            IReadOnlyList<(IAGV agv, double cost)> result = GetCostCalculateReulst(order,cadidates);
            return result.Select(v=>v.agv).ToList();
        }

        public IAGV GetBestAGV(clsTaskDto order, IReadOnlyList<IAGV> cadidates)
        {
            var agvList = GetAGVSortByCost(order, cadidates);
            return agvList.FirstOrDefault();
        }

        public (double totalTravelingDistanceCost, int congestionCost, double loadingCost) GetCostWhenOrderAdd(Dictionary<int, int> tagHeatMap, AGV.IAGV agv, AGVSystemCommonNet6.AGVDispatch.clsTaskDto taskDto)
        {

            if (taskDto.Action != AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry)
                return (1, 1, 1);

            List<clsTaskDto> taskSnapshot = agv.taskDispatchModule.TasksByPriority.Where(tk => tk.State == AGVSystemCommonNet6.AGVDispatch.Messages.TASK_RUN_STATUS.WAIT
                                                                                                && tk.Action == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry)
                                                                                  .ToList();

            //將新訂單嘗試加入然後重新依照權重排序
            taskSnapshot.Add(taskDto);
            taskSnapshot = taskSnapshot.OrderByDescending(tk => tk.Priority)
                                       .ThenBy(tk => tk.RecieveTime)
                                       .ToList();

            var candidatePath = GetFullTrajectoryPointOfOrdersSorted(agv, taskSnapshot);

            #region Distance Cost Calculate(等同於完成時間成本)

            // ⭐ 用完整軌跡計算真實距離（取代分段最短）

            double totalTravelingDistance = 0;
            MapPoint prev = agv.currentMapPoint; // 從 AGV 當前位置開始

            foreach (var task in taskSnapshot)
            {
                var from = task.From_Station_Tag.GetMapPoint();
                var to = task.To_Station_Tag.GetMapPoint();

                totalTravelingDistance += _GetDistanceOfFromTo(prev, from); // 前一點到任務起點
                totalTravelingDistance += _GetDistanceOfFromTo(from, to);   // 任務本身距離

                prev = to; // 更新前一點
            }
            #region legacy code
            //bool isAgvExecutingOrderNow = agv.taskDispatchModule.OrderExecuteState == AGV.clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;

            //double remainDistanceOfCurrentOrder = isAgvExecutingOrderNow ? GetRemainDistanceOfCurrnetOrder(agv) : 0;

            ////開始計算距離
            //MapPoint agvNextStopPt = agv.taskDispatchModule.OrderExecuteState == AGV.clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING ?
            //                         agv.CurrentRunningTask().OrderData.To_Station_Tag.GetMapPoint() : agv.currentMapPoint;

            //double totalTravelingDistance = remainDistanceOfCurrentOrder;
            //for (int i = 0; i < taskSnapshot.Count; i++)
            //{
            //    clsTaskDto order = taskSnapshot[i];
            //    MapPoint sourcePt = order.From_Station_Tag.GetMapPoint();
            //    MapPoint destPt = order.To_Station_Tag.GetMapPoint();

            //    if (agv.CurrentRunningTask().OrderData.TaskName == taskDto.TaskName)
            //    {
            //        continue;
            //    }
            //    if (i == 0)
            //    {
            //        totalTravelingDistance += _GetDistanceOfFromTo(agvNextStopPt, sourcePt); //AGV當前位置到第一個柱列任務的移動距離
            //    }


            //    totalTravelingDistance += _GetDistanceOfFromTo(sourcePt, destPt);

            //    if (i != 0 && i < taskSnapshot.Count - 2)
            //    {
            //        //這筆訂單結束後，走到下一筆訂單的距離

            //        clsTaskDto nextOrder = taskSnapshot[i];
            //        MapPoint nextOrderSourcePt = nextOrder.From_Station_Tag.GetMapPoint();
            //        totalTravelingDistance += _GetDistanceOfFromTo(destPt, nextOrderSourcePt);

            //    }
            //}
            #endregion

            #endregion

            #region Congestion Cost 

            int congestionCost = 0;
            // ⭐ 每台車對同一 Tag 只計一次
            HashSet<int> uniqueTags = new(candidatePath.Select(p => p.TagNumber));
            foreach (var tag in uniqueTags)
            {
                int before = tagHeatMap.GetValueOrDefault(tag, 0);
                // Heat Delta (平方懲罰)
                congestionCost += (before + 1) * (before + 1) - before * before;
            }

            //foreach (var p in candidatePath)
            //{
            //    congestionCost += tagHeatMap.GetValueOrDefault(p.TagNumber, 0);
            //}
            #endregion

            #region Loading Cost Calculate
            double loadingCost = (double)agv.taskDispatchModule.TasksByPriority.Count();
            #endregion


            return (totalTravelingDistance, congestionCost, loadingCost);
        }

        private double GetRemainDistanceOfCurrnetOrder(IAGV agv)
        {
            double distance = 0;
            bool isGoToDestinNow = agv.IsAGVHasCargoOrHasCargoID(out _);
            var order = agv.CurrentRunningTask().OrderData;
            var sourcePt = order.From_Station_Tag.GetMapPoint();
            var destinPt = order.To_Station_Tag.GetMapPoint();
            if (isGoToDestinNow)
            {
                if (destinPt.TagNumber == -1)
                    return 0;
                //當前位置到終點
                distance = _GetDistanceOfFromTo(agv.currentMapPoint, destinPt);
            }
            else
            {
                if (sourcePt.TagNumber == -1)
                    return 0;
                //當前位置到起點 + 起點到終點
                distance = _GetDistanceOfFromTo(agv.currentMapPoint, sourcePt) + _GetDistanceOfFromTo(sourcePt, destinPt);
            }

            return distance;
        }

        /// <summary>
        /// 給定任務集合(已排序)，返回所有軌跡
        /// </summary>
        /// <param name="orders"></param>
        /// <returns></returns>
        List<MapPoint> GetFullTrajectoryPointOfOrdersSorted(IAGV agv, IEnumerable<clsTaskDto> orders)
        {
            //var path = agv.NavigationState.NextNavigtionPoints.ToList();
            var path = new List<MapPoint>();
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
            try
            {
                if (from.TagNumber == to.TagNumber)
                {
                    potins = Array.Empty<MapPoint>().ToList();
                    return 0;
                }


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
            catch (Exception ex)
            {
                potins = Array.Empty<MapPoint>().ToList();
                return 999999;
            }

        }
        double _GetDistanceOfFromTo(MapPoint from, MapPoint to)
        {
            return _GetDistanceOfFromTo(from, to, out _);
        }
    }
}
