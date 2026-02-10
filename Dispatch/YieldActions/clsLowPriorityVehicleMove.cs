using AGVSystemCommonNet6;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using NLog;
using NLog.Fluent;
using System.Diagnostics;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Dispatch.Regions;
using VMSystem.Extensions;
using VMSystem.Services.Navigation;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.VehiclePrioritySolver;
using VMSystem.TrafficControl.VehiclePrioritySolver.Rules;
using VMSystem.VMS;

namespace VMSystem.Dispatch.YieldActions
{
    public class clsLowPriorityVehicleMove
    {

        public IAGV _LowProrityVehicle { get; private set; }

        public IAGV _HightPriorityVehicle { get; private set; }

        public readonly IPriorityRule priorityRult;

        private Logger logger;

        public clsLowPriorityVehicleMove(IAGV _Vehicle, IAGV HightPriorityVehicle, IPriorityRule priorityRule = null, Logger logger = null)
        {
            _LowProrityVehicle = _Vehicle;
            _HightPriorityVehicle = HightPriorityVehicle;
            this.priorityRult = priorityRule;
            this.logger = logger == null ? _Vehicle.CurrentRunningTask().logger : logger;
        }

        public virtual async Task<IAGV> StartSolve()
        {
            MapPoint StopMapPoint = await DetermineStopMapPoint();

            if (StopMapPoint == null)
            {
                return null;
            }

            _LowProrityVehicle.NavigationState.IsConflicSolving = false;
            _LowProrityVehicle.NavigationState.IsWaitingConflicSolve = false;
            _LowProrityVehicle.NavigationState.AvoidActionState.AvoidAction = AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.None;
            _LowProrityVehicle.NavigationState.AvoidActionState.AvoidPt = StopMapPoint;
            _LowProrityVehicle.NavigationState.AvoidActionState.IsAvoidRaising = true;
            _LowProrityVehicle.NavigationState.AvoidActionState.AvoidToVehicle = _HightPriorityVehicle;
            return _LowProrityVehicle;
        }

        private void NavigationState_OnAvoidPointCannotReach(object? sender, MapPoint e)
        {
            throw new NotImplementedException();
        }

