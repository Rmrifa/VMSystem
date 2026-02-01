using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Notify;
using NLog;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.PathFinder;

namespace VMSystem.Dispatch.QueueingOrder
{
    public class VehicleQueueingOrderMonitor
    {
        internal Logger logger;
        CancellationTokenSource stopMonitorCts;
        public void StartMonitoring()
        {
            stopMonitorCts = new CancellationTokenSource();

            Task.Run(async () =>
            {
                logger?.Info($"Vehicle Queueing Order Monitor Process Started");

                while (!stopMonitorCts.IsCancellationRequested)
                {

                    foreach (var vehicle in VMSManager.AllAGV)
                    {
                        try
                        {

                            IReadOnlyList<clsTaskDto> queueingOrders = vehicle.taskDispatchModule.taskList.Where(order => order.State == TASK_RUN_STATUS.WAIT)
                                                                                                        .Where(order => (order.Action == ACTION_TYPE.Carry && order.From_Station != vehicle.Name) || order.Action == ACTION_TYPE.Unload)
                                                                                                        .Where(order => order.IsWaitVehicleExecuteOverDue(order.IsHighestPriorityTask ? 5 : 15))
                                                                                                        .ToList();

                            foreach (var queueingOrder in queueingOrders)
                            {
                                NotifyServiceHelper.SUCCESS($"{vehicle.Name}搬送任務-{queueingOrder.TaskName}因未執行已持續一段時間，將重新指派給更優的車輛");

                                string betterVehicleName = GetBetterVehicleToTransferOrder(queueingOrder, vehicle);
                                clsTaskDto orderCloned = queueingOrder.Clone();
                                orderCloned.DesignatedAGVName = betterVehicleName;
                                orderCloned.TransferFromVehicleName = string.IsNullOrEmpty(betterVehicleName) ? "" : vehicle.Name;
                                //queueingOrder.VehicleRecieveTime = string.IsNullOrEmpty(betterVehicleName) ? DateTime.MaxValue : DateTime.Now;
                                DBDataService.OperationResult databaseModifyresult = await AGVSSerivces.DATABASE.ModifyTaskDto(orderCloned);
                                if (databaseModifyresult.IsSuccess)
                                {
                                    logger?.Info($"Assign Vehicle of Order-{orderCloned.TaskName} in [{vehicle.Name}] task queue already changed to {betterVehicleName}");
                                    _ = Task.Delay(500).ContinueWith(async t =>
                                    {
                                        vehicle.taskDispatchModule.taskList.Remove(queueingOrder);
                                    });
                                }
                                else
                                {
                                    //await vehicle.taskDispatchModule.TryAppendTasksToQueue(new List<clsTaskDto>() { queueingOrder });
                                    logger?.Warn($"Order-{queueingOrder.TaskName} in [{vehicle.Name}] task queue changed assign vehicle fail, Restore To Queue");
                                }

                            }
                        }
                        catch (Exception ex)
                        {
                            logger?.Error(ex);
                        }
                    }

                    try
                    {

                        await Task.Delay(TimeSpan.FromSeconds(1), stopMonitorCts.Token); // 每 10 秒掃描一次
                    }
                    catch (TaskCanceledException)
                    {
                        logger?.Info($"Vehicle Queueing Order Monitor Process Stop: Maintain Mode");
                        break;
                    }
                    catch (Exception ex)
                    {
                        logger?.Info($"Vehicle Queueing Order Monitor Process Stop: Exception_{ex.Message}");
                        break;
                    }
                }
            });
        }

        public void StopMonitor()
        {
            stopMonitorCts?.Cancel();
        }
        /// <summary>
        /// 取得更優的直行車輛，若返回是空白，則在車輛中心會自動選車
        /// </summary>
        /// <param name="queueingOrder">等待轉移任務</param>
        /// <param name="orderOwnVehicle">原任務傭有者</param>
        /// <returns></returns>
        private string GetBetterVehicleToTransferOrder(clsTaskDto queueingOrder, IAGV orderOwnVehicle)
        {
            List<IAGV> otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(orderOwnVehicle)
                                                        .Where(vehicle => vehicle.model == orderOwnVehicle.model)
                                                        .Where(vehicle => vehicle.online_state == AGVSystemCommonNet6.clsEnums.ONLINE_STATE.ONLINE)
                                                        .Where(vehicle => vehicle.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN)
                                                        .ToList();
            //使用排序, 權重->無任務->充電任務->->距離訂單起點
            IAGV? betterVehicle = otherVehicles.OrderByDescending(vehicle => CalculateOrderExecutableWeightOfVehicle(vehicle, queueingOrder)).FirstOrDefault();
            return betterVehicle == null ? "" : betterVehicle.Name;
        }

        private double CalculateOrderExecutableWeightOfVehicle(IAGV vehicle, clsTaskDto queueingOrder)
        {
            //MapPoint sourcePt = StaMap.GetPointByTagNumber(queueingOrder.From_Station_Tag);
            //MapPoint vechicleCurrentPT = vehicle.currentMapPoint;

            PathFinder _pathFinder = new PathFinder();


            double _weight = 1;

            bool isNoOrderRunning = vehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.NO_ORDER;
            _weight *= isNoOrderRunning ? 10000 : 1;


            //bool isChargeOrParkOrderRunning = !isNoOrderRunning && vehicle.CurrentRunningTask()?.ActionType == ACTION_TYPE.Charge || vehicle.CurrentRunningTask()?.ActionType == ACTION_TYPE.Park;

            clsPathInfo moveToSourceEqPathInfo = _pathFinder.FindShortestPath(vehicle.states.Last_Visited_Node, queueingOrder.From_Station_Tag, new PathFinder.PathFinderOption
            {
                Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                OnlyNormalPoint = false,
            });

            double distanceOfMoveToSource = moveToSourceEqPathInfo.total_travel_distance;
            _weight /= distanceOfMoveToSource;

            return _weight;
        }
    }
}
