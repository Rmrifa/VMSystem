using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.GPMRosMessageNet.Messages;
using AGVSystemCommonNet6.MAP;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Dispatch;
using VMSystem.Extensions;
using VMSystem.VMS;

namespace VMSystem.AGV.TaskDispatch.OrderHandler.OrderTransferSpace
{
    public class TransferOrderToOtherVehicleMonitor : OrderTransfer
    {

        /// <summary>
        /// 其他車輛
        /// </summary>
        private List<IAGV> OtherVehicles => VMSManager.AllAGV.FilterOutAGVFromCollection(orderOwner).ToList();
        private readonly MapPoint TargetWorkStationMapPoint;
        private static SemaphoreSlim betterVehicleFindSemaphose = new SemaphoreSlim(1, 1);

        public TransferOrderToOtherVehicleMonitor(IAGV orderOwner, clsTaskDto order, OrderTransferConfiguration configuration, SemaphoreSlim taskTableLocker) : base(orderOwner, order, configuration, taskTableLocker)
        {
            if (order.Action == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry)
                TargetWorkStationMapPoint = StaMap.GetPointByTagNumber(order.From_Station_Tag);
            else
                TargetWorkStationMapPoint = StaMap.GetPointByTagNumber(order.To_Station_Tag);
        }

