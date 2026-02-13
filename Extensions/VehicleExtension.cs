using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Equipment.AGV;
using AGVSystemCommonNet6.MAP;
using Microsoft.AspNetCore.SignalR;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Extensions;
using VMSystem.Services;
using VMSystem.ViewModels;
using VMSystem.VMS;
using static VMSystem.AGV.TaskDispatch.OrderHandler.OrderTransferSpace.OrderTransfer;

namespace VMSystem.Extensions
{
    public static class VehicleExtension
    {
        internal static IHubContext<FrontEndDataHub> frontendHubContext;

        private static Dictionary<IAGV, List<VehicleAbnormalNotificationArgs>> vehicleNotificatingsMap = new Dictionary<IAGV, List<VehicleAbnormalNotificationArgs>>();

        public static bool AnyIDExist(this string[] cstIDSet)
        {
            return (cstIDSet == null || !cstIDSet.Any() || cstIDSet.All(id => string.IsNullOrEmpty(id))) ? false : true;
        }
        public static bool IsCargoExistAndCarrierIDExist(this IAGV vehicle)
        {
            return vehicle.states.Cargo_Status == 1 && vehicle.states.CSTID.Any() && !vehicle.states.CSTID.All(id => string.IsNullOrEmpty(id));
        }

        /// <summary>
        /// 取得被設定為不可停車的Tag Numbers
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static IReadOnlyList<int> GetCanNotReachTags(this IAGV vehicle)
        {
            return vehicle.model == clsEnums.AGV_TYPE.SUBMERGED_SHIELD ?
                                                 StaMap.Map.TagForbiddenForSubMarineAGV : StaMap.Map.TagForbiddenForForkAGV;
        }

        /// <summary>
        /// 取得被設定為不可停車的地圖點位
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static List<MapPoint> GetCanNotReachMapPoints(this IAGV vehicle)
        {
            return vehicle.GetCanNotReachTags().Select(tag => StaMap.GetPointByTagNumber(tag)).ToList();
        }

        /// <summary>
        /// 車輛是否在執行搬運任務且狀態為駛向來源設備
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static bool IsTravalingToSourceWhenExecutingTransferOrder(this IAGV vehicle)
        {
            if (vehicle.IsExecutingOrder(out TaskBase currentRunningTask))
                return currentRunningTask.OrderData.Action == ACTION_TYPE.Carry && currentRunningTask.Stage == VehicleMovementStage.Traveling_To_Source;
            else
                return false;
        }
        /// <summary>
        /// 車輛是否在執行搬運任務且狀態為駛向終點
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static bool IsTravalingToDestineWhenExecutingTransferOrder(this IAGV vehicle)
        {
            if (vehicle.IsExecutingOrder(out TaskBase currentRunningTask))
                return currentRunningTask.OrderData.Action == ACTION_TYPE.Carry && currentRunningTask.Stage == VehicleMovementStage.Traveling_To_Destine;
            else
                return false;
        }
        /// <summary>
        /// 車輛是否在執行搬運任務且狀態為在[起點]設備工作中(取放貨)
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static bool IsWorkingAtSourceEQWhenExecutingTransferOrder(this IAGV vehicle)
        {
            if (vehicle.IsExecutingOrder(out TaskBase currentRunningTask))
                return currentRunningTask.OrderData.Action == ACTION_TYPE.Carry && currentRunningTask.Stage == VehicleMovementStage.WorkingAtSource;
            else
                return false;
        }
        /// <summary>
        /// 車輛是否在執行搬運任務且狀態為在[終點]設備工作中(取放貨)
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static bool IsWorkingAtDestineEQWhenExecutingTransferOrder(this IAGV vehicle)
        {
            if (vehicle.IsExecutingOrder(out TaskBase currentRunningTask))
                return currentRunningTask.OrderData.Action == ACTION_TYPE.Carry && currentRunningTask.Stage == VehicleMovementStage.WorkingAtDestination;
            else
                return false;
        }


