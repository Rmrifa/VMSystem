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


                VehicleExecuteOrderCostCalculator costCalculator = new VehicleExecuteOrderCostCalculator();

                bool filter(IAGV _agv)
                {
                    return _agv.main_state != clsEnums.MAIN_STATUS.DOWN &&
                          _agv.online_state == clsEnums.ONLINE_STATE.ONLINE &&
                          _agv.batteryStatus > IAGV.BATTERY_STATUS.LOW &&
                          !_agv.NavigationState.IsWaitingConflicSolve &&
                          (!_agv.options.IsDedicateVehicle || (_agv.options.IsDedicateVehicle && (_agv.options.DedicateServiceStations.Contains(order.From_Station_Tag) || _agv.options.DedicateServiceStations.Contains(order.To_Station_Tag))));
                }
                ;

                //自己的成本:當前位置到來源->終點

                PathFinder pathFinder = new PathFinder();
                var options = new PathFinder.PathFinderOption
                {
                    Algorithm = TrafficControl.TrafficControlCenter.TrafficControlParameters.Navigation.PathPlanAlgorithm,
                    Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE,
                    OnlyNormalPoint = false,
                    VehicleCurrentAngle = orderOwner.states.Coordination.Theta
                };
                var pathToSource = pathFinder.FindShortestPath(orderOwner.currentMapPoint.TagNumber, order.From_Station_Tag, options);
                var pathToDest = pathFinder.FindShortestPath(order.From_Station_Tag, order.To_Station_Tag, options);
                double totalDistance = pathToSource.total_travel_distance + pathToDest.total_travel_distance;

                List<IAGV> candicatesVehicles = OtherVehicles.Where(vehicle => filter(vehicle)).ToList();
                Dictionary<IAGV, double> costMap = candicatesVehicles.ToDictionary(agv => agv, agv => costCalculator.GetCostWhenOrderAdd(agv, this.order));
                costMap.Add(orderOwner, totalDistance);
                costMap = costMap.OrderBy(p => p.Value).ToDictionary(p => p.Key, p => p.Value);


                candicatesVehicles = costMap.Keys.ToList();
                //評估是否有其他車輛當前位置
                double distanceToWorkStationOfOwner = GetTravelDistanceToTargetWorkStation(orderOwner);

                //若當前已註冊到終點(取放貨站點的進入點)) 也結束轉移追蹤

                MapPoint? lastPtRegisted = orderOwner.NavigationState.NextNavigtionPoints.LastOrDefault();
                TaskBase? currentTask = orderOwner.CurrentRunningTask();
                if (lastPtRegisted != null && currentTask != null && lastPtRegisted.TagNumber == currentTask.DestineTag)
                    throw new TaskCanceledException($"因已經註冊到設備進入點(Tag-{currentTask.DestineTag}),拋出TaskCanceledException例外結束訂單轉移追蹤.");

                //if (distanceToWorkStationOfOwner < 3)
                //    throw new TaskCanceledException("因距離目的地剩餘走行距離小於3m,拋出TaskCanceledException例外結束訂單轉移追蹤.");

                //var moreNearToGoalVehicles = OtherVehicles.Where(agv => agv.model == orderOwner.model)
                //                                          .ToDictionary(vehicle => vehicle, vehicle => GetTravelDistanceToTargetWorkStation(vehicle))
                //                                          .OrderBy(kp => kp.Value)
                //                                          .Where(kp => kp.Value < distanceToWorkStationOfOwner) //前往目的地的走行距離比原車輛短
                //                                                                                                //.Where(kp => Math.Abs(kp.Value - distanceToWorkStationOfOwner) >= 5 || Math.Abs(kp.Key.currentMapPoint.CalculateDistance(orderOwner.currentMapPoint)) <= 5) //可節省走行距離超過5公尺 或是兩車距離很近(For 前往充電的車跟前往取貨的車互等時可以透過換任務解掉 dead lock..)
                //                                          .ToDictionary(kp => kp.Key, kp => kp.Value);
                ////過濾出車上無貨且正在IDLE 或 正在執行充電任務訂單的車輛
                //List<KeyValuePair<IAGV, double>> idleOrChargingVehicles = moreNearToGoalVehicles.Where(kp => kp.Key.main_state != clsEnums.MAIN_STATUS.DOWN) //不是當機的車輛
                //                                                                                .Where(kp => !kp.Key.IsAGVHasCargoOrHasCargoID(out string cstID)) //車上無貨的車輛
                //                                                                                .Where(kp => kp.Key.online_state == clsEnums.ONLINE_STATE.ONLINE) //上線中車輛
                //                                                                                .Where(kp => kp.Key.batteryStatus > IAGV.BATTERY_STATUS.LOW) //確認電池狀態
                //                                                                                .Where(kp => !kp.Key.NavigationState.IsWaitingConflicSolve) //剔除等待交管中的車輛
                //                                                                                .Where(kp => IsVehicleNoOtherOrderQueuing(kp.Key)) //除了充電任務以外，是不是有其他非充電任務在執行中
                //                                                                                .Where(kp => IsVehicleNoOrder(kp.Key) || IsVehicleExecutingChargeTask(kp.Key) || IsVehicleLoading(kp.Key)) //執行充電任務中 or 空閒中車輛 or 在執行放貨任務的車
                //                                                                                .Where(kp => !kp.Key.options.IsDedicateVehicle || (kp.Key.options.IsDedicateVehicle && (kp.Key.options.DedicateServiceStations.Contains(order.From_Station_Tag) || kp.Key.options.DedicateServiceStations.Contains(order.To_Station_Tag)))) //是專用車且服務範圍包含此任務起終點 或 不是專用車
                //                                                                                .ToList();
                if (candicatesVehicles.Any())
                    betterVehicle = candicatesVehicles.First();

                betterVehicle = betterVehicle == orderOwner ? null : betterVehicle;

                if (betterVehicle != null)
                {
                    string _distanceEvealuation = string.Join(",", costMap.OrderBy(kp => kp.Key.Name).Select(kp => $"{kp.Key.Name}-{kp.Value}m").ToList());
                    Log($"Better Vehicle Found=>{betterVehicle.Name}.Distances to target workstation of origin order owner:{distanceToWorkStationOfOwner}m|| Distances to target workstation of candicators: {_distanceEvealuation}");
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

    }
}
