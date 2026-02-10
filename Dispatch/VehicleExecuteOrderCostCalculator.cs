using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.MAP;
using System.Collections.Concurrent;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.PathFinder;
using static VMSystem.TrafficControl.Parameters.clsTrafficControlParameters;

namespace VMSystem.Dispatch
{
    public class VehicleExecuteOrderCostCalculator
    {// 路径缓存：Key = (fromTag, toTag), Value = (distance, pathPoints)
        private static readonly ConcurrentDictionary<(int fromTag, int toTag), (double distance, List<MapPoint> pathPoints)>
            _pathCache = new ConcurrentDictionary<(int, int), (double, List<MapPoint>)>();

        // 缓存统计（可选，用于监控）
        private static long _cacheHits = 0;
        private static long _cacheMisses = 0;
        CostCalculateWeights weights => TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy.costWeights;
        DynamicWeightAdjustRatio dynamicWeightAdjustRatio => TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy.dynamicWeightAdjustRatio;

        /// <summary>
        /// 任務越多，分流重要性越高 
        /// </summary>
        double currentTaskRatio
        {
            get
            {
                int pendingTaskCount = Math.Max(0, DatabaseCaches.TaskCaches.InCompletedTasks.Count - 1);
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
                int currentActiveVehicleCount = VMSManager.AllAGV.Count(vehicle =>
                    vehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING);
                return Math.Min((double)currentActiveVehicleCount / (double)dynamicWeightAdjustRatio.VEHICLE_COUNT_FOR_FULL_TRAFFIC, 1.0);
            }
        }
        /// <summary>
        /// 完成時間成本權重：高壓時降低，讓系統更傾向分流
        /// </summary>
        double completionTimeConstWeight(IAGV agv)
        {
            // 高壓時降低完成時間權重，最多降低 MAX_COMPLETION_REDUCE 比例
            double reduction = currentTaskRatio * dynamicWeightAdjustRatio.MAX_COMPLETION_REDUCE;
            return weights.completionTimeCostWeight * (1.0 - reduction);
        }

        /// <summary>
        /// 擁堵成本權重：高壓時提高，讓系統更傾向避開熱點
        /// </summary>
        double congestionConstWeight
        {
            get
            {
                // 任務壓力：增加擁堵權重
                double taskPressureIncrease = currentTaskRatio * dynamicWeightAdjustRatio.MAX_CONGESTION_INCREASE;
                // 車輛密度壓力：增加擁堵權重
                double vehiclePressureIncrease = vehicleRatio * dynamicWeightAdjustRatio.MAX_CONGESTION_INCREASE;
                return weights.congestionConstWeight + taskPressureIncrease + vehiclePressureIncrease;
            }
        }
        /// <summary>
        /// 負載成本權重：可選的動態調整
        /// </summary>
        double loadingConstWeight(IAGV agv)
        {
            double load = GetAgvLoadFactor(agv);
            //可選：在高壓時提高負載權重的重要性
            double pressureMultiplier = 1.0 + (currentTaskRatio * 0.2); // 最多增加20%
            return weights.lodingConstWeight * load * pressureMultiplier;
        }

        double GetAgvLoadFactor(IAGV agv)
        {
            int queue = agv.taskDispatchModule.TasksByPriority.Count;
            return Math.Min((double)queue / (double)dynamicWeightAdjustRatio.TASK_PER_AGV_FULL_LOAD, 1.0);
        }