        /// <summary>
        /// 車輛是否在執行搬運任務且狀態為在[終點]設備工作中(取放貨)
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static bool IsLeavingFromChargeStationWhenExecutingTransferOrder(this IAGV vehicle)
        {
            if (vehicle.IsExecutingOrder(out TaskBase currentRunningTask))
                return currentRunningTask.OrderData.Action == ACTION_TYPE.Carry && currentRunningTask.Stage == VehicleMovementStage.LeaveFrom_ChargeStation;
            else
                return false;
        }

        /// <summary>
        /// 取得距離當前子任務終點的距離
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static double GetDistanceToDestine(this IAGV vehicle)
        {
            if (!vehicle.IsExecutingOrder(out TaskBase currentTask))
                return -1;

            MapPoint destineMapPoint = StaMap.GetPointByTagNumber(currentTask.DestineTag);
            if (destineMapPoint == null)
                return -1;

            return destineMapPoint.CalculateDistance(vehicle.states.Coordination);
        }

        public static bool IsExecutingOrder(this IAGV vehicle, out TaskBase currentTask)
        {
            currentTask = null;
            if (vehicle == null)
                return false;
            currentTask = vehicle.CurrentRunningTask();
            if (currentTask == null)
                return false;
            return vehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;
        }


        public static bool TryGetNextOrder(this IAGV agv, string currentTaskID, out clsTaskDto nextOrder)
        {
            nextOrder = null;
            if (agv == null)
                return false;
            nextOrder = agv.taskDispatchModule.taskList.OrderBy(order => order.RecieveTime)
                                                        .FirstOrDefault(order => order.TaskName != currentTaskID && order.State == TASK_RUN_STATUS.WAIT);
            return nextOrder != null;
        }


        public static double GetMoveToDistance(this IAGV agv, int tag)
        {
            return agv.currentMapPoint.GetMoveToDistance(tag);
        }

        public static bool IsWaitingLeaveWorkstationNow(this IAGV agv)
        {
            bool _isAgvWaitingForLeaveWorkStation = agv.currentMapPoint?.StationType != MapPoint.STATION_TYPE.Normal && agv.NavigationState.IsWaitingForLeaveWorkStation;
            return _isAgvWaitingForLeaveWorkStation;
        }

        public static List<MapPoint> GetRegistedPoints(this IAGV agv)
        {
            return StaMap.GetAllRegistedPointsByName(agv.Name);
        }

        public static async Task<string> SendNotification(this IAGV vehicle, string message, string title = default, string type = "error")
        {
            if (frontendHubContext == null)
                return "";

            VehicleAbnormalNotificationArgs notificationVm = new VehicleAbnormalNotificationArgs
            {
                vehicleName = vehicle.Name,
                title = title,
                message = message,
                type = type
            };

            if (!vehicleNotificatingsMap.ContainsKey(vehicle))
            {
                vehicleNotificatingsMap.Add(vehicle, new List<VehicleAbnormalNotificationArgs>());
            }
            if (!vehicleNotificatingsMap[vehicle].Any(vm => vm.key == notificationVm.key))
            {
                vehicleNotificatingsMap[vehicle].Add(notificationVm);
            }
            try
            {
                await frontendHubContext.Clients.All.SendAsync("vehicle-notification", notificationVm);
            }
            catch (Exception ex)
            {
                // Log the exception or handle it as needed
                Console.WriteLine($"Error sending notification: {ex.Message}");
            }


            return notificationVm.key;

        }

        public static async Task CloseNotification(this IAGV vehicle, string key)
        {
            if (frontendHubContext == null)
                return;

            try
            {

                if (vehicleNotificatingsMap.TryGetValue(vehicle, out List<VehicleAbnormalNotificationArgs> notifications))
                {
                    notifications.RemoveAll(vm => vm.key == key);
                }

                await frontendHubContext.Clients.All.SendAsync("close-vehicle-notification", key);
            }
            catch (Exception ex)
            {
                // Log the exception or handle it as needed
                Console.WriteLine($"Error sending notification: {ex.Message}");
            }

        }

        internal static async Task SendAllVehicleNotClosedNotifications(ISingleClientProxy caller)
        {

            foreach (var item in vehicleNotificatingsMap)
            {
                IAGV _vehicle = item.Key;

                if (_vehicle != null && !_vehicle.connected)
                    continue; // 車輛離線不發送通知

                foreach (var notificationVm in item.Value)
                {
                    caller.SendAsync("vehicle-notification", notificationVm);

                    await Task.Delay(50);
                }
            }
        }