        public override async Task<(bool found, IAGV? betterVehicle)> TryFindBetterVehicle()
        {
            IAGV? betterVehicle = null;
            try
            {
                await betterVehicleFindSemaphose.WaitAsync();

                Log($"開始查找更好的車輛，任務：{order.TaskName}，原車輛：{orderOwner.Name}");

                // ⭐ 禁止二次轉移：若任務已經被轉移過一次，不再允許換車，避免 A→B→C 且最後由最遠的車執行
                if (order.isVehicleAssignedChanged || !string.IsNullOrEmpty(order.TransferFromVehicleName))
                {
                    Log($"任務已曾轉移過(isVehicleAssignedChanged={order.isVehicleAssignedChanged}, TransferFrom={order.TransferFromVehicleName})，不再考慮二次轉移");
                    return (false, null);
                }

                VehicleExecuteOrderCostCalculator costCalculator = new VehicleExecuteOrderCostCalculator();

                bool filter(IAGV _agv)
                {
                    bool result = _agv.main_state != clsEnums.MAIN_STATUS.DOWN &&
                          _agv.online_state == clsEnums.ONLINE_STATE.ONLINE &&
                          _agv.batteryStatus > IAGV.BATTERY_STATUS.LOW &&
                          !_agv.NavigationState.IsWaitingConflicSolve &&
                          (!_agv.options.IsDedicateVehicle || (_agv.options.IsDedicateVehicle && (_agv.options.DedicateServiceStations.Contains(order.From_Station_Tag) || _agv.options.DedicateServiceStations.Contains(order.To_Station_Tag))));

                    // ⭐ 調試日誌：記錄過濾結果
                    if (!result)
                    {
                        Log($"車輛 {_agv.Name} 被過濾：main_state={_agv.main_state}, online_state={_agv.online_state}, batteryStatus={_agv.batteryStatus}, IsWaitingConflicSolve={_agv.NavigationState.IsWaitingConflicSolve}, IsDedicateVehicle={_agv.options.IsDedicateVehicle}");
                    }

                    return result;
                }

                // ⭐ 確保原車輛也在候選列表中，使用統一的成本計算
                List<IAGV> candidateVehicles = VMSManager.AllAGV
                    .Where(vehicle => filter(vehicle) || vehicle.Name == orderOwner.Name) // 確保包含原車輛
                    .Distinct()
                    .ToList();

                Log($"候選車輛列表：{string.Join(", ", candidateVehicles.Select(v => v.Name))}");

                // ⭐ 使用統一的成本計算方法
                // ⭐ 關鍵修復：排除當前正在轉移的任務，因為：
                // 1. 評估B車成本時，不應該包含A車正在執行的這個任務（因為任務會轉移給B車）
                // 2. 評估A車成本時，也不應該包含這個任務（因為任務會轉移出去）
                // 這樣可以準確評估轉移後的系統狀態，避免高估B車的擁堵成本
                IReadOnlyList<(IAGV agv, double cost)> costCalculateResult =
                    costCalculator.GetCostCalculateReulst(this.order, candidateVehicles, excludeTaskName: this.order.TaskName);

                // ⭐ 調試日誌：記錄所有車輛的成本
                Log($"成本計算結果：");
                foreach (var result in costCalculateResult)
                {
                    Log($"  {result.agv.Name}: {result.cost:F2}");
                }

                // 检查是否已注册到终点
                MapPoint? lastPtRegisted = orderOwner.NavigationState.NextNavigtionPoints.LastOrDefault();
                TaskBase? currentTask = orderOwner.CurrentRunningTask();
                if (lastPtRegisted != null && currentTask != null && lastPtRegisted.TagNumber == currentTask.DestineTag)
                    throw new TaskCanceledException($"因已經註冊到設備進入點(Tag-{currentTask.DestineTag}),拋出TaskCanceledException例外結束訂單轉移追蹤.");

                // ⭐ 安全地查找原車輛的成本
                var currentVehicleCost = costCalculateResult.FirstOrDefault(x => x.agv.Name == orderOwner.Name);
                if (currentVehicleCost.agv == null)
                {
                    // 原車輛不在結果中，可能是狀態異常，不進行轉移
                    return (false, null);
                }

                double currentCost = currentVehicleCost.cost;

                // ⭐ 動態調整轉移閾值
                // 基礎閾值：避免頻繁且低效的轉移
                double transferThreshold = 0.25;

                // 1. 如果系統任務數很少（1-2筆），降低閾值（因為轉移不會影響其他任務）
                int totalPendingTasks = DatabaseCaches.TaskCaches.InCompletedTasks.Count;
                if (totalPendingTasks <= 2)
                {
                    transferThreshold = 0.15; // 降低到15%，更積極地轉移
                    Log($"系統任務數較少({totalPendingTasks}筆)，降低轉移閾值至 {transferThreshold:P0}");
                }

                // 2. 如果原車輛已經執行了部分任務，進一步提高閾值
                bool isTaskPartiallyExecuted = currentTask != null &&
                    currentTask.TaskName == order.TaskName &&
                    currentTask.Stage != VehicleMovementStage.Not_Start_Yet &&
                    currentTask.Stage != VehicleMovementStage.Traveling_To_Source;

                if (isTaskPartiallyExecuted)
                {
                    // 如果任務已經開始執行，需要更大的收益才轉移（避免浪費已執行的部分 + 指派穩定性）
                    // 同時加入滯後邊際，避免因成本浮動在閾值邊界反覆換車
                    if (totalPendingTasks > 2)
                    {
                        transferThreshold = 0.55; // 55%，略高於 50% 以增加穩定性
                    }
                    else
                    {
                        transferThreshold = 0.25; // 任務少時，即使已部分執行，也保持25%
                    }
                    Log($"任務已部分執行，轉移閾值設為 {transferThreshold:P0}");
                }

                // ⭐ 關鍵修復：先不篩選閾值，把所有成本更低的候選都列出來
                // 這樣可以在後續邏輯中根據是否空閒來決定是否轉移
                var betterCandidates = costCalculateResult
                    .Where(x =>
                        x.agv.Name != orderOwner.Name && // 排除原車輛
                        x.cost < currentCost) // 只要成本更低就列入候選
                    .OrderBy(x => x.cost) // 按成本排序
                    .ToList();

                Log($"原車輛 {orderOwner.Name} 成本：{currentCost:F2}");
                Log($"找到 {betterCandidates.Count} 個成本更低的候選車輛：");
                foreach (var candidate in betterCandidates)
                {
                    double costReduction = (currentCost - candidate.cost) / currentCost;
                    Log($"  {candidate.agv.Name}: {candidate.cost:F2} (降低 {costReduction:P1})");
                }

                if (!betterCandidates.Any())
                {
                    Log($"❌ 沒有找到成本更低的候選車輛");
                    return (false, null);
                }

                // ⭐ 評估每個候選車輛，考慮整體系統收益和衝突檢測
                foreach (var candidate in betterCandidates)
                {
                    var candidateVehicle = candidate.agv;

                    // 1️⃣ 檢查並發轉移衝突
                    if (IsTransferConflict(candidateVehicle))
                    {
                        Log($"跳過車輛 {candidateVehicle.Name}：檢測到轉移衝突");
                        continue;
                    }

                    // 2️⃣ 檢查佇列負載
                    int originalVehicleQueueCount = orderOwner.taskDispatchModule.TasksByPriority.Count;
                    int newVehicleQueueCount = candidateVehicle.taskDispatchModule.TasksByPriority.Count;

                    if (newVehicleQueueCount > originalVehicleQueueCount + 2)
                    {
                        Log($"跳過車輛 {candidateVehicle.Name}：佇列過長({newVehicleQueueCount} vs {originalVehicleQueueCount})");
                        continue;
                    }

                    // 3️⃣ 距離門檻：不轉移給「離任務取貨點明顯更遠」的車，避免最後由最遠的車執行
                    double currentDistToTask = GetTravelDistanceToTargetWorkStation(orderOwner);
                    double candidateDistToTask = GetTravelDistanceToTargetWorkStation(candidateVehicle);
                    const double MaxDistanceRatio = 1.25; // 候選車到取貨點距離不得超過原車的 125%
                    if (currentDistToTask < double.MaxValue && candidateDistToTask > currentDistToTask * MaxDistanceRatio)
                    {
                        Log($"跳過車輛 {candidateVehicle.Name}：離任務取貨點過遠({candidateDistToTask:F0} > {currentDistToTask:F0} * {MaxDistanceRatio})");
                        continue;
                    }

                    // 4️⃣ 計算整體系統收益
                    double systemWelfareImprovement = CalculateSystemWelfareImprovement(
                        orderOwner, candidateVehicle, order, currentCost, candidate.cost, costCalculator);

                    // 5️⃣ 決策：單車收益或整體系統收益
                    double costReduction = (currentCost - candidate.cost) / currentCost;
                    bool shouldTransfer = false;
                    string transferReason = "";

                    // ⭐ 特殊場景：如果目標車輛空閒（沒有任務），應該更積極地轉移
                    bool isTargetVehicleIdle = candidateVehicle.taskDispatchModule.TasksByPriority.Count == 0 &&
                                               candidateVehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.NO_ORDER;

                    // ⭐ 如果系統任務很少（1-2筆），且目標車輛空閒，只要成本更低就轉移
                    if (totalPendingTasks <= 2 && isTargetVehicleIdle && costReduction > 0)
                    {
                        shouldTransfer = true;
                        transferReason = $"系統任務少且目標車輛空閒，成本降低 {costReduction:P1}";
                        Log($"✅ 符合轉移條件：系統任務數={totalPendingTasks}, 目標車輛空閒={isTargetVehicleIdle}, 成本降低={costReduction:P1}");
                    }
                    else if (totalPendingTasks <= 2 && isTargetVehicleIdle)
                    {
                        Log($"⚠️ 系統任務少且目標車輛空閒，但成本降低={costReduction:P1} <= 0，不轉移");
                    }
                    else if (totalPendingTasks > 2)
                    {
                        Log($"⚠️ 系統任務數={totalPendingTasks} > 2，需要滿足閾值={transferThreshold:P0}");
                    }
                    else if (!isTargetVehicleIdle)
                    {
                        Log($"⚠️ 目標車輛 {candidateVehicle.Name} 不是空閒狀態：佇列數={candidateVehicle.taskDispatchModule.TasksByPriority.Count}, 狀態={candidateVehicle.taskDispatchModule.OrderExecuteState}");
                    }
                    else if (costReduction >= transferThreshold)
                    {
                        // 單車收益足夠
                        shouldTransfer = true;
                        transferReason = $"單車成本降低 {costReduction:P1}";
                    }
                    else if (isTargetVehicleIdle && costReduction > 0.05)
                    {
                        // ⭐ 如果目標車輛空閒，即使收益不夠閾值，只要有任何收益就轉移
                        // 因為空閒車輛執行任務不會影響其他任務，應該優先使用
                        shouldTransfer = true;
                        transferReason = $"目標車輛空閒，成本降低 {costReduction:P1}";
                    }
                    else if (systemWelfareImprovement > 0.20)
                    {
                        // 整體系統收益明顯（降低閾值到20%，更積極地考慮系統收益）
                        shouldTransfer = true;
                        transferReason = $"整體系統收益 {systemWelfareImprovement:P1}";
                    }
                    else if (isTargetVehicleIdle && systemWelfareImprovement > 0.10)
                    {
                        // ⭐ 如果目標車輛空閒，系統收益閾值進一步降低
                        shouldTransfer = true;
                        transferReason = $"目標車輛空閒，整體系統收益 {systemWelfareImprovement:P1}";
                    }

                    if (shouldTransfer)
                    {
                        betterVehicle = candidateVehicle;
                        Log($"找到更好的車輛 {betterVehicle.Name}，成本從 {currentCost:F2} 降低到 {candidate.cost:F2} ({transferReason})");
                        break; // 選擇第一個符合條件的車輛
                    }
                }

                return (betterVehicle != null, betterVehicle);
            }
            finally
            {
                betterVehicleFindSemaphose.Release();
            }

        }