        internal async Task<MapPoint> DetermineStopMapPoint()
        {

            if (priorityRult != null && priorityRult?.GetType() == typeof(AvoidHistoryRule))
            {
                AvoidHistoryRule _historyAvoidRecord = (priorityRult as AvoidHistoryRule);
                return StaMap.GetPointByTagNumber(_historyAvoidRecord.deadLockSolveRecord.avoidPointTag);
            }


            IAGV toAvoidVehicle = _LowProrityVehicle;
            IAGV highProrityVehicle = _HightPriorityVehicle;
            //最後不可停留的點位 : 優先車輛的最短路徑, 當前已被註冊的點位 虛擬點 禁制點 禁止避讓點
            List<MapPoint> cannotAvoidPartToPoints = new List<MapPoint>();
            PathPlaner planer = new PathPlaner(StaMap.GetMapClone());
            int destineOfHighPVehicle = _HightPriorityVehicle.CurrentRunningTask().DestineTag;
            (var shorestPathInfoOfHighPVehicle, var secondaryPathInfoOfHighPVehicle) = await planer.GetPathPlanResult(_HightPriorityVehicle, _HightPriorityVehicle.currentMapPoint.TagNumber
                                                                                                                        , destineOfHighPVehicle, isGetShortPathWithoutConsiderConstrain: true);



            MapCircleArea lastRotationAreaOfHpv = null;
            if (shorestPathInfoOfHighPVehicle != null && shorestPathInfoOfHighPVehicle.path.Last() != null)
                lastRotationAreaOfHpv = shorestPathInfoOfHighPVehicle.path.Last().GetCircleArea(ref highProrityVehicle);
            else if (highProrityVehicle.main_state != clsEnums.MAIN_STATUS.RUN)
            {
                lastRotationAreaOfHpv = highProrityVehicle.currentMapPoint.GetCircleArea(ref highProrityVehicle);
            }

            if (shorestPathInfoOfHighPVehicle != null)
                cannotAvoidPartToPoints.AddRange(shorestPathInfoOfHighPVehicle.path);
            //if (secondaryPathInfoOfHighPVehicle != null)
            //cannotAvoidPartToPoints.AddRange(secondaryPathInfoOfHighPVehicle.path);

            //被設置不可抵達的點位
            cannotAvoidPartToPoints.AddRange(toAvoidVehicle.GetCanNotReachMapPoints());
            //已被註冊
            cannotAvoidPartToPoints.AddRange(StaMap.RegistDictionary.Where(pair => pair.Value.RegisterAGVName != _LowProrityVehicle.Name)
                                                                    .Select(pair => StaMap.GetPointByTagNumber(pair.Key))
                                                                    .ToList());

            if (priorityRult != null && priorityRult?.GetType() == typeof(AGVAtMainPathWaitingForkAGVAtWorkstationRule))
            {
                var nearPointsOfHPVCurrentPoint = _HightPriorityVehicle.currentMapPoint.TargetNormalPoints();
                var nearPointsExtend = nearPointsOfHPVCurrentPoint.SelectMany(pt => pt.TargetNormalPoints());

                cannotAvoidPartToPoints = cannotAvoidPartToPoints.Union(nearPointsOfHPVCurrentPoint).ToList();
                cannotAvoidPartToPoints = cannotAvoidPartToPoints.Union(nearPointsExtend).ToList();
            }


            List<int> tagListOfCannotAvoidPortTo = cannotAvoidPartToPoints.GetTagCollection().ToList();

            double[] distanceThres = TrafficControlCenter.TrafficControlParameters.DeadLockUse.searchRadiiForAvoidPoint;
            List<List<MapPoint>>? pathesCandidates = new List<List<MapPoint>>();
            double lastSearchThres = 0;
            foreach (var thres in distanceThres)
            {
                List<MapPoint> usablePoints = StaMap.Map.Points.Values.Where(pt => pt.StationType == MapPoint.STATION_TYPE.Normal && !pt.IsVirtualPoint && pt.Enable && !pt.IsNotUseForAvoiding && _isPtInSearchableRange(pt, lastSearchThres, thres) &&
                                                                                    !tagListOfCannotAvoidPortTo.Contains(pt.TagNumber))
                                                                       .Where(pt => _isStopRotationNOTConflicToHighPAGV(pt))
                                                                       .DistinctBy(pt => pt.TagNumber)
                                                                       .ToList();

                bool _isPtInSearchableRange(MapPoint pt, double rangeFrom, double rangeTo)
                {
                    double distance = pt.CalculateDistance(toAvoidVehicle.currentMapPoint);
                    return distance >= rangeFrom && distance <= rangeTo;
                }
                bool _isStopRotationNOTConflicToHighPAGV(MapPoint pt)
                {
                    return !pt.GetCircleArea(ref toAvoidVehicle, toAvoidVehicle.NavigationState.lengthExpandRatio).IsIntersectionTo(lastRotationAreaOfHpv);
                }
                Stopwatch sw = Stopwatch.StartNew();
                List<Task<PathPlanResultWrapper?>> getPathTasks = usablePoints.Select(ptCandidate =>
                   _ = Task.Run(async () =>  // 明確啟動異步任務
                   {
                       try
                       {
                           var (_, secondary) = await planer.GetPathPlanResult(_LowProrityVehicle, _LowProrityVehicle.currentMapPoint.TagNumber, ptCandidate.TagNumber);
                           return secondary;
                       }
                       catch
                       {
                           return null;
                       }
                   })
               ).ToList();

                var results = await Task.WhenAll(getPathTasks.ToArray());
                logger?.Info($"計算避讓點花費(範圍:thres{thres}) Step1_:{sw.Elapsed.TotalSeconds}秒");
                sw.Restart();
                var wrappersOrdered = results.Where(pathWrapper => pathWrapper != null && !pathWrapper.conflicPoints.Any() && pathWrapper.path.Any())
                                                               .OrderBy(p => p.totalDistance)
                                                               .Select(p => p.path)
                                                               .Where(path => path != null);
                var _pathesCandidates = wrappersOrdered.Where(path => path != null).ToList()
                                                               .Where(path => path.Last().TagNumber != toAvoidVehicle.currentMapPoint.TagNumber && path.Count > 0)
                                                               .Where(path =>
                                                               {
                                                                   if (highProrityVehicle.NavigationState.IsWaitingForLeaveWorkStation)
                                                                   {
                                                                       var _cadidateTag = path.Last().TagNumber;
                                                                       var allEntryPointsOfHighProrityVehicle = highProrityVehicle.currentMapPoint.TargetNormalPoints();
                                                                       //要避開在工作站那台車的入口
                                                                       bool _entryNoGo = allEntryPointsOfHighProrityVehicle.All(pt => pt.TagNumber != _cadidateTag);
                                                                       if (!_entryNoGo)
                                                                           return false;
                                                                       var _circleAreaOfAgvAvoidToPrdiction = _cadidateTag.GetMapPoint().GetCircleArea(ref toAvoidVehicle, 1);
                                                                       //避開閃過去停後會跟工作站那台退出時干涉
                                                                       return allEntryPointsOfHighProrityVehicle.All(pt =>
                                                                       {
                                                                           var _cicleAreaOfAgvBackToPrediction = pt.GetCircleArea(ref highProrityVehicle, 1);
                                                                           return !_cicleAreaOfAgvBackToPrediction.IsIntersectionTo(_circleAreaOfAgvAvoidToPrdiction);
                                                                       });
                                                                   }
                                                                   else
                                                                       return true;
                                                               })
                                                               //.Where(path =>predicPathRegionOfHPV.All(reg => !reg.IsIntersectionTo(path.Last().GetCircleArea(ref toAvoidVehicle))))
                                                               .ToList();
                sw.Stop();
                logger?.Info($"計算避讓點花費 Step2:{sw.Elapsed.TotalSeconds}秒");
                if (!_pathesCandidates.Any())
                {
                    lastSearchThres = thres;
                    continue;
                }
                else
                {
                    pathesCandidates = _pathesCandidates;
                    break;
                }

            }

            if (!pathesCandidates.Any())
                return null;

            var result = pathesCandidates.First().LastOrDefault();

            if (result != null)
            {
                //如果 High Level 車輛的終點位於一個區域且該區域在加上lowlevel 車輛進入後將不可進入，則lowlevel車應該不可以到該區域避車
                var regionOfDestineForHPV = destineOfHighPVehicle.GetMapPoint().GetRegion();
                var regionOfAvoidPtForLPV = result.GetRegion();

                if (regionOfDestineForHPV != null && regionOfAvoidPtForLPV != null && regionOfAvoidPtForLPV.Name == regionOfDestineForHPV.Name && regionOfDestineForHPV.InRegionVehicles.Count() + 1 >= regionOfDestineForHPV.MaxVehicleCapacity)
                {
                    int oriMaxVehicleCapacity = regionOfDestineForHPV.MaxVehicleCapacity;

                    logger.Info($"因避車點與高優先度車輛的終點為相同區域({regionOfDestineForHPV.Name})，且該區域容量將在低優先度車輛進入後達上限，暫時將該區域可容納車輛數暫時 +1");

                    regionOfDestineForHPV.MaxVehicleCapacity += 1;

                    Task.Run(async () =>
                    {
                        while (_HightPriorityVehicle.currentMapPoint.GetRegion().Name != regionOfDestineForHPV.Name)
                        {
                            bool isAgvDown = _HightPriorityVehicle.main_state == clsEnums.MAIN_STATUS.DOWN;
                            bool isAgvOffline = _HightPriorityVehicle.online_state == clsEnums.ONLINE_STATE.OFFLINE;
                            bool isTaskCanceled = _HightPriorityVehicle.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;
                            if (isAgvDown || isAgvOffline || isTaskCanceled)
                                break;

                            logger.Info($"等待 {_HightPriorityVehicle.Name} 進入 {regionOfDestineForHPV.Name} 後恢復該區域可容納車輛數量({oriMaxVehicleCapacity})");
                            await Task.Delay(1000);
                        }
                        regionOfDestineForHPV.MaxVehicleCapacity = oriMaxVehicleCapacity;
                        logger.Info($"{regionOfDestineForHPV.Name} 可容納車輛數已恢復為 {oriMaxVehicleCapacity}");
                    });
                }
            }

            return result;

        }

    }

}