        public static bool IsGoFowardToWorkStationDoLDULDNow(this IAGV? currentConflicToAGV)
        {
            if (currentConflicToAGV == null)
                return false;
            TaskBase? conflicVehicleCurrentTask = currentConflicToAGV.CurrentRunningTask();
            if (conflicVehicleCurrentTask == null)
                return false;

            if (conflicVehicleCurrentTask.OrderData.Action != ACTION_TYPE.None && conflicVehicleCurrentTask.ActionType == ACTION_TYPE.None)
            {
                bool _isAgvToSource = conflicVehicleCurrentTask.Stage == VehicleMovementStage.Traveling_To_Source;
                //非純移動訂單任務過程中的移動 而且已經到達目的地的二次定位點
                var secondaryPtofSource = conflicVehicleCurrentTask.OrderData.From_Station_Tag.GetMapPoint().TargetNormalPoints().GetTagCollection();
                var secondaryPtofDest = conflicVehicleCurrentTask.OrderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().GetTagCollection();

                var currentTag = currentConflicToAGV.currentMapPoint.TagNumber;
                if ( (_isAgvToSource && secondaryPtofSource.Contains(currentTag)) || (!_isAgvToSource && secondaryPtofDest.Contains(currentTag)))
                    return true;

            }
            var loadUnloadingStages = new List<VehicleMovementStage>() {
                VehicleMovementStage.WorkingAtSource,
                VehicleMovementStage.WorkingAtDestination,
                VehicleMovementStage.ParkAtWorkStation,
                VehicleMovementStage.WorkingAtChargeStation
                };
            return loadUnloadingStages.Contains(conflicVehicleCurrentTask.Stage) && conflicVehicleCurrentTask.isGoInToWorkStationNow;
        }

        public static bool IsExecutingSuperHighProrityOrderNow(this IAGV agv)
        {
            if (agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                return false;

            return isFromStationHighPrority() || isToStationHighPrority();

            bool isFromStationHighPrority()
            {
                var fromStationPt = agv.CurrentRunningTask().OrderData.From_Station_Tag.GetMapPoint();
                if (fromStationPt == null)
                    return false;

                return agv.states.Cargo_Status == 0 && fromStationPt.IsHighestPriorityStation;
            }
            bool isToStationHighPrority()
            {
                var toStationPt = agv.CurrentRunningTask().OrderData.To_Station_Tag.GetMapPoint();
                if (toStationPt == null)
                    return false;
                return toStationPt.IsHighestPriorityStation;
            }
        }

        public static int GetWaitingForMeAGVNum(this IAGV me)
        {
            var others = VMSManager.AllAGV.FilterOutAGVFromCollection(me);
            return others.Count(v => v.NavigationState.currentConflicToAGV != null
                                        && v.NavigationState.currentConflicToAGV.Name == me.Name);
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="me"></param>
        /// <returns></returns>
        public static int GetAGVNumAtAnotherSideOfCorridorPath(this IAGV me, MapPath myCorridorPath)
        {
            var _map = StaMap.Map;
            var others = VMSManager.AllAGV.FilterOutAGVFromCollection(me);
            //
            return others.Count(v => v.NavigationState.IsWaitingConflicSolve && v.NavigationState.NextPathOccupyOfEstimatedPath.Any(p => p.EndPoint.GetIndexOfPoint(ref _map) == myCorridorPath.EndPtIndex));
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static bool IsNeedGoThisPath(this IAGV vehicle, MapPath segment)
        {

            if (vehicle.main_state == clsEnums.MAIN_STATUS.DOWN || vehicle.online_state == clsEnums.ONLINE_STATE.OFFLINE ||
                vehicle.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                return false;

            PathFinder pf = new PathFinder();

            var reuslt = pf.FindShortestPath(vehicle.currentMapPoint.TagNumber, vehicle.CurrentRunningTask().DestineTag);
            if (reuslt == null || !reuslt.stations.Any())
                return false;
            Map refMap = StaMap.Map;
            return reuslt.stations.ContainsPath(ref refMap, segment);
            //
        }
    }
}