        private bool IsVehicleNoOtherOrderQueuing(IAGV vehicle)
        {
            return vehicle.taskDispatchModule.taskList.Where(order => !order.IsChargeOrder()).Count() <= 1;
        }

        private bool IsVehicleExecutingChargeTask(IAGV vehicle)
        {
            if (IsVehicleNoOrder(vehicle))
                return false;
            bool isExecutingCharge = vehicle.CurrentRunningTask().OrderData.Action == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Charge;
            if (isExecutingCharge)
            {

            }
            return isExecutingCharge;
        }

        private bool IsVehicleNoOrder(IAGV vehicle)
        {
            return vehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.NO_ORDER;
        }

        private bool IsVehicleLoading(IAGV vehicle)
        {
            if (vehicle.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                return false;
            TaskBase? _currentTask = vehicle.CurrentRunningTask();
            if (_currentTask == null)
                return false;
            return _currentTask.Stage == VehicleMovementStage.WorkingAtDestination;
        }

        private bool IsVehicleExecutingParkOrder(IAGV vehicle)
        {
            return vehicle.IsExecutingOrder(out TaskBase currentTask) && currentTask.OrderData.Action == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Park;
        }

        private double GetTravelDistanceToTargetWorkStation(IAGV vehicle)
        {
            PathFinder _pathFinder = new PathFinder();
            AGVSystemCommonNet6.MAP.PathFinder.clsPathInfo _pathInfo = _pathFinder.FindShortestPath(vehicle.currentMapPoint.TagNumber, TargetWorkStationMapPoint.TagNumber, new PathFinder.PathFinderOption
            {
                Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                Strategy = PathFinder.PathFinderOption.STRATEGY.SHORST_DISTANCE,
                OnlyNormalPoint = false,
            });
            if (_pathInfo == null || _pathInfo.stations.Count == 0)
                return double.MaxValue;
            return _pathInfo.total_travel_distance;
        }

        /// <summary>
        /// 檢查是否存在轉移衝突（避免互相轉移導致衝突）
        /// </summary>
        private bool IsTransferConflict(IAGV targetVehicle)
        {
            // 1. 檢查目標車輛是否正在接收轉移的任務
            var targetVehicleCurrentTask = targetVehicle.CurrentRunningTask();
            if (targetVehicleCurrentTask != null &&
                targetVehicleCurrentTask.OrderData.isVehicleAssignedChanged)
            {
                Log($"目標車輛 {targetVehicle.Name} 正在接收轉移的任務");
                return true;
            }

            // 2. 檢查目標車輛是否也在嘗試轉移任務給原車輛（避免互相轉移）
            bool isTargetVehicleReceivingTransfer = targetVehicle.taskDispatchModule.TasksByPriority
                .Any(t => t.TransferFromVehicleName == orderOwner.Name);

            if (isTargetVehicleReceivingTransfer)
            {
                Log($"目標車輛 {targetVehicle.Name} 正在接收來自 {orderOwner.Name} 的轉移任務");
                return true;
            }

            // 3. 檢查目標車輛是否正在執行來自原車輛的轉移任務
            if (targetVehicleCurrentTask != null &&
                targetVehicleCurrentTask.OrderData.TransferFromVehicleName == orderOwner.Name)
            {
                Log($"目標車輛 {targetVehicle.Name} 正在執行來自 {orderOwner.Name} 的轉移任務");
                return true;
            }

            return false;
        }

        /// <summary>
        /// 計算整體系統收益（轉移後的系統總成本 vs 轉移前的系統總成本）
        /// </summary>
        private double CalculateSystemWelfareImprovement(
            IAGV originalVehicle,
            IAGV newVehicle,
            clsTaskDto order,
            double originalVehicleCost,
            double newVehicleCost,
            VehicleExecuteOrderCostCalculator costCalculator)
        {
            try
            {
                // 計算轉移前的系統總成本
                // 原車輛執行任務A的成本 + 新車輛當前的成本（不包含這個任務）
                double beforeTransferTotalCost = originalVehicleCost;

                // 獲取新車輛當前的成本（不包含這個任務）
                int newVehicleQueueCount = newVehicle.taskDispatchModule.TasksByPriority.Count;
                bool isNewVehicleIdle = newVehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.NO_ORDER;

                double newVehicleBaseCost;
                if (isNewVehicleIdle || newVehicleQueueCount == 0)
                {
                    // ⭐ 如果新車輛空閒，基礎成本為0（或很小的值）
                    newVehicleBaseCost = 0;
                }
                else
                {
                    // 估算：新車輛的基礎成本與佇列長度相關
                    // 使用負載因子來估算
                    newVehicleBaseCost = newVehicleCost / (1.0 + newVehicleQueueCount * 0.1); // 簡化估算
                }
                beforeTransferTotalCost += newVehicleBaseCost;

                // 計算轉移後的系統總成本
                // 原車輛失去任務後的成本 + 新車輛獲得任務後的成本
                double afterTransferTotalCost = 0;

                // 原車輛失去任務後的成本
                // 估算：原車輛失去任務後，佇列減少，成本降低
                int originalVehicleQueueCount = originalVehicle.taskDispatchModule.TasksByPriority.Count;
                if (originalVehicleQueueCount > 1)
                {
                    // 如果原車輛有多個任務，失去一個任務後成本會降低
                    // 估算：成本降低比例 = 1 / 佇列長度
                    double costReductionRatio = 1.0 / originalVehicleQueueCount;
                    double originalVehicleCostAfterTransfer = originalVehicleCost * (1.0 - costReductionRatio * 0.5); // 保守估算
                    afterTransferTotalCost += originalVehicleCostAfterTransfer;
                }
                else
                {
                    // 如果原車輛只有這一個任務，失去後成本接近0（但不會是0，因為還有基礎成本）
                    afterTransferTotalCost += originalVehicleCost * 0.3; // 保留30%的基礎成本
                }

                // 新車輛獲得任務後的成本
                afterTransferTotalCost += newVehicleCost;

                // 計算整體系統收益（成本降低的比例）
                if (beforeTransferTotalCost <= 0)
                    return 0;

                double systemWelfareImprovement = (beforeTransferTotalCost - afterTransferTotalCost) / beforeTransferTotalCost;

                // 限制在合理範圍內
                return Math.Max(0, Math.Min(1.0, systemWelfareImprovement));
            }
            catch (Exception ex)
            {
                Log($"計算整體系統收益時發生錯誤: {ex.Message}");
                return 0;
            }
        }
    }
}