        // 修改 GetCostCalculateReulst 方法，增加 excludeTaskName 參數
        public IReadOnlyList<(IAGV agv, double cost)> GetCostCalculateReulst(clsTaskDto order, IReadOnlyList<IAGV> cadidates, string? excludeTaskName = null)
        {
            var snapshots = new List<(IAGV agv, double distance, int congestion, double loading)>();

            foreach (var agv in cadidates)
            {
                // ⭐ 傳遞 excludeTaskName 參數，用於任務轉移場景
                Dictionary<int, int> currentTagHeatMap = GetCurrentTagHeatMap(noIncludeAgv: agv, excludeTaskName: excludeTaskName);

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
            IReadOnlyList<(IAGV agv, double cost)> result = GetCostCalculateReulst(order, cadidates);
            return result.Select(v => v.agv).ToList();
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
            var currentRunningTask = agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING
                ? agv.CurrentRunningTask() : null;
            string? currentRunningTaskName = currentRunningTask?.OrderData?.TaskName ?? currentRunningTask?.TaskName;

            if (currentRunningTask != null)
            {
                prev = currentRunningTask.OrderData.To_Station_Tag.GetMapPoint();
                //目前剩餘的
                totalTravelingDistance += _GetDistanceOfFromTo(agv.currentMapPoint, prev);
            }
            foreach (var task in taskSnapshot)
            {
                var to = task.To_Station_Tag.GetMapPoint();
                // ⭐ 若此任務為「當前正在執行的任務」，使用剩餘距離，避免高估原車成本導致被誤判為應換車
                if (!string.IsNullOrEmpty(currentRunningTaskName) && task.TaskName == currentRunningTaskName)
                {
                    totalTravelingDistance += GetRemainDistanceOfCurrnetOrder(agv);
                    prev = to;
                    continue;
                }
                var from = task.From_Station_Tag.GetMapPoint();
                totalTravelingDistance += _GetDistanceOfFromTo(prev, from); // 前一點到任務起點
                totalTravelingDistance += _GetDistanceOfFromTo(from, to);   // 任務本身距離
                prev = to; // 更新前一點
            }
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
            double loadingCost = (double)agv.taskDispatchModule.TasksByPriority.Count() +
                                        (agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING &&
                                         agv.CurrentRunningTask().OrderData.Action == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry ?
                                         1 : 0);
            #endregion


            return (totalTravelingDistance, congestionCost, loadingCost);
        }

        private double GetRemainDistanceOfCurrnetOrder(IAGV agv)
        {
            double distance = 0;
            bool isGoToDestinNow = agv.IsAGVHasCargoOrHasCargoID(out _);
            var order = agv.CurrentRunningTask().OrderData;
            if (string.IsNullOrEmpty(order.TaskName))
                return 0;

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
        /// 取得當前執行中任務的「剩餘路徑」經過的 MapPoint（用於擁堵成本計算）。
        /// 若該任務正在執行，用當前位置到目的地的路徑；否則回傳空集合。
        /// </summary>
        private List<MapPoint> GetRemainingPathPointsOfCurrentOrder(IAGV agv)
        {
            if (agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                return new List<MapPoint>();
            var currentTask = agv.CurrentRunningTask();
            if (currentTask == null || string.IsNullOrEmpty(currentTask.TaskName))
                return new List<MapPoint>();

            var order = currentTask.OrderData;
            var sourcePt = order.From_Station_Tag.GetMapPoint();
            var destinPt = order.To_Station_Tag.GetMapPoint();
            bool isGoToDestinNow = agv.IsAGVHasCargoOrHasCargoID(out _);
            var path = new List<MapPoint>();

            if (isGoToDestinNow)
            {
                if (destinPt.TagNumber != -1)
                {
                    _GetDistanceOfFromTo(agv.currentMapPoint, destinPt, out List<MapPoint> pts);
                    path.AddRange(pts);
                }
            }
            else
            {
                if (sourcePt.TagNumber != -1)
                {
                    _GetDistanceOfFromTo(agv.currentMapPoint, sourcePt, out List<MapPoint> toSource);
                    path.AddRange(toSource);
                }
                if (sourcePt.TagNumber != -1 && destinPt.TagNumber != -1)
                {
                    _GetDistanceOfFromTo(sourcePt, destinPt, out List<MapPoint> toDest);
                    path.AddRange(toDest);
                }
            }
            return path;
        }

        /// <summary>
        /// 給定任務集合(已排序)，返回所有軌跡。
        /// 若某任務為該車「當前正在執行的任務」，使用剩餘路徑點，使擁堵成本與實際一致。
        /// </summary>
        List<MapPoint> GetFullTrajectoryPointOfOrdersSorted(IAGV agv, IEnumerable<clsTaskDto> orders)
        {
            var path = new List<MapPoint>();
            string? currentRunningTaskName = null;
            if (agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
            {
                var crt = agv.CurrentRunningTask();
                currentRunningTaskName = crt?.OrderData?.TaskName ?? crt?.TaskName;
            }
            foreach (var order in orders)
            {
                if (!string.IsNullOrEmpty(currentRunningTaskName) && order.TaskName == currentRunningTaskName)
                    path.AddRange(GetRemainingPathPointsOfCurrentOrder(agv));
                else
                {
                    _GetDistanceOfFromTo(order, out List<MapPoint> points);
                    path.AddRange(points);
                }
            }
            return path;
        }
        /// <summary>
        /// 獲取當前 Tag 熱區圖
        /// </summary>
        /// <param name="noIncludeAgv">排除的車輛（評估該車輛時排除自己）</param>
        /// <param name="excludeTaskName">排除的任務名稱（用於任務轉移場景，排除即將轉移的任務）</param>
        /// <returns>Tag 熱區圖，Key 為 TagNumber，Value 為經過該 Tag 的車輛數量</returns>
        private Dictionary<int, int> GetCurrentTagHeatMap(IAGV noIncludeAgv, string? excludeTaskName = null)
        {
            Dictionary<int, int> heatMap = new();

            foreach (var vehicle in VMSManager.AllAGV.FilterOutAGVFromCollection(noIncludeAgv))
            {
                HashSet<int> visitedTags = new();   // ⭐ 每台車去重

                // 1. 正在執行的任務：從當前位置到目的地的完整路徑
                if (vehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                {
                    var currentTask = vehicle.CurrentRunningTask();
                    if (currentTask != null && !string.IsNullOrEmpty(currentTask.TaskName))
                    {
                        // ⭐ 如果是任務轉移場景，排除即將轉移的任務
                        if (!string.IsNullOrEmpty(excludeTaskName) && currentTask.TaskName == excludeTaskName)
                        {
                            // 跳過這個任務，不計算其路徑
                            // 因為這個任務即將轉移給其他車輛
                        }
                        else
                        {
                            // 獲取從當前位置到任務目的地的完整路徑
                            var currentTaskOrder = currentTask.OrderData;
                            MapPoint currentPos = vehicle.currentMapPoint;
                            MapPoint destPoint = currentTaskOrder.To_Station_Tag.GetMapPoint();

                            _GetDistanceOfFromTo(currentPos, destPoint, out List<MapPoint> currentTaskPath);
                            foreach (var p in currentTaskPath)
                                visitedTags.Add(p.TagNumber);
                        }
                    }
                }
                else
                {
                    // 如果沒有正在執行的任務，使用 NextNavigtionPoints（可能是預設路徑）
                    foreach (var p in vehicle.NavigationState.NextNavigtionPoints)
                        visitedTags.Add(p.TagNumber);
                }

                // 2. 任務佇列中等待執行的任務：計算每個任務的完整路徑
                foreach (var order in vehicle.taskDispatchModule.TasksByPriority)
                {
                    // ⭐ 如果是任務轉移場景，排除即將轉移的任務
                    if (!string.IsNullOrEmpty(excludeTaskName) && order.TaskName == excludeTaskName)
                    {
                        continue; // 跳過這個任務
                    }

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

            // ⭐ 任務轉移場景的特殊處理
            // 如果原車輛（noIncludeAgv）正在執行要轉移的任務，我們需要考慮：
            // 1. 如果任務轉移成功，原車輛將不再執行這個任務
            // 2. 但原車輛可能還有其他任務在隊列中
            // 這裡我們已經通過 excludeTaskName 排除了要轉移的任務，所以不需要額外處理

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
                if (from.TagNumber == -1 || from.TagNumber == to.TagNumber)
                {
                    potins = Array.Empty<MapPoint>().ToList();
                    return 0;
                }

                // 检查缓存
                var cacheKey = (from.TagNumber, to.TagNumber);
                if (_pathCache.TryGetValue(cacheKey, out var cachedResult))
                {
                    Interlocked.Increment(ref _cacheHits);
                    potins = cachedResult.pathPoints.ToList(); // 创建副本，避免外部修改影响缓存
                    return cachedResult.distance;
                }

                // 缓存未命中，计算路径
                Interlocked.Increment(ref _cacheMisses);

                PathFinder pathFinder = new PathFinder();
                clsPathInfo pathInfo = pathFinder.FindShortestPath(from.TagNumber, to.TagNumber, new PathFinder.PathFinderOption
                {
                    Algorithm = PathFinderOption.ALGORITHM.Dijsktra,
                    Strategy = PathFinder.PathFinderOption.STRATEGY.SHORST_DISTANCE,
                    OnlyNormalPoint = false,
                });

                List<MapPoint> pathPoints = pathInfo.stations?.ToList() ?? new List<MapPoint>();
                double distance = pathInfo.total_travel_distance == double.MaxValue ? 9999999 : pathInfo.total_travel_distance;

                // 存入缓存
                _pathCache.TryAdd(cacheKey, (distance, pathPoints));

                potins = pathPoints.ToList(); // 返回副本
                return distance;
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

        /// <summary>
        /// 清除路径缓存（当地图发生变化时调用）
        /// </summary>
        public static void ClearPathCache()
        {
            _pathCache.Clear();
            Interlocked.Exchange(ref _cacheHits, 0);
            Interlocked.Exchange(ref _cacheMisses, 0);
        }

        /// <summary>
        /// 获取缓存统计信息
        /// </summary>
        public static (long hits, long misses, double hitRate, int cacheSize) GetCacheStatistics()
        {
            long hits = Interlocked.Read(ref _cacheHits);
            long misses = Interlocked.Read(ref _cacheMisses);
            long total = hits + misses;
            double hitRate = total > 0 ? (double)hits / total : 0;
            return (hits, misses, hitRate, _pathCache.Count);
        }
    }
}
