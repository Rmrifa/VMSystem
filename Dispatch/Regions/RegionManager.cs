using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.Notify;
using NLog;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.ConflicDetection;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.PathFinder.PathFinderOption;
using static VMSystem.AGV.TaskDispatch.Tasks.MoveTaskDynamicPathPlanV2;

namespace VMSystem.Dispatch.Regions
{
    public class RegionManager
    {
        public static Dictionary<MapRegion, clsRegionControlState> RegionsStates { get; set; } = new Dictionary<MapRegion, clsRegionControlState>();
        private static Logger logger;

        public static void Initialze()
        {
            if (RegionsStates.Any())
            {
                foreach (var item in RegionsStates)
                {
                    item.Value.Dispose();
                }
            }
            RegionsStates = StaMap.Map.Regions.ToDictionary(_region => _region, _region => new clsRegionControlState(_region));
        }


        public static IReadOnlyList<MapRegion> GetRegions()
        {
            return StaMap.Map.Regions;
        }

        internal static void RegistRegionToGo(IAGV vehicle, MapPoint finalMapPoint)
        {
            var agvReservedRegions = GetRegions().Where(region => region.ReserveRegionVehicles.Contains(vehicle.Name));
            foreach (var _region in agvReservedRegions)
            {
                _region.ReserveRegionVehicles.Remove(vehicle.Name);
            }
            var regionToGo = finalMapPoint.GetRegion();
            regionToGo.ReserveRegionVehicles.Add(vehicle.Name);
        }



        internal static void UpdateRegion(IAGV vehicle)
        {
            var agvPreviousRegions = GetRegions().Where(region => region.InRegionVehicles.Contains(vehicle.Name));
            foreach (var _region in agvPreviousRegions)
                _region.InRegionVehicles.Remove(vehicle.Name);
            vehicle.currentMapPoint.GetRegion().InRegionVehicles.Add(vehicle.Name);
        }

        internal static bool TryGetRegionMaxCapcity(MapPoint goalPoint, out int MaxVehicleCapacity)
        {
            MaxVehicleCapacity = goalPoint.GetRegion().MaxVehicleCapacity;
            return MaxVehicleCapacity != -1;
        }

        internal static bool TryGetRegionEntryPoints(MapPoint goalPoint, out IEnumerable<MapPoint> entryPoints)
        {
            entryPoints = goalPoint.GetRegion().EnteryTags.Select(tag => StaMap.GetPointByTagNumber(tag));
            return entryPoints.Any();
        }

        internal static bool TryGetRegionLeavePoints(MapPoint goalPoint, out IReadOnlyList<MapPoint> leavePoints)
        {
            leavePoints = goalPoint.GetRegion().LeavingTags.Select(tag => StaMap.GetPointByTagNumber(tag)).ToList();
            return leavePoints.Any();
        }
        internal static IReadOnlyList<MapPoint> GetRegionEntryPoints(MapPoint goalPoint)
        {
            return GetRegionEntryPoints(goalPoint.GetRegion());
        }
        internal static IReadOnlyList<MapPoint> GetRegionEntryPoints(MapRegion nextRegion)
        {
            return nextRegion.EnteryTags.Select(tag => StaMap.GetPointByTagNumber(tag)).ToList();

        }

        internal static async Task StartWaitToEntryRegion(IAGV agv, MapRegion region, CancellationToken token)
        {
            var regionGet = GetRegionControlState(region);
            if (regionGet == null)
                return;
            regionGet?.JoinWaitingForEnter(agv, token);
            await Task.Run(() =>
            {
                void HandleTaskCanceled(object sender, string taskName)
                {
                    try
                    {
                        regionGet.WaitingForEnterVehicles[agv].allowEnterSignal.Set();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Not Waiting.");
                    }
                    finally
                    {
                        agv.OnTaskCancel -= HandleTaskCanceled;
                    }
                }
                ;
                agv.OnTaskCancel += HandleTaskCanceled;
                try
                {
                    agv.NavigationState.RegionControlState.IsWaitingForEntryRegion = true;
                    agv.NavigationState.RegionControlState.CurrentAllowEnterRegionSignal = regionGet.WaitingForEnterVehicles[agv].allowEnterSignal;
                    CancellationTokenSource cancelRefreshConflicVehicleStateToskSource = new CancellationTokenSource();
                    UpdateConflicVehicleContinuely(agv, region, cancelRefreshConflicVehicleStateToskSource, token);
                    regionGet.WaitingForEnterVehicles[agv].allowEnterSignal?.WaitOne();
                    cancelRefreshConflicVehicleStateToskSource.Cancel();
                }
                catch (Exception ex)
                {
                }
                finally
                {
                    regionGet.WaitingForEnterVehicles.TryRemove(agv, out _);
                }
            });
        }

        private static async Task UpdateConflicVehicleContinuely(IAGV agv, MapRegion region, CancellationTokenSource cancelRefreshConflicVehicleStateToskSource, CancellationToken token)
        {
            await Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var isAgvExecutingOrder = agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;
                        TaskBase? currentRunTask = agv.CurrentRunningTask();

                        if (!isAgvExecutingOrder || agv.main_state == clsEnums.MAIN_STATUS.DOWN || agv.online_state == clsEnums.ONLINE_STATE.OFFLINE || currentRunTask == null || currentRunTask.IsTaskCanceled)
                        {
                            break;
                        }
                        UpdateVehicleConflicTo(agv, region);
                        agv.NavigationState.IsWaitingConflicSolve = agv.NavigationState.currentConflicToAGV != null;
                        await Task.Delay(1000, cancelRefreshConflicVehicleStateToskSource.Token);
                        TaskBase currentTask = agv.CurrentRunningTask();
                        if (currentTask.IsTaskCanceled || string.IsNullOrEmpty(currentTask.OrderData.TaskName))
                            break;
                        agv.CurrentRunningTask().UpdateMoveStateMessage($"等待-{region.Name}可進入(等待[{agv.NavigationState.currentConflicToAGV?.Name}離開])");

                    }
                    catch (TaskCanceledException ex)
                    {
                        return;
                    }
                }
            }, cancelRefreshConflicVehicleStateToskSource.Token);
        }

        private static void UpdateVehicleConflicTo(IAGV agv, MapRegion region)
        {
            List<IAGV> otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(agv).ToList();
            List<IAGV> vehiclesInRegion = otherVehicles.Where(vehicle => vehicle.currentMapPoint.GetRegion().Name == region.Name).ToList();
            vehiclesInRegion = vehiclesInRegion.OrderBy(vehicle => vehicle.currentMapPoint.CalculateDistance(agv.currentMapPoint)).ToList();
            agv.NavigationState.currentConflicToAGV = vehiclesInRegion.FirstOrDefault();
        }

        private static clsRegionControlState GetRegionControlState(MapRegion region)
        {
            KeyValuePair<MapRegion, clsRegionControlState> regionGet = RegionsStates.FirstOrDefault(kp => kp.Key.Name == region.Name);
            if (regionGet.Value == null)
                return null;
            return regionGet.Value;
        }

        internal static bool IsRegionEnterable(IAGV WannaEntryRegionVehicle, MapRegion regionQuery)
        {

            var regionGet = GetRegionControlState(regionQuery);
            if (regionGet == null)
                return true;

            bool isLastNavPathPointInRegion = WannaEntryRegionVehicle.NavigationState.NextNavigtionPoints.Any() && WannaEntryRegionVehicle.NavigationState.NextNavigtionPoints.Last().GetRegion().Name == regionQuery.Name;

            if (isLastNavPathPointInRegion || WannaEntryRegionVehicle.currentMapPoint.GetRegion().Name == regionQuery.Name)
            {
                return true;
            }

            return regionGet.IsEnterable;
        }

        internal static List<string> GetInRegionVehiclesNames(MapRegion regionQuery)
        {
            var regionGet = GetRegionControlState(regionQuery);
            if (regionGet == null)
                return new List<string>();

            return regionGet.BookingRegionVehicles.Select(agv => agv.Name).ToList();
        }

        internal static bool IsAGVWaitingRegion(IAGV Agv, MapRegion mapRegion)
        {
            try
            {
                if (!RegionsStates.Any())
                    return false;
                return RegionsStates.FirstOrDefault(kp => kp.Key.Name == mapRegion.Name).Value.WaitingForEnterVehicles.TryGetValue(Agv, out var state);
            }
            catch (Exception ex)
            {
                return false;
            }
        }

        internal static void SetAGVNoWaitForEnteryRegion(IAGV Agv)
        {
            foreach (var region in RegionsStates)
            {
                if (region.Value.WaitingForEnterVehicles.TryRemove(Agv, out var state))
                {
                    state.allowEnterSignal.Set();
                    return;
                }

            }
        }

        internal static clsRegionControlState GetRegionStateByName(string name)
        {
            return RegionsStates.Values.FirstOrDefault(reg => reg.Region.Name == name);
        }
    }

    public class clsRegionControlState : IDisposable
    {
        public clsRegionControlState(MapRegion region)
        {
            Region = region;
            Task.Run(() => WatchEnterableState());
        }

        public readonly MapRegion Region;
        private bool disposedValue;

        private bool _IsEnterable { get; set; } = false;

        public List<IAGV> BookingRegionVehicles { get; private set; } = new List<IAGV>();

        public bool IsEnterable
        {
            get => _IsEnterable;
            private set
            {
                if (_IsEnterable != value)
                {
                    _IsEnterable = value;
                    if (_IsEnterable && WaitingForEnterVehicles.Any())
                    {
                        WaitingForEnterVehicles.FirstOrDefault().Value.allowEnterSignal.Set();
                    }
                    NotifyServiceHelper.INFO($"[{Region.Name}] 現在 {(_IsEnterable ? "可進入!" : "不可進入")}");
                }
            }
        }

        private async Task WatchEnterableState()
        {
            while (!disposedValue)
            {
                await Task.Delay(10);
                try
                {
                    bool _IsEnterable()
                    {
                        bool ignoreIdleVehicleInNonMainPath = TrafficControlCenter.TrafficControlParameters.Experimental.IgnoreIdleVehilceAtWorkStationWhenCalculateNumberOfCarInRegion;

                        if (ignoreIdleVehicleInNonMainPath)
                            BookingRegionVehicles = VMSManager.AllAGV.Where(agv => (agv.currentMapPoint.GetRegion().Name == Region.Name && !_IsAGVIDLEAtWorkStation(agv)) || _IsAGVExecuteOrderAndNavigationPathInRegion(agv, Region)).ToList();
                        else
                            BookingRegionVehicles = VMSManager.AllAGV.Where(agv => agv.currentMapPoint.GetRegion().Name == Region.Name || _IsAGVExecuteOrderAndNavigationPathInRegion(agv, Region)).ToList();

                        //考慮車輛當前任務的終點是在該區域內停車、充電、放貨、搬運->已取完貨後要放貨

                        if (BookingRegionVehicles.Any())
                        {

                            BookingRegionVehicles = BookingRegionVehicles.Where(agv => agv.CurrentRunningTask() != null)
                                                                         .Where(agv => !_isVehicleNextDestineInCurrentRegion(agv))
                                                                         .ToList();

                            bool _isVehicleNextDestineInCurrentRegion(IAGV agv)
                            {
                                if (agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                                    return false;
                                var currentTask = agv.CurrentRunningTask();
                                var orderAction = currentTask.OrderData.Action;

                                bool isDestineInCurrentRegion = currentTask.OrderData.To_Station_Tag.GetMapPoint().GetRegion().Name == this.Region.Name;

                                if (!isDestineInCurrentRegion)
                                    return false;

                                if (orderAction == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.None ||
                                    orderAction == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Discharge)
                                    return false;

                                if (orderAction == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry)
                                {
                                    bool isSourceInCurrentRegion = currentTask.OrderData.From_Station_Tag.GetMapPoint().GetRegion().Name == this.Region.Name;
                                    if (currentTask.Stage == VehicleMovementStage.Traveling_To_Source && !isSourceInCurrentRegion)
                                        return false;
                                }
                                //終點在區域內，得考慮預估路徑是否會與其他車輛的預估路徑衝突
                                var otherVehiclesNextPathConverRegionsEstimated = VMSManager.AllAGV.FilterOutAGVFromCollection(agv).Where(_agv => _agv.NavigationState.NextPathOccupyOfEstimatedPath.Any())
                                                                                 .SelectMany(_agv => _agv.NavigationState.NextPathOccupyOfEstimatedPath)
                                                                                 .ToList();
                                bool isEstimatePathConflicToOtherVehicle = agv.NavigationState.NextPathOccupyOfEstimatedPath.Any(reg => otherVehiclesNextPathConverRegionsEstimated.Any(_reg => _reg.IsIntersectionTo(reg)));
                                return !isEstimatePathConflicToOtherVehicle;
                            }

                            bool _isVehicleEstimatedPathConflicToOtherVehicle(IAGV agv)
                            {

                                return false;
                            }
                        }

                        return BookingRegionVehicles.Count() < Region.MaxVehicleCapacity;
                    }


                    IsEnterable = _IsEnterable();

                    if (!IsEnterable)
                    {
                        foreach (var agv in BookingRegionVehicles)
                        {
                            if (WaitingForEnterVehicles.TryGetValue(agv, out var state))
                            {
                                state.allowEnterSignal.Set();
                                WaitingForEnterVehicles.TryRemove(agv, out _);
                            }
                        }

                    }
                }
                catch (Exception ex)
                {
                }

            }

            foreach (var _state in WaitingForEnterVehicles.Values)
            {
                _state.allowEnterSignal.Set();
            }
            WaitingForEnterVehicles.Clear();

            bool _IsAGVIDLEAtWorkStation(IAGV agv)
            {
                if (agv.currentMapPoint.StationType == MapPoint.STATION_TYPE.Normal)
                    return false;
                return agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;
            }

            bool _IsAGVExecuteOrderAndNavigationPathInRegion(IAGV agv, MapRegion region)
            {
                if (agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                    return false;
                return agv.NavigationState.NextNavigtionPoints.Any(pt => pt.GetRegion().Name == region.Name);
            }

        }


        public ConcurrentDictionary<IAGV, clsVehicleWaitingState> WaitingForEnterVehicles { get; set; } = new ConcurrentDictionary<IAGV, clsVehicleWaitingState>();

        public void JoinWaitingForEnter(IAGV agv, CancellationToken token)
        {
            if (WaitingForEnterVehicles.TryGetValue(agv, out var state))
            {
                state.allowEnterSignal.Reset();
                state.token = token;
            }
            else
            {
                WaitingForEnterVehicles.TryAdd(agv, new clsVehicleWaitingState
                {
                    startWaitTime = DateTime.Now,
                    allowEnterSignal = new ManualResetEvent(false),
                    token = token
                });
            }
            if (IsEnterable)
                WaitingForEnterVehicles[agv].allowEnterSignal.Set();
        }
        public class clsVehicleWaitingState
        {
            public DateTime startWaitTime { get; set; }
            public ManualResetEvent allowEnterSignal { get; set; }
            public CancellationToken token = new CancellationToken();
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    // TODO: 處置受控狀態 (受控物件)
                }

                // TODO: 釋出非受控資源 (非受控物件) 並覆寫完成項
                // TODO: 將大型欄位設為 Null
                disposedValue = true;
            }
        }

        // // TODO: 僅有當 'Dispose(bool disposing)' 具有會釋出非受控資源的程式碼時，才覆寫完成項
        // ~clsRegionControlState()
        // {
        //     // 請勿變更此程式碼。請將清除程式碼放入 'Dispose(bool disposing)' 方法
        //     Dispose(disposing: false);
        // }

        public void Dispose()
        {
            // 請勿變更此程式碼。請將清除程式碼放入 'Dispose(bool disposing)' 方法
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }


    public static class Extensions
    {
        public static IReadOnlyList<MapRegion> GetRegions(this IReadOnlyList<MapPoint> path)
        {
            return path.Select(pt => pt.GetRegion())
                        .DistinctBy(reg => reg.Name)
                        .ToList();
        }
    }
}
