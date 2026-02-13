using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Exceptions;
using AGVSystemCommonNet6.GPMRosMessageNet.Messages;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Notify;
using Microsoft.AspNetCore.Components;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using VMSystem.AGV.TaskDispatch.Exceptions;
using VMSystem.Dispatch;
using VMSystem.Dispatch.Regions;
using VMSystem.Extensions;
using VMSystem.Services.Navigation;
using VMSystem.TrafficControl;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.MapPoint;
using static SQLite.SQLite3;
using static VMSystem.Dispatch.DispatchCenter;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    public class MoveTaskDynamicPathPlanV3 : MoveTaskDynamicPathPlanV2
    {


        public static ReguestVehicleLeaveWorkStationDelegate OnRequestVehicleLeaveWorkStationRequest;
        public class RequestVehicleLeaveWorkStationArgs
        {
            public IAGV raisedReqestVehicle { get; set; }
            public IAGV toAvoidVehicle { get; set; }
            public bool isCreateAvoidTaskDone { get; set; }
            public ALARMS alarmCode { get; set; } = ALARMS.NONE;
        }

        public delegate void ReguestVehicleLeaveWorkStationDelegate(RequestVehicleLeaveWorkStationArgs args);
        private MapPoint _turnPointStore = null;

        private int reportedPointIndexStored = -1;
        MapPoint nextWaitingRegionPassablePoint;
        bool featurePtDisabledFlag = false;
        PATH_CHIOSE currentPathChioseType = PATH_CHIOSE.SECONDARY_PATH;
        private enum PATH_CHIOSE
        {
            SHOREST_PATH,
            SECONDARY_PATH
        }

        public MoveTaskDynamicPathPlanV3()
        {
        }

        public MoveTaskDynamicPathPlanV3(IAGV Agv, clsTaskDto orderData) : base(Agv, orderData)
        {
        }

        public MoveTaskDynamicPathPlanV3(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        void UpdateUsingMapFromGlobalMapObject()
        {
            string mapNote = $"Clone From StaMap.Map_Use For Normal Navigation of Task-{this.OrderData.TaskName}";
            dynamicMapUsing = StaMap.GetMapClone();
        }
        public class DynamicClosePathState
        {
            public IAGV conflicAGV;
            public MapRectangle pathRectangle;

            public void Reset()
            {
                conflicAGV = null;
                pathRectangle = null;
            }

            public bool isConflicAgvRunning()
            {
                if (conflicAGV == null)
                    return true;

                return conflicAGV.main_state == clsEnums.MAIN_STATUS.RUN;
            }
        }
        protected override async Task StartNavigation(MapPoint _finalMapPoint)
        {
            try
            {
                dynamicMapUsing = StaMap.GetMapClone();
                UpdateUsingMapFromGlobalMapObject();
                Agv.OnMapPointChanged += Agv_OnMapPointChanged;
                Agv.TaskExecuter.OnNavigatingReported += TaskExecuter_OnNavigatingReported;
                //前置作業
                await StaMap.UnRegistPointsOfAGVRegisted(Agv);
                Agv.NavigationState.ResetNavigationPoints();
                //
                bool isNavigationLostTimeout = false;
                List<MapPoint>? dispatchCenterReturnPath = null;
                MapPoint tempDestine = _finalMapPoint;
                Stopwatch noPathGetTimer = Stopwatch.StartNew();
                Stopwatch waitReachAvoidPtTimer = Stopwatch.StartNew();
                Stopwatch waitRegionEnterableTimer = new Stopwatch();
                Stopwatch waitBlockedPtPassableTimer = new Stopwatch();
                MapPoint searchStartPt = Agv.currentMapPoint;
                Agv.NavigationState.StateReset();
                subStage = Stage;
                PathPlanResultWrapper? currentPathPlanResultWrapper = null;
                bool lastPtRgistFail = false;
                MapPoint blockedPoint = null;

                StaMap.OnPointsDisabled += StaMap_OnPointsDisabled;
                StaMap.OnDefaultMapChanged += PathFinder_OnDefaultMapChanged;
                //await Agv.NavigationState.UpdateRemainNavigationDistance();
                bool getTrafficNavigationPrority = false;
                double forwardAngleWhenSpinAtCurrnetPoint = 0;
                List<MapPoint> spinTraj = new List<MapPoint>();
                bool rotationForwardToNextPtWhenPathConflc = TrafficControlCenter.TrafficControlParameters.Navigation.RotationForwardToNextPtWhenPathConflc;
                bool isWorkStationVehicleNeedLeaveAwayRequestRaised = false;
                bool rotateConflicPathesClosedFlag = false;

                RotatingOnSpinForbidPtException rotatingOnSpinForbidPtExceptionStore = null;

                if (IsRotaionAtFinalPtWillConflicToOtherAGVInBuffer(out IAGV? conflicAGV))
                {
                    bool succss = await RaiseLeaveAwayReuest(conflicAGV, "在移動終點旋轉將與停在Buffer或充電站內之車輛衝突");
                }
                List<MapPoint> _moveToDestWithoutRotationPath = new List<MapPoint>();
                bool isWaitingForLoadUnloadingVehicleFlag = false;
                bool isDynamicClosePathAfterNoPathGetToLong = false;

                DynamicClosePathState dynamicPathCloseStateAfterNoPathGetTooLong = new DynamicClosePathState();

                while (true)
                {

                    if (IsTaskAborted())
                        throw new TaskCanceledException();
                    switch (CurrentNavigationState)
                    {
                        case NAVIGATION_STATE.Pendding:
                            CurrentNavigationState = NAVIGATION_STATE.GetPath;
                            break;
                        case NAVIGATION_STATE.GetPath:
                            getTrafficNavigationPrority = await WaitTrafficLock();
                            if (!getTrafficNavigationPrority)
                                continue;
                            featurePtDisabledFlag = false;
                            waitRegionEnterableTimer.Reset();
                            await Task.Delay(100);
                            if (subStage == Stage && tempDestine.TagNumber != finalMapPoint.TagNumber)
                                tempDestine = finalMapPoint;
                            try
                            {
                                #region 路徑取得

                                bool _isWaitingForVehicleGoFowardToWorkStationDoLDULDNow = Agv.NavigationState.currentConflicToAGV != null && Agv.NavigationState.currentConflicToAGV.IsGoFowardToWorkStationDoLDULDNow();
                                if (_isWaitingForVehicleGoFowardToWorkStationDoLDULDNow && isWaitingForLoadUnloadingVehicleFlag == false)
                                    isWaitingForLoadUnloadingVehicleFlag = true;

                                bool _isWaitingForNotMovableVehicle = Agv.NavigationState.currentConflicToAGV?.online_state == clsEnums.ONLINE_STATE.OFFLINE ||
                                                                   Agv.NavigationState.currentConflicToAGV?.main_state == clsEnums.MAIN_STATUS.DOWN;

                                bool noPathTooLong = !_isWaitingForVehicleGoFowardToWorkStationDoLDULDNow && noPathGetTimer.Elapsed.TotalSeconds > 10;

                                PathPlaner planner = new PathPlaner(dynamicMapUsing, new PathPlaner.PlanerOptions
                                {
                                    SecondaryPathConstrainIncloudePathesOccupied = _isWaitingForNotMovableVehicle || noPathTooLong,
                                });

                                (PathPlanResultWrapper? shorest, PathPlanResultWrapper? secondary) = await planner.GetPathPlanResult(Agv, searchStartPt.TagNumber, tempDestine.TagNumber, isGetShortPathWithoutConsiderConstrain: _isWaitingForVehicleGoFowardToWorkStationDoLDULDNow);
                                await RestoreClosedPathes("Restore Map Use After ");

                                var pathChise = isWaitingForLoadUnloadingVehicleFlag || isWorkStationVehicleNeedLeaveAwayRequestRaised ? PATH_CHIOSE.SHOREST_PATH : GetPathChoise(lastPtRgistFail, noPathTooLong, _isWaitingForNotMovableVehicle);
                                currentPathChioseType = pathChise;

                                if (currentPathChioseType == PATH_CHIOSE.SHOREST_PATH && shorest != null && shorest.movablePath != null)
                                {
                                    var moveablePathOfShortPath = shorest.movablePath.ToList();
                                    if (moveablePathOfShortPath.Any() && moveablePathOfShortPath.Any(pt => pt.IsRegisted(Agv)))
                                        currentPathChioseType = PATH_CHIOSE.SECONDARY_PATH;
                                }

                                if (currentPathChioseType == PATH_CHIOSE.SHOREST_PATH)
                                {
                                    if (shorest == null)
                                    {

                                        if (rotateConflicPathesClosedFlag)
                                        {
                                            CurrentNavigationState = NAVIGATION_STATE.NoPathCanGoAfterPathClosed;
                                        }
                                        continue;
                                    }
                                    currentPathPlanResultWrapper = shorest;
                                    dispatchCenterReturnPath = Agv.IsExecutingSuperHighProrityOrderNow() && !shorest.conflicPoints.Any() ? shorest.path : shorest?.movablePath;
                                }
                                else //第二路徑
                                {
                                    if (secondary == null && shorest != null)
                                    {
                                        //期待使用第二路徑但卻無路 => 改回使用最短路徑
                                        currentPathChioseType = PATH_CHIOSE.SHOREST_PATH;
                                        currentPathPlanResultWrapper = shorest;
                                        dispatchCenterReturnPath = shorest?.movablePath;
                                    }
                                    else
                                    {
                                        currentPathPlanResultWrapper = secondary;
                                        dispatchCenterReturnPath = secondary?.movablePath;
                                    }
                                }

                                #endregion
                                bool _isReturnDestineIsSearchStartPt = dispatchCenterReturnPath != null && dispatchCenterReturnPath.Count() == 1 &&
                                                                       dispatchCenterReturnPath.Last().TagNumber == searchStartPt.TagNumber;

                                bool _isAGVCurrentPtIsDestine = _IsArriveFinalDestine(Agv.currentMapPoint.TagNumber);

                                if (subStage == VehicleMovementStage.MoveToTurnPoint && _isAGVCurrentPtIsDestine)
                                {
                                    subStage = Stage;
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    RestoreClosedPathes();
                                    break;
                                }

                                if (subStage == VehicleMovementStage.Traveling_To_Region_Wait_Point && _isAGVCurrentPtIsDestine)
                                {
                                    //ReleaseTrafficLock(ref getTrafficNavigationPrority);
                                    CurrentNavigationState = NAVIGATION_STATE.WaitingVehicleArriveRegionWaitingPoint;
                                    break;
                                }

                                if (Agv.NavigationState.AvoidActionState.IsAvoidRaising)
                                {
                                    Agv.NavigationState.AvoidActionState.IsAvoidRaising = false;
                                    Agv.NavigationState.IsWaitingConflicSolve = false;
                                    CurrentNavigationState = NAVIGATION_STATE.Avoid;
                                    break;
                                }


                                if (lastPtRgistFail || dispatchCenterReturnPath == null || (!_isAGVCurrentPtIsDestine && _isReturnDestineIsSearchStartPt))
                                {
                                    if (rotateConflicPathesClosedFlag)
                                    {
                                        CurrentNavigationState = NAVIGATION_STATE.NoPathCanGoAfterPathClosed;
                                        break;
                                    }

                                    //ReleaseTrafficLock(ref getTrafficNavigationPrority);
                                    if (_isReturnDestineIsSearchStartPt)
                                    {
                                        List<MapPoint> _path = currentPathPlanResultWrapper.path.ToList();
                                        if (IsRotationOnEntryPointHasWhenWorkStationHasVehicle(currentPathPlanResultWrapper.path, out MapRectangle firstForwardPathRect))
                                        {
                                            LogInfoAsync($"{Agv.Name} 需轉向但位於有車輛停放的工作站進入點，動態關閉路徑-{firstForwardPathRect.ToString()}", true);
                                            Agv.NavigationState.CurrentConflicRegion = firstForwardPathRect;
                                            throw new RotatingOnSpinForbidPtException(firstForwardPathRect);
                                        }
                                    }

                                    if (subStage == VehicleMovementStage.AvoidPath)
                                    {

                                        searchStartPt = await ReplanWork("Avoid but no path again.");
                                        tempDestine = finalMapPoint;
                                        subStage = Stage;

                                        if (Agv.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.RUN)
                                        {
                                            Agv.NavigationState.AvoidActionState.AvoidFailFlag = true;

                                            bool _isAvoidUseHistorySolveRecord = Agv.NavigationState.AvoidActionState.deadLockSolveRecord != null && Agv.NavigationState.AvoidActionState.deadLockSolveRecord.isHighPriorityVehiclePassThroughSuccess;

                                            if (_isAvoidUseHistorySolveRecord)
                                            {
                                                DispatchCenter.TrafficDeadLockMonitor.DeleteDeadLockRecord(Agv.NavigationState.AvoidActionState.deadLockSolveRecord);
                                            }

                                        }

                                        CurrentNavigationState = NAVIGATION_STATE.GetPath;

                                        break;
                                    }

                                    if (_isWaitingForVehicleGoFowardToWorkStationDoLDULDNow)
                                        noPathGetTimer.Restart();
                                    else
                                        noPathGetTimer.Start();
                                    if (Agv.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.RUN)
                                    {
                                        bool forwardToNextPt = rotationForwardToNextPtWhenPathConflc &&
                                                                Agv.currentMapPoint.SpinMode != 1 &&
                                                                currentPathPlanResultWrapper != null &&
                                                                currentPathPlanResultWrapper.isRotateToForwardNextPtAllow(out forwardAngleWhenSpinAtCurrnetPoint) &&
                                                                forwardAngleWhenSpinAtCurrnetPoint.IsParaellToAnyAxis();
                                        if (forwardToNextPt)
                                        {
                                            searchStartPt = await ReplanWork("原地旋轉前 ReplanWork");
                                            spinTraj = GetSpinAtCurrentPtMapPointTrajectory(forwardAngleWhenSpinAtCurrnetPoint);
                                            Agv.NavigationState.UpdateNavigationPoints(spinTraj);
                                            CurrentNavigationState = NAVIGATION_STATE.SpinAtCurrnetPoint;
                                            break;
                                        }

                                        Agv.NavigationState.ResetNavigationPoints();

                                        if (noPathGetTimer.Elapsed.TotalSeconds > 2)
                                        {
                                            searchStartPt = Agv.currentMapPoint;
                                            await RestoreClosedPathes("NO_Path_Get_Too_Long");
                                            bool isPtRegistFaillAndConflicToAgvDetermied = lastPtRgistFail && Agv.NavigationState.currentConflicToAGV != null;

                                            if (currentPathPlanResultWrapper != null)
                                            {
                                                Agv.NavigationState.currentConflicToAGV = isPtRegistFaillAndConflicToAgvDetermied ? Agv.NavigationState.currentConflicToAGV :
                                                                                                                                    currentPathPlanResultWrapper?.conflicVehicles.FirstOrDefault();
                                                var conflicePt = currentPathPlanResultWrapper?.conflicPoints.FirstOrDefault(p => p.TagNumber != Agv.currentMapPoint.TagNumber);

                                                string _conflicPathMsg = GetConflicMsg(currentPathPlanResultWrapper?.conflicPoints);

                                                UpdateMoveStateMessage($"與 [{Agv.NavigationState.currentConflicToAGV?.Name}] {_conflicPathMsg}");
                                                //若不是在等待 "正在進入工作站的 agv"，動態關閉衝突路徑
                                                if (!_isWaitingForVehicleGoFowardToWorkStationDoLDULDNow && currentPathPlanResultWrapper.conflicPoints.Count >= 2)
                                                {
                                                    dynamicPathCloseStateAfterNoPathGetTooLong.conflicAGV = Agv.NavigationState.currentConflicToAGV;
                                                    dynamicPathCloseStateAfterNoPathGetTooLong.pathRectangle = Tools.GetPathRegionsWithRectangle(currentPathPlanResultWrapper.conflicPoints, 1, 1).First();

                                                    await DynamicClosePath(dynamicPathCloseStateAfterNoPathGetTooLong.pathRectangle);
                                                }

                                            }
                                            else
                                            {
                                                dynamicPathCloseStateAfterNoPathGetTooLong.Reset();
                                                Agv.NavigationState.currentConflicToAGV = isPtRegistFaillAndConflicToAgvDetermied ? Agv.NavigationState.currentConflicToAGV :
                                                                                                                                    shorest?.conflicVehicles.FirstOrDefault();
                                                Agv.NavigationState.currentConflicToAGV = Agv.NavigationState.currentConflicToAGV ?? OtherAGV.FirstOrDefault(v => v.NavigationState.currentConflicToAGV?.Name == Agv.Name);
                                                bool _isNoConflicToAGV = Agv.NavigationState.currentConflicToAGV == null;
                                                if (_isNoConflicToAGV)
                                                {
                                                    Agv.NavigationState.IsWaitingConflicSolve = false;
                                                    UpdateMoveStateMessage($"找不到路徑可抵達{finalMapPoint.TagNumber}...");
                                                    LogInfoAsync($"找不到路徑可抵達{finalMapPoint.TagNumber}...", true);
                                                    noPathGetTimer.Restart();
                                                    await RestoreClosedPathes();
                                                    await Task.Delay(1000);
                                                    continue;
                                                }
                                                else
                                                    UpdateMoveStateMessage($"與 [{Agv.NavigationState.currentConflicToAGV?.Name}] 找不到路徑可抵達{finalMapPoint.TagNumber}.");
                                            }
                                            lastPtRgistFail = false;
                                            Agv.NavigationState.IsWaitingConflicSolve = true;

                                        }
                                        else
                                            dynamicPathCloseStateAfterNoPathGetTooLong.Reset();

                                        await Task.Delay(500);
                                    }
                                }
                                else
                                {
                                    if (TryReplanTrajectoyByWorkStationOccupiedStateCheck(dispatchCenterReturnPath, out List<MapPoint> newPath, out IAGV _conflicAGV, out bool needRaisedAvoidAction))
                                    {
                                        if (_conflicAGV.NavigationState.IsWaitingForLeaveWorkStation && _conflicAGV.NavigationState.currentConflicToAGV == Agv)
                                        {
                                            //Fucking away, dude. 卡到人家啦
                                            searchStartPt = await ReplanWork("與在工作站等待退出的車輛");
                                            logger.Info($"與在工作站等待退出的車輛-{_conflicAGV.Name} 衝突");
                                            Agv.NavigationState.currentConflicToAGV = _conflicAGV;
                                            Agv.NavigationState.IsWaitingConflicSolve = true;
                                            CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                            continue;
                                        }

                                        #region 觸發事件嘗試請求該車輛離開
                                        if (!isWorkStationVehicleNeedLeaveAwayRequestRaised)
                                        {
                                            searchStartPt = await ReplanWork("");
                                            if (needRaisedAvoidAction)
                                                isWorkStationVehicleNeedLeaveAwayRequestRaised = await RaiseLeaveAwayReuest(_conflicAGV, "搬運終點被閒置車輛占據");
                                            CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                            continue;
                                        }
                                        else
                                        {
                                            Agv.NavigationState.currentConflicToAGV = _conflicAGV;
                                            Agv.NavigationState.IsWaitingConflicSolve = true;
                                        }
                                        #endregion
                                        await Task.Delay(1000);
                                        continue;
                                    }


                                    if (rotateConflicPathesClosedFlag)
                                    {
                                        CurrentNavigationState = NAVIGATION_STATE.NoPathCanGoAfterPathClosed;
                                        continue;
                                    }

                                    if (IsRotationOnEntryPointHasWhenWorkStationHasVehicle(dispatchCenterReturnPath, out MapRectangle[] pathesConflic))
                                    {
                                        LogInfoAsync($"{Agv.Name} 需轉向但位於有車輛停放的工作站進入點，動態關閉多路徑-{string.Join("&", pathesConflic.Select(p => p.ToString()))}", true);
                                        Agv.NavigationState.CurrentConflicRegion = pathesConflic.First();
                                        throw new RotatingOnSpinForbidPtException(pathesConflic.ToList());
                                    }

                                    if (IsRotationOnEntryPointHasWhenWorkStationHasVehicle(dispatchCenterReturnPath, out MapRectangle firstForwardPathRect))
                                    {
                                        LogInfoAsync($"{Agv.Name} 需轉向但位於有車輛停放的工作站進入點，動態關閉路徑-{firstForwardPathRect.ToString()}", true);
                                        Agv.NavigationState.CurrentConflicRegion = firstForwardPathRect;
                                        throw new RotatingOnSpinForbidPtException(firstForwardPathRect);
                                    }
                                    if (IsRotationAndForbidFirstMove(dispatchCenterReturnPath, out firstForwardPathRect))
                                    {
                                        Agv.NavigationState.CurrentConflicRegion = firstForwardPathRect;
                                        LogInfoAsync($"{Agv.Name} 位於不可旋轉點但須先轉向，動態關閉路徑-{firstForwardPathRect.ToString()}", true);
                                        throw new RotatingOnSpinForbidPtException(firstForwardPathRect);
                                    }
                                    if (IsRotationAndConflicToOtherVehicleAtWorkStations(dispatchCenterReturnPath, out List<MapRectangle> pathes))
                                    {
                                        LogInfoAsync($"{Agv.Name} 路徑上旋轉可能與工作站內AGV干涉，動態關閉路徑-{string.Join(";", pathes.Select(p => p.ToString()))}", true);
                                        throw new RotatingOnSpinForbidPtException(pathes);
                                    }

                                    Agv.NavigationState.AvoidActionState.AvoidFailFlag = false;
                                    CurrentNavigationState = NAVIGATION_STATE.GoPassibleRegionWaitingPoint;
                                }
                            }
                            catch (NoPathForNavigatorException ex)
                            {
                                await RestoreClosedPathes("NoPathForNavigatorException");
                            }
                            catch (RotatingOnSpinForbidPtException ex)
                            {
                                foreach (var item in ex.pathRectangles)
                                {
                                    await DynamicClosePath(item);
                                }
                                rotatingOnSpinForbidPtExceptionStore = ex;
                                rotateConflicPathesClosedFlag = true;
                            }
                            finally
                            {
                                NAVIGATION_STATE[] NoReleaseTrafficLockYetStates = new NAVIGATION_STATE[] { NAVIGATION_STATE.GoPassibleRegionWaitingPoint, NAVIGATION_STATE.DispatchTaskToVehicleProcess, NAVIGATION_STATE.SpinAtCurrnetPoint };
                                if (!NoReleaseTrafficLockYetStates.Contains(CurrentNavigationState))
                                    ReleaseTrafficLock(ref getTrafficNavigationPrority);
                            }

                            break;
                        case NAVIGATION_STATE.NoPathCanGoAfterPathClosed:
                            await WaitAGVNotRunning("NoPathCanGoAfterPathClosed Processing");

                            IAGV _agv = Agv;
                            List<int> cannotRotateForwardToTagList = rotatingOnSpinForbidPtExceptionStore == null ? new List<int>() : rotatingOnSpinForbidPtExceptionStore.pathRectangles.Select(p => p.EndPoint.TagNumber).ToList();
                            List<MapPoint> nextPointCandidates = dynamicMapUsing.Points.Values.Where(pt => pt.StationType == STATION_TYPE.Normal && pt.Enable && !pt.IsVirtualPoint && pt.TagNumber != Agv.currentMapPoint.TagNumber)
                                                                                                         .Where(pt => !cannotRotateForwardToTagList.Contains(pt.TagNumber))
                                                                                                         .Where(pt => !OtherAGV.Any(otherAgv => otherAgv.AGVRealTimeGeometery.IsIntersectionTo(pt.GetCircleArea(ref _agv))))
                                                                                                          .OrderBy(pt => pt.CalculateDistance(Agv.currentMapPoint))
                                                                                                         .Where(pt =>
                                                                                                         {
                                                                                                             //計算目前位置與候選點位的航向角 ,
                                                                                                             var forwardAngleToPt = Tools.CalculationForwardAngle(Agv.currentMapPoint, pt);
                                                                                                             return Tools.CalculateTheateDiff(forwardAngleToPt, Agv.states.Coordination.Theta) < 30;
                                                                                                         }) //夾角排序
                                                                                                        .ToList();

                            if (nextPointCandidates.Any())
                            {
                                tempDestine = _turnPointStore = nextPointCandidates.First();
                                //需判斷在該點旋轉不可與其他車輛干涉
                                subStage = VehicleMovementStage.MoveToTurnPoint;
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                rotateConflicPathesClosedFlag = false;
                                await ReplanWork("NoPathCanGoAfterPathClosed->Go Turn Point", true, true);
                            }

                            break;
                        case NAVIGATION_STATE.MoveToDestineWithoutRotation:
                            await ReplanWork("MoveToDestineWithoutRotation Replan");

                            var trajToDest = PathFinder.GetTrajectory(_moveToDestWithoutRotationPath);
                            var dest = trajToDest.Last().Point_ID;


                            double theta = Tools.CalculationForwardAngle(_moveToDestWithoutRotationPath[_moveToDestWithoutRotationPath.Count - 2], _moveToDestWithoutRotationPath[_moveToDestWithoutRotationPath.Count - 1]);
                            trajToDest.Last().Theta = theta;

                            (TaskDownloadRequestResponse _result, clsMapPoint[] _trajectory) = await _DispatchTaskToAGV(new clsTaskDownloadData
                            {
                                Action_Type = ACTION_TYPE.None,
                                Task_Name = OrderData.TaskName,
                                Destination = dest,
                                Trajectory = trajToDest,
                            });

                            if (_result.ReturnCode == 0)
                            {
                                ReleaseTrafficLock(ref getTrafficNavigationPrority);
                                UpdateMoveStateMessage($"Move to Destine without roatation...");
                                await WaitAGVRunning();
                                await WaitAGVNotRunningAndActionFinishReported("Move to Destine without roatation..", WAIT_AGV_ACTION_FINISH_SITUATION.MOVE_ACTION_DONE, _TaskCancelTokenSource.Token);

                                if (_TaskCancelTokenSource.IsCancellationRequested)
                                    break;

                                //await WaitAGVNotRunning("等待原地旋轉面向下一點位完成..");
                                searchStartPt = await ReplanWork("等待原地旋轉面向下一點位完成..", cycleStopCommandSend: false, unRegistPtIncluedSubRegistedPt: true);
                                tempDestine = finalMapPoint;
                                await Task.Delay(50);
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                break;
                            }
                            else
                            {
                                searchStartPt = await ReplanWork("原地旋轉前 ReplanWork", unRegistPtIncluedSubRegistedPt: true);
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                break;
                            }
                            break;
                        case NAVIGATION_STATE.SpinAtCurrnetPoint:
                            try
                            {
                                var traj = PathFinder.GetTrajectory(spinTraj);
                                (TaskDownloadRequestResponse result, clsMapPoint[] trajectory) = await _DispatchTaskToAGV(new clsTaskDownloadData
                                {
                                    Action_Type = ACTION_TYPE.None,
                                    Task_Name = OrderData.TaskName,
                                    Destination = Agv.currentMapPoint.TagNumber,
                                    Trajectory = traj,
                                });

                                if (result.ReturnCode == 0)
                                {
                                    ReleaseTrafficLock(ref getTrafficNavigationPrority);

                                    UpdateMoveStateMessage($"Rotate forward to next point...");
                                    await WaitAGVRunning();
                                    await WaitAGVNotRunningAndActionFinishReported("等待原地旋轉面向下一點位完成..", WAIT_AGV_ACTION_FINISH_SITUATION.MOVE_ACTION_DONE, _TaskCancelTokenSource.Token);

                                    if (_TaskCancelTokenSource.IsCancellationRequested)
                                        break;

                                    //await WaitAGVNotRunning("等待原地旋轉面向下一點位完成..");
                                    searchStartPt = await ReplanWork("等待原地旋轉面向下一點位完成..", cycleStopCommandSend: false, unRegistPtIncluedSubRegistedPt: true);
                                    tempDestine = finalMapPoint;
                                    await Task.Delay(50);
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    break;
                                }
                                else
                                {
                                    searchStartPt = await ReplanWork("原地旋轉前 ReplanWork", unRegistPtIncluedSubRegistedPt: true);
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    break;
                                }
                            }
                            catch (Exception)
                            {
                                searchStartPt = await ReplanWork("原地旋轉前 ReplanWork", unRegistPtIncluedSubRegistedPt: true);
                                tempDestine = finalMapPoint;
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                break;
                            }
                            finally
                            {
                                ReleaseTrafficLock(ref getTrafficNavigationPrority);
                            }
                        case NAVIGATION_STATE.Avoid:
                            noPathGetTimer.Reset();
                            Agv.NavigationState.IsWaitingConflicSolve = false;
                            lastPtRgistFail = false;

                            if (Agv.NavigationState.AvoidActionState.AvoidPt?.TagNumber == Agv.currentMapPoint.TagNumber)
                            {
                                CurrentNavigationState = NAVIGATION_STATE.WaitingVehicleArriveAvoidPoint;
                                waitReachAvoidPtTimer.Restart();
                                break;
                            }

                            searchStartPt = await ReplanWork("Avoid..", unRegistPtIncluedSubRegistedPt: true);
                            subStage = VehicleMovementStage.AvoidPath;
                            tempDestine = Agv.NavigationState.AvoidActionState.AvoidToPtMoveDestine;
                            CurrentNavigationState = NAVIGATION_STATE.GetPath;
                            await Task.Delay(100);
                            break;
                        case NAVIGATION_STATE.GoPassibleRegionWaitingPoint:


                            //if (isHighProrityOrder || !IsPathPassMuiltRegions(Agv.currentMapPoint, tempDestine, out List<MapRegion> regions, out _))
                            if (Agv.IsExecutingSuperHighProrityOrderNow() || !IsPathPassMuiltRegions(dispatchCenterReturnPath.ToList(), out List<MapRegion> regions, out MapRegion nexRegion))
                                CurrentNavigationState = NAVIGATION_STATE.DispatchTaskToVehicleProcess;
                            else
                            {
                                (bool conofirmed, MapRegion nextRegion, MapPoint _nextWaitingRegionPassablePoint, bool isGoWaitPointByNormalTravaling) = await GetNextRegionWaitingPoint(regions);
                                if (conofirmed)
                                {
                                    nextWaitingRegionPassablePoint = _nextWaitingRegionPassablePoint;
                                    tempDestine = nextWaitingRegionPassablePoint;
                                    subStage = VehicleMovementStage.Traveling_To_Region_Wait_Point;
                                    Agv.NavigationState.RegionControlState.NextToGoRegion = nextRegion;
                                    searchStartPt = await ReplanWork("前往區域等待點");
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    ReleaseTrafficLock(ref getTrafficNavigationPrority);
                                }
                                else
                                {
                                    CurrentNavigationState = NAVIGATION_STATE.DispatchTaskToVehicleProcess;
                                }
                            }
                            break;
                        case NAVIGATION_STATE.DispatchTaskToVehicleProcess:
                            try
                            {
                                bool isNewPathGenByAfterNoPathGetToolLongWithClosePath = dynamicPathCloseStateAfterNoPathGetTooLong.pathRectangle != null;

                                if (isNewPathGenByAfterNoPathGetToolLongWithClosePath && dynamicPathCloseStateAfterNoPathGetTooLong.isConflicAgvRunning())
                                {
                                    //
                                    dynamicPathCloseStateAfterNoPathGetTooLong.Reset();
                                    //本來因為某AGV擋路所以動態關閉衝突路徑並取得新路線準備執行，但判斷該 GY AGV 居然開始動了=> 表示原本的路可能有機會可走，所以再返回找路線的狀態
                                    await ReplanWork("動態關閉衝突路線後，於準備使用新路徑導航前判斷到原路線可能可走行了=>返回找路線的狀態(NAVIGATION_STATE.GetPath)");
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    break;
                                }


                                if (IsPathContainPartsReplacingPt(dispatchCenterReturnPath.ToList(), out blockedPoint))
                                {
                                    searchStartPt = await ReplanWork("路徑上有因為零件更換而封閉的點位-取消派送命令");
                                    CurrentNavigationState = NAVIGATION_STATE.WaitingBlockedPtPassable;
                                    break;
                                }
                                if (featurePtDisabledFlag)
                                {
                                    searchStartPt = await ReplanWork("路徑上有因為有設備維修或異常，重新規畫路徑");
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    break;
                                }


                                isWorkStationVehicleNeedLeaveAwayRequestRaised = false;
                                Agv.NavigationState.AvoidActionState.IsAvoidRaising = false;
                                Agv.NavigationState.IsWaitingConflicSolve = false;
                                await RestoreClosedPathes("DispatchTaskToVehicleProcess");
                                noPathGetTimer.Reset();

                                lastPtRgistFail = false;
                                var newTraj = PathFinder.GetTrajectory(dispatchCenterReturnPath.ToList());
                                if (IsNewPathBeenSendPreviouse(_previsousTrajectorySendToAGV, newTraj))
                                {
                                    CurrentNavigationState = NAVIGATION_STATE.WaitingVehicleArriveDestine;
                                    break;
                                }
                                if (IsNewPathRollBackToLastPath(_previsousTrajectorySendToAGV, newTraj))
                                {
                                    searchStartPt = await ReplanWork($"Path Reverse.");
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    break;
                                }

                                _previsousTrajectorySendToAGV.AddRange(newTraj);
                                _previsousTrajectorySendToAGV = _previsousTrajectorySendToAGV.DistinctBy(pt => pt.Point_ID).ToList();

                                if (!StaMap.RegistPoint(Agv.Name, dispatchCenterReturnPath.Where(pt => pt.TagNumber != Agv.currentMapPoint.TagNumber).ToList(),
                                                        out string msg,
                                                        out List<MapPoint> registFailPtList))
                                {
                                    int autoUnregistCnt = 0;
                                    MapPoint firstCannotUnregistPt = null;
                                    foreach (var item in registFailPtList)
                                    {
                                        IAGV _registFailPtOwner = OtherAGV.FirstOrDefault(v => v.Name == StaMap.RegistDictionary[item.TagNumber].RegisterAGVName);
                                        if (_registFailPtOwner != null && item != null && item.IsShouldBeUnregistedBySpeficVehicleCheck(_registFailPtOwner))
                                        {
                                            //因為一個不該被註冊住的點位而導致註冊點位失敗...
                                            (bool success, string _msg) = await StaMap.UnRegistPoint("SYSTEM AGENT", item.TagNumber, IsBySystem: true);
                                            LogInfoAsync($"[偵測點位因其他車輛({_registFailPtOwner.Name})因解除但未解除註冊而註冊失敗] 系統自動將點位 {item.ToString()} 解除註冊- {(success ? "成功" : $"失敗:{_msg}")}", true);
                                            autoUnregistCnt += success ? 1 : 0;
                                        }
                                        else
                                        {
                                            firstCannotUnregistPt = item;
                                        }
                                    }

                                    bool isAllGarbegeRegistPtClear = autoUnregistCnt == registFailPtList.Count();
                                    if (!isAllGarbegeRegistPtClear)
                                    {
                                        if (firstCannotUnregistPt != null)
                                        {
                                            IAGV _registFailPtOwner = OtherAGV.FirstOrDefault(v => v.Name == StaMap.RegistDictionary[firstCannotUnregistPt.TagNumber].RegisterAGVName);
                                            lastPtRgistFail = true;
                                            UpdateMoveStateMessage(msg);
                                            searchStartPt = await ReplanWork("註冊點位失敗");
                                            CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                            Agv.NavigationState.currentConflicToAGV = _registFailPtOwner;
                                            break;
                                        }
                                    }
                                }

                                if (_previsousTrajectorySendToAGV.Any())
                                {
                                    var nextPathB = _previsousTrajectorySendToAGV.ToMapPoints().ToList();
                                    int currentPtIndexOfVehicle = nextPathB.FindIndex(pt => pt.TagNumber == Agv.currentMapPoint.TagNumber);
                                    nextPathB = nextPathB.Skip(currentPtIndexOfVehicle).ToList();
                                    Agv.NavigationState.UpdateNavigationPoints(nextPathB);
                                }
                                (TaskDownloadRequestResponse responseOfVehicle, clsMapPoint[] _trajectoryResponse) = await _DispatchTaskToAGV(new clsTaskDownloadData
                                {
                                    Action_Type = ACTION_TYPE.None,
                                    Task_Name = OrderData.TaskName,
                                    Destination = tempDestine.TagNumber,
                                    Trajectory = _previsousTrajectorySendToAGV.ToArray(),
                                });
                                if (responseOfVehicle.ReturnCode != TASK_DOWNLOAD_RETURN_CODES.OK)
                                {
                                    throw new AGVRejectTaskException(responseOfVehicle.ReturnCode);
                                }

                                await WaitAGVRunning();

                                Agv.NavigationState.IsWaitingConflicSolve = false;

                                CurrentNavigationState = NAVIGATION_STATE.WaitingVehicleArriveDestine;
                                break;
                            }
                            catch (PathNotDefinedException ex)
                            {
                                searchStartPt = await ReplanWork(ex.Message);
                                tempDestine = finalMapPoint;
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                break;
                            }
                            catch (VMSException ex)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                searchStartPt = await ReplanWork(ex.Message);
                                tempDestine = finalMapPoint;
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                break;
                            }
                            finally
                            {
                                ReleaseTrafficLock(ref getTrafficNavigationPrority);
                            }
                        case NAVIGATION_STATE.WaitingVehicleArriveDestine:
                            if (IsPathContainPartsReplacingPt(Agv.NavigationState.NextNavigtionPoints, out blockedPoint))
                            {
                                searchStartPt = await ReplanWork("移動過程中發現路徑上有因為零件更換而封閉的點位-Cycle Stop");
                                CurrentNavigationState = NAVIGATION_STATE.WaitingBlockedPtPassable;
                                break;
                            }
                            if (featurePtDisabledFlag)
                            {
                                searchStartPt = await ReplanWork("移動過程中發現路徑上有因為設備維修或異常而封閉的點位-Cycle Stop");
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                break;
                            }
                            NAVIGATION_STATE nextNavigationState = GetNextNavigationStateWhenWaitingVehicleArriveDestine(subStage);

                            bool _IsArriveFinalDesine = Agv.currentMapPoint.TagNumber == finalMapPoint.TagNumber;
                            bool _IsTempDestineIsFinalGoal = _previsousTrajectorySendToAGV.Any() && Agv.currentMapPoint.TagNumber == _previsousTrajectorySendToAGV.Last().Point_ID;
                            if (nextNavigationState == NAVIGATION_STATE.Completed)
                            {

                                //if (subStage == Stage)
                                await WaitAGVNotRunningAndActionFinishReported("Destine Reach", WAIT_AGV_ACTION_FINISH_SITUATION.MOVE_ACTION_DONE, _TaskCancelTokenSource.Token);
                                //else
                                //    await WaitAGVNotRunning();
                                if (subStage == VehicleMovementStage.Traveling_To_Region_Wait_Point)
                                {
                                    CurrentNavigationState = NAVIGATION_STATE.WaitingVehicleArriveRegionWaitingPoint;
                                    break;
                                }
                                if (subStage == VehicleMovementStage.AvoidPath || subStage == VehicleMovementStage.AvoidPath_Park)
                                {
                                    CurrentNavigationState = NAVIGATION_STATE.WaitingVehicleArriveAvoidPoint;
                                    break;
                                }
                                if (subStage == VehicleMovementStage.MoveToTurnPoint)
                                {
                                    subStage = Stage;
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    RestoreClosedPathes();
                                    rotateConflicPathesClosedFlag = false;
                                    rotatingOnSpinForbidPtExceptionStore = null;
                                    await ReplanWork("Reach Turn Point. Replan", true);
                                    break;
                                }
                            }
                            else if (Agv.main_state == clsEnums.MAIN_STATUS.IDLE)
                            {
                                Stopwatch sw = Stopwatch.StartNew();
                                while (Agv.main_state == clsEnums.MAIN_STATUS.IDLE)
                                {
                                    if (sw.Elapsed.TotalSeconds > 2)
                                        break;
                                    await Task.Delay(1);
                                }
                                if (Agv.main_state == clsEnums.MAIN_STATUS.IDLE)
                                {

                                    await ReplanWork("等待AGV抵達(子)終點途中車輛IDLE", true);
                                    searchStartPt = Agv.currentMapPoint;
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    break;
                                }

                            }
                            searchStartPt = _previsousTrajectorySendToAGV.Any() ? _previsousTrajectorySendToAGV.ToMapPoints().Last() : Agv.currentMapPoint;
                            CurrentNavigationState = nextNavigationState;
                            //throw new TaskCanceledException();
                            break;
                        case NAVIGATION_STATE.WaitingVehicleArriveAvoidPoint:

                            MapPoint avoidPt = Agv.NavigationState.AvoidActionState.AvoidPt;

                            bool isAGVArriveAvoidPoint = avoidPt?.TagNumber == Agv.currentMapPoint.TagNumber && Agv.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.RUN;
                            if (isAGVArriveAvoidPoint)
                            {

                                waitReachAvoidPtTimer.Reset();
                                Agv.NavigationState.AvoidActionState.IsAvoidRaising = false;
                                searchStartPt = await ReplanWork("Arrive Avoid Pt and replan to final goal", unRegistPtIncluedSubRegistedPt: true);

                                var avoidToAgv = Agv.NavigationState.AvoidActionState.AvoidToVehicle;
                                CancellationTokenSource cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                UpdateMoveStateMessage($"Wait be yielded vehicle Pass");
                                await Task.Delay(500);
                                bool _isAnotherVehicleStartPass = false;


                                if (avoidToAgv.CurrentRunningTask().ActionType != ACTION_TYPE.None)
                                {
                                    while (avoidToAgv.currentMapPoint.StationType != STATION_TYPE.Normal)
                                    {
                                        if (cancellationTokenSource.IsCancellationRequested)
                                        {
                                            LogInfoAsync($"等待{avoidToAgv?.Name}退出工作站超時，重新規畫路徑", true);
                                            break;
                                        }
                                        await Task.Delay(500);
                                    }
                                }
                                else
                                {
                                    while (!(_isAnotherVehicleStartPass = (avoidToAgv?.main_state == clsEnums.MAIN_STATUS.RUN)))
                                    {
                                        if (cancellationTokenSource.IsCancellationRequested)
                                        {
                                            LogInfoAsync($"等待{avoidToAgv?.Name}狀態變為 RUN 超時，重新規畫路徑", true);
                                            break;
                                        }
                                        await Task.Delay(1000);
                                    }
                                }

                                if (Agv.NavigationState.AvoidActionState.deadLockSolveRecord != null)
                                {
                                    Agv.NavigationState.AvoidActionState.deadLockSolveRecord.finishAvoidTimeStamp = DateTime.Now;
                                    Agv.NavigationState.AvoidActionState.deadLockSolveRecord.isHighPriorityVehiclePassThroughSuccess = _isAnotherVehicleStartPass;
                                    DispatchCenter.TrafficDeadLockMonitor.UpdateDeadLockRecord(Agv.NavigationState.AvoidActionState.deadLockSolveRecord);
                                }
                                subStage = Stage;
                                tempDestine = finalMapPoint;
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                            }
                            break;
                        case NAVIGATION_STATE.WaitingVehicleArriveRegionWaitingPoint:
                            waitRegionEnterableTimer.Start();
                            bool isAGVArriveWaitingPoint = tempDestine.TagNumber == Agv.currentMapPoint.TagNumber && Agv.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.RUN;
                            var regionWaitingForPassOrIn = Agv.NavigationState.RegionControlState.NextToGoRegion;
                            if (isAGVArriveWaitingPoint)
                            {
                                Agv.NavigationState.ResetNavigationPoints();
                                UpdateStateDisplayMessage($"等待-{regionWaitingForPassOrIn.Name}可進入或通過");
                            }
                            await Task.Delay(1000);
                            bool isWaitTimeout = waitRegionEnterableTimer.Elapsed.TotalSeconds > 10;
                            var regionState = RegionManager.GetRegionStateByName(regionWaitingForPassOrIn.Name);
                            if (regionState == null)
                            {
                                waitRegionEnterableTimer.Reset();
                                searchStartPt = await ReplanWork("Region Is Null. WTF. 重新開始正常導航");
                                tempDestine = finalMapPoint;
                                subStage = Stage;
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                break;
                            }
                            if (isWaitTimeout)
                            {
                                PathPlaner planner = new PathPlaner(dynamicMapUsing);
                                var wrappers = await planner.GetPathPlanResult(Agv, Agv.currentMapPoint.TagNumber, finalMapPoint.TagNumber);
                                await RestoreClosedPathes("Restore Map Use After ");

                                Agv.NavigationState.IsWaitingConflicSolve = true;
                                Agv.NavigationState.currentConflicToAGV = wrappers.shortestPathWrapper?.conflicVehicles.FirstOrDefault();

                                UpdateMoveStateMessage($"等待區域可進入已超過 10秒..(與{Agv.NavigationState.currentConflicToAGV?.Name})");

                                if (Agv.NavigationState.AvoidActionState.IsAvoidRaising)
                                {
                                    CurrentNavigationState = NAVIGATION_STATE.Avoid;
                                    break;
                                }
                            }
                            if (regionState.IsEnterable)
                            {
                                waitRegionEnterableTimer.Reset();
                                searchStartPt = await ReplanWork("Region Is Enterable");
                                tempDestine = finalMapPoint;
                                subStage = Stage;
                                CurrentNavigationState = NAVIGATION_STATE.GetPath;
                            }
                            break;
                        case NAVIGATION_STATE.WaitingBlockedPtPassable:

                            if (blockedPoint != null)
                            {
                                bool isBlockedPtIsFinalPoint = blockedPoint.TagNumber == finalMapPoint.TagNumber;

                                if (!isBlockedPtIsFinalPoint)
                                    waitBlockedPtPassableTimer.Start();
                                bool isPointReleased = !DispatchCenter.TagListOfInFrontOfPartsReplacingWorkstation.Contains(blockedPoint.TagNumber);
                                if (isPointReleased)
                                {
                                    waitBlockedPtPassableTimer.Reset();
                                    CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                    break;
                                }
                                else
                                {
                                    UpdateMoveStateMessage($"等待因設備更換零件而暫時封閉的點位可通行...({waitBlockedPtPassableTimer.Elapsed},Pt_{blockedPoint.Graph.Display})");

                                    if (waitBlockedPtPassableTimer.Elapsed.TotalSeconds > TrafficControlCenter.TrafficControlParameters.Navigation.TimeoutWhenWaitPtPassableByEqPartReplacing)
                                    {
                                        waitBlockedPtPassableTimer.Reset();
                                        await DynamicClosePathToPt(blockedPoint);
                                        CurrentNavigationState = NAVIGATION_STATE.GetPath;
                                        UpdateMoveStateMessage($"等待零件更換達30秒，開始繞行");
                                        await Task.Delay(1000);
                                        break;
                                    }
                                }
                            }

                            break;
                        case NAVIGATION_STATE.CycleStopReplan:
                            break;
                        case NAVIGATION_STATE.Completed:
                            if (Agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN)
                                throw new AGVStatusDownException();
                            return;
                        default:
                            break;
                    }

                    await Task.Delay(100, _TaskCancelTokenSource.Token);
                }


                async Task<MapPoint> ReplanWork(string message, bool cycleStopCommandSend = true, bool unRegistPtIncluedSubRegistedPt = false)
                {
                    reportedPointIndexStored = -1;
                    if (cycleStopCommandSend)
                        await CycleStopRequestAsync(message);
                    await StaMap.UnRegistPointsOfAGVRegisted(Agv, unRegistPtIncluedSubRegistedPt);
                    Agv.NavigationState.ResetNavigationPoints();
                    _previsousTrajectorySendToAGV.Clear();
                    return Agv.currentMapPoint;
                }
            }
            catch (TaskCanceledException ex)
            {
                if (Agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN)
                    throw new AGVStatusDownException();
                UpdateStateDisplayMessage($"任務取消中");


                if (!sendCycleStopRequestToAGVWhenOrderCanceled && Agv.main_state == clsEnums.MAIN_STATUS.RUN)
                {
                    logger.Trace("無發送 cycle stop 請求給 AGV的任務取消模式進行中 等待AGV上報 Action Finish");
                    await Task.Delay(500);
                    Agv.TaskExecuter.InvokeCycleStopRequested();
                    await WaitAGVNotRunningAndActionFinishReported("任務取消", WAIT_AGV_ACTION_FINISH_SITUATION.MOVE_ACTION_DONE, CancellationToken.None);
                    await SendCancelRequestToAGV();
                }
                else
                {
                    await SendCancelRequestToAGV();
                    await WaitAGVNotRunning("After send cancel request");
                    await Task.Delay(100);
                    await SendCancelRequestToAGV();
                    //清空車載任務用
                }

                throw ex;
            }
            catch (Exception ex)
            {
                throw;
            }
            finally
            {
                if (Agv.options.Simulation && Agv.states.AGV_Status == clsEnums.MAIN_STATUS.RUN)
                    Agv.AgvSimulation.runningSTatus.AGV_Status = clsEnums.MAIN_STATUS.IDLE;
                await WaitAGVNotRunning("Task End.");
                StaMap.OnDefaultMapChanged -= PathFinder_OnDefaultMapChanged;
                dynamicMapUsing = null;
                Agv.NavigationState.StateReset();
                Agv.OnMapPointChanged -= Agv_OnMapPointChanged;
                Agv.TaskExecuter.OnNavigatingReported -= TaskExecuter_OnNavigatingReported;
                ReleaseTrafficLock();
                InvokeTaskDoneEvent();

            }
            void PathFinder_OnDefaultMapChanged(object? sender, Map newMap)
            {
                UpdateUsingMapFromGlobalMapObject();
            }
            //return base.StartNavigation(_finalMapPoint);
        }
        List<int> keepRegistTags = new List<int>();
        private void TaskExecuter_OnNavigatingReported(object? sender, FeedbackData feedbackData)
        {
            Task.Run(async () =>
            {
                await Task.Delay(200);
                if (!_previsousTrajectorySendToAGV.Any())
                    return;

                int pointIndex = feedbackData.PointIndex; //0->1->2->3
                int pointTagReported = _previsousTrajectorySendToAGV[pointIndex].Point_ID;

                logger.Trace($"Navigating status reported. Tag:{pointTagReported}");

                List<MapPoint> stillShouldBeRegitedcandidates = new List<MapPoint>();
                List<MapPoint> registedByNewPoint = Agv.currentMapPoint.GetRegistPoints();
                stillShouldBeRegitedcandidates.AddRange(registedByNewPoint);
                stillShouldBeRegitedcandidates.AddRange(Agv.NavigationState.NextNavigtionPoints.SelectMany(pt => pt.GetRegistPoints()).ToList());

                bool isNotUpdate = pointIndex == reportedPointIndexStored;
                bool isLostTag = pointIndex - reportedPointIndexStored > 1;
                bool isMisstag = isNotUpdate || isLostTag;

                if (keepRegistTags.Any())
                {
                    List<int> needUnRegistTagsOfBypassed = keepRegistTags.Where(tag => stillShouldBeRegitedcandidates.All(ptTrack => ptTrack.TagNumber != tag)).ToList();
                    if (needUnRegistTagsOfBypassed.Any())
                    {
                        logger.Trace($"解除前次被保留註冊的 miss tag=>{string.Join(",", needUnRegistTagsOfBypassed)}");

                        Agv.NavigationState.RemoveMissTagPtOfNextNavigationPoints(needUnRegistTagsOfBypassed);
                        StaMap.UnRegistPoints(Agv.Name, needUnRegistTagsOfBypassed);
                    }
                }

                if (isMisstag)
                {
                    if (isLostTag)
                    {
                        // new 4 => last 1  , miss 2,3
                        int missNum = pointIndex - reportedPointIndexStored - 1; //4-1-1 = 2

                        List<int> missTags = _previsousTrajectorySendToAGV.Skip(reportedPointIndexStored + 1).Take(missNum)
                                                            .Select(pt => pt.Point_ID).ToList();

                        logger.Warn($"miss tag.new index=> {pointIndex}. last index => {reportedPointIndexStored}");
                        logger.Warn($"miss tags => {string.Join(",", missTags)} ");

                        NotifyServiceHelper.WARNING($"{Agv.Name} miss tag => {string.Join(",", missTags)} ");

                        List<int> needUnRegistTags = missTags.Where(tag => stillShouldBeRegitedcandidates.All(ptTrack => ptTrack.TagNumber != tag)).ToList();
                        keepRegistTags = missTags.Where(tag => !needUnRegistTags.Contains(tag)).ToList();

                        LogInfoAsync($"計算不屬於導航中點位的子註冊點所以重新解除註冊的 tags => {string.Join(",", needUnRegistTags)} ", true);

                        Agv.NavigationState.RemoveMissTagPtOfNextNavigationPoints(needUnRegistTags);

                        StaMap.UnRegistPoints(Agv.Name, needUnRegistTags);
                    }
                }
                reportedPointIndexStored = pointIndex;
            });
        }

        private async Task<bool> RaiseLeaveAwayReuest(IAGV? conflicAGV, string reason = "")
        {
            if (conflicAGV == null)
                return true;

            UpdateMoveStateMessage($"嘗試請求-{conflicAGV.Name}離開 {conflicAGV.currentMapPoint.ToString()}({reason})");
            bool isWorkStationVehicleNeedLeaveAwayRequestRaised = true;
            var requestArgs = new RequestVehicleLeaveWorkStationArgs
            {
                raisedReqestVehicle = Agv,
                toAvoidVehicle = conflicAGV,
            };
            OnRequestVehicleLeaveWorkStationRequest.Invoke(requestArgs);
            if (requestArgs.alarmCode != ALARMS.NONE)
            {

                //AGVSSerivces.TRAFFICS.DisableRackColumnTemptory(conflicAGV.currentMapPoint.TagNumber);
                UpdateMoveStateMessage($"請求-{conflicAGV.Name}離開 {conflicAGV.currentMapPoint.ToString()}失敗...!!!");
                await Task.Delay(1000);
                throw new VMSException(requestArgs.alarmCode);
            }
            else
            {
                UpdateMoveStateMessage($"請求-{conflicAGV.Name}離開 {conflicAGV.currentMapPoint.ToString()}OK!!!");
                NotifyServiceHelper.SUCCESS($"Raise {conflicAGV.Name} leave from workstation success");
                await Task.Delay(1000);
            }

            return isWorkStationVehicleNeedLeaveAwayRequestRaised;
        }

        /// <summary>lo
        /// 
        /// </summary>
        /// <param name="conflicAGV"></param>
        /// <returns></returns>
        private bool IsRotaionAtFinalPtWillConflicToOtherAGVInBuffer(out IAGV? conflicAGV)
        {
            conflicAGV = null;
            //最後停在b
            MapPoint finalPt = finalMapPoint;
            var rotationArea = PathPlaner.GetRotationGeomtryOfAgvAtSpeficPt(Agv, finalPt);
            //與其他不在主幹道上之車輛是否有即時車體干涉
            conflicAGV = OtherAGV.Where(_vehicle => _isVehicleAtBufferOrChargeStation(_vehicle))
                                 .FirstOrDefault(_vehicle => rotationArea.IsIntersectionTo(PathPlaner.GetRectangleGeomtryWithExpandOfAgvAtSpeficPt(_vehicle, _vehicle.states.Coordination, false)));
            bool _isVehicleAtBufferOrChargeStation(IAGV agv)
            {
                STATION_TYPE[] bufferOrChargeTypes = new[] { STATION_TYPE.Charge_Buffer, STATION_TYPE.Charge, STATION_TYPE.Buffer };
                return bufferOrChargeTypes.Contains(agv.currentMapPoint.StationType);
            }

            return conflicAGV != null;
        }

        private bool TryReplanTrajectoyByWorkStationOccupiedStateCheck(IEnumerable<MapPoint> dispatchCenterReturnPath, out List<MapPoint> newPath, out IAGV conflicAGV, out bool needRaisedAvoidAction)
        {
            needRaisedAvoidAction = false;
            MapPoint predictPt = GetPredictPt();
            newPath = dispatchCenterReturnPath.ToList();
            bool _isDestineOccupied = IsDestineOccupied(out IAGV? occupiedAGV);
            conflicAGV = occupiedAGV;
            if (conflicAGV != null && conflicAGV.IsWaitingLeaveWorkstationNow())
            {
                needRaisedAvoidAction = false;
                return true;
            }
            if (!_isDestineOccupied)
                return false;

            //確認佔據車輛的狀態 : RUN 而且任務不是充電=> 會退出 , DOWN => 當機了也不用想著要把他趕出來,因為人需要介入處理 自然會把車子拖出來

            var currentOrderActionOfConflicVehicle = conflicAGV.CurrentRunningTask().OrderData.Action;

            bool _isVehicleRunningAndLeaveWorkStationFuture = conflicAGV.main_state == clsEnums.MAIN_STATUS.RUN && (currentOrderActionOfConflicVehicle != ACTION_TYPE.Charge && currentOrderActionOfConflicVehicle != ACTION_TYPE.Park);
            bool _isVehicleDown = conflicAGV.main_state == clsEnums.MAIN_STATUS.DOWN;

            needRaisedAvoidAction = !_isVehicleRunningAndLeaveWorkStationFuture && !_isVehicleDown;

            MapRectangle spinRegion = GetSpinRegionToPredict();

            Agv.NavigationState.UpdateNavigationPointsForPathCalculation(dispatchCenterReturnPath);
            MapRectangle? conflicRegion = Agv.NavigationState.NextPathOccupyRegionsForPathCalculation.FirstOrDefault(v => v.IsIntersectionTo(spinRegion));

            if (conflicRegion != null)
            {
                List<int> conflcTags = new List<int>() { conflicRegion.StartPoint.TagNumber, conflicRegion.EndPoint.TagNumber };
                int indexOfCanStop = newPath.Where(pt => pt.TagNumber != conflicRegion.StartPoint.TagNumber && pt.TagNumber != conflicRegion.EndPoint.TagNumber && pt.TagNumber != spinRegion.StartPoint.TagNumber)
                                            .ToList()
                                            .FindLastIndex(pt => !pt.IsVirtualPoint && pt.TagNumber != conflicRegion.StartPoint.TagNumber);
                newPath = newPath.Take(indexOfCanStop + 1).ToList();
                return true;
            }
            else
                return false;

            #region local methods

            bool IsDestineOccupied(out IAGV? _occupiedAGV)
            {
                _occupiedAGV = OtherAGV.FirstOrDefault(v => v.currentMapPoint.TagNumber == predictPt.TagNumber || IsVehicleGoingToDestine(v));
                return _occupiedAGV != null;
            }

            MapRectangle GetSpinRegionToPredict()
            {
                if (predictPt.StationType == MapPoint.STATION_TYPE.Normal)
                {
                    return Tools.CreateSquare(predictPt, occupiedAGV.NavigationState.lengthWithExpand);
                }
                else
                {
                    MapPoint entryPoint = predictPt.TargetNormalPoints().First();
                    return Tools.CreateSquare(entryPoint, occupiedAGV.NavigationState.lengthWithExpand);
                }
            }
            MapPoint GetPredictPt()
            {
                bool isNormalMoveOrder = this.OrderData.Action == ACTION_TYPE.None;
                if (isNormalMoveOrder)
                    return finalMapPoint;
                else
                {
                    if (subStage == Stage)
                    {
                        if (OrderData.need_change_agv)
                        {
                            return this.OrderData.TransferFromTag.GetMapPoint();
                        }
                        else
                        {
                            if (this.Stage == VehicleMovementStage.Traveling_To_Source)
                                return this.OrderData.From_Station_Tag.GetMapPoint();
                            else
                                return this.OrderData.To_Station_Tag.GetMapPoint();
                        }
                    }
                    else if (subStage == VehicleMovementStage.AvoidPath)
                    {
                        return Agv.NavigationState.AvoidActionState.AvoidPt;
                    }
                    else
                    {
                        return Agv.currentMapPoint;
                    }
                }
            }
            bool IsVehicleGoingToDestine(IAGV v)
            {
                bool isExecutingOrder = v.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;
                if (!isExecutingOrder || v.main_state == clsEnums.MAIN_STATUS.DOWN || v.online_state == clsEnums.ONLINE_STATE.OFFLINE)
                    return false;
                TaskBase? currentTask = v.CurrentRunningTask();
                if (currentTask == null)
                    return false;
                return (currentTask?.Stage == VehicleMovementStage.WorkingAtDestination || currentTask.Stage == VehicleMovementStage.WorkingAtSource) && currentTask.DestineTag == predictPt.TagNumber;
            }
            #endregion

        }


        protected override async Task<bool> DynamicClosePath(MapRectangle pathRect)
        {
            var startPtOfPathClose = pathRect.StartPoint;
            var endPtOfPathClose = pathRect.EndPoint;
            bool isSinglePointDetected = startPtOfPathClose.TagNumber == endPtOfPathClose.TagNumber;
            (bool removed, MapPath? path) = dynamicMapUsing.TryRemovePathDynamic(startPtOfPathClose, endPtOfPathClose);
            return removed;
        }

        protected override async Task<bool> RestoreClosedPathes(string triggerBy = "")
        {
            try
            {
                logger.Trace($"RestoreClosedPathes:Trigger By [{triggerBy}]");
                dynamicMapUsing = StaMap.GetMapClone();
                return true;
            }
            catch (Exception ex)
            {
                return false;
            }

        }

        private List<MapPoint> GetSpinAtCurrentPtMapPointTrajectory(double forwardAngleWhenSpinAtCurrnetPoint)
        {
            var spinPt = Agv.currentMapPoint.Clone();
            spinPt.Direction = forwardAngleWhenSpinAtCurrnetPoint;
            List<MapPoint> trajPt = new List<MapPoint>() { spinPt };
            return trajPt;
        }

        private string GetConflicMsg(List<MapPoint>? conflicPoints)
        {
            if (conflicPoints == null || !conflicPoints.Any())
                return "";

            if (conflicPoints.Count == 1)
                return $"發生衝突-點位: Tag-{conflicPoints.First().TagNumber},{conflicPoints.First().Graph.Display}";
            else
            {
                string conflicPtStart = conflicPoints[0].Graph.Display;
                string conflicPtEnd = conflicPoints[1].Graph.Display;

                return $"發生衝突-{conflicPtStart}->{conflicPtEnd}";
            }
        }

        private void StaMap_OnPointsDisabled(object? sender, List<MapPoint> disabledPtList)
        {
            var nextTags = Agv.NavigationState.NextNavigtionPoints.Select(pt => pt.TagNumber).ToList();

            var disabledTag = disabledPtList.Select(pt => pt.TagNumber).ToList();

            featurePtDisabledFlag = nextTags.Intersect(disabledTag).Any();
        }

        private async Task DynamicClosePathToPt(MapPoint blockedPoint)
        {
            var toTempClosedRegions = StaMap.Map.Points.Values.Where(pt => pt.TargetNormalPoints().Any(pt => pt.TagNumber == blockedPoint.TagNumber))
                                    .Select(pt =>
                                    {
                                        return Tools.GetPathRegionsWithRectangle(new List<MapPoint> { pt, blockedPoint }, 1, 1).First();
                                    }).ToList();

            toTempClosedRegions.ForEach(async rect =>
            {
                await DynamicClosePath(rect);
            });
        }
        private async Task<bool> WaitTrafficLock()
        {
            bool getSignal = await DispatchCenter.pathDispatchLock.WaitAsync(TimeSpan.FromSeconds(10));
            return getSignal;
        }
        private static void ReleaseTrafficLock(ref bool getTrafficNavigationPrority)
        {
            try
            {
                if (!getTrafficNavigationPrority)
                    return;
                DispatchCenter.pathDispatchLock.Release();
                getTrafficNavigationPrority = false;
            }
            catch (Exception ex)
            {
            }
        }
        private static void ReleaseTrafficLock()
        {
            try
            {
                DispatchCenter.pathDispatchLock.Release();
            }
            catch (Exception ex)
            {
            }
        }

        private bool _IsArriveFinalDestine(int refTag)
        {
            try
            {
                if (subStage == VehicleMovementStage.MoveToTurnPoint)
                    return refTag == _turnPointStore.TagNumber;
                if (subStage == Stage)
                    return refTag == finalMapPoint.TagNumber;
                else if (subStage == VehicleMovementStage.Traveling_To_Region_Wait_Point)
                    return refTag == nextWaitingRegionPassablePoint.TagNumber;
                else if (subStage == VehicleMovementStage.AvoidPath)
                    return refTag == Agv.NavigationState.AvoidActionState?.AvoidPt?.TagNumber;
                else if (subStage == VehicleMovementStage.AvoidPath_Park)
                    return refTag == Agv.NavigationState.AvoidActionState?.AvoidToPtMoveDestine?.TagNumber;
                else
                    return false;
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"判斷是否抵達目前子終點(Tag {refTag}) 過程中失敗，返回 FALSE");
                return false;
            }
        }
        private NAVIGATION_STATE GetNextNavigationStateWhenWaitingVehicleArriveDestine(VehicleMovementStage subStage)
        {


            bool _IsTempDestineIsFinalGoal = _previsousTrajectorySendToAGV.Any() && Agv.currentMapPoint.TagNumber == _previsousTrajectorySendToAGV.Last().Point_ID;

            if (_IsArriveFinalDestine(Agv.currentMapPoint.TagNumber))
            {
                return NAVIGATION_STATE.Completed;
            }
            else
            {

                if (_IsTempDestineIsFinalGoal)
                    return NAVIGATION_STATE.GetPath;


                int previousTagOfTempDestine = -1;
                if (_previsousTrajectorySendToAGV.Any() && _previsousTrajectorySendToAGV.Count >= 2)
                {
                    previousTagOfTempDestine = _previsousTrajectorySendToAGV[_previsousTrajectorySendToAGV.Count - 2].Point_ID;
                    bool _IsArrivedGetPathAblePt = previousTagOfTempDestine == Agv.currentMapPoint.TagNumber;
                    bool _IsWillGoToFinalDestine = _IsArriveFinalDestine(_previsousTrajectorySendToAGV.Last().Point_ID);
                    if (_IsArrivedGetPathAblePt && !_IsWillGoToFinalDestine)
                        return NAVIGATION_STATE.GetPath;
                    return NAVIGATION_STATE.WaitingVehicleArriveDestine;
                }
                else
                    return NAVIGATION_STATE.WaitingVehicleArriveDestine;
            }
        }

        private bool IsNewPathBeenSendPreviouse(IEnumerable<clsMapPoint> previsousTrajectorySendToAGV, IEnumerable<clsMapPoint> newTraj)
        {
            if (!previsousTrajectorySendToAGV.Any() || previsousTrajectorySendToAGV.Count() < 2)
                return false;

            if (!newTraj.Any() || newTraj.Count() < 2)
                return false;
            int lasetTrajCount = previsousTrajectorySendToAGV.Count();
            int newTragCount = newTraj.Count();

            if (lasetTrajCount != newTragCount)
                return false;

            for (int i = 0; i < newTragCount; i++)
            {
                if (previsousTrajectorySendToAGV.ToList()[i].Point_ID != newTraj.ToList()[i].Point_ID)
                    return false;
            }
            return true;
        }
        private bool IsNewPathRollBackToLastPath(IEnumerable<clsMapPoint> previsousTrajectorySendToAGV, IEnumerable<clsMapPoint> newTraj)
        {
            if (!previsousTrajectorySendToAGV.Any() || previsousTrajectorySendToAGV.Count() < 2)
                return false;

            if (!newTraj.Any() || newTraj.Count() < 2)
                return false;

            var lastTrajFiltered = previsousTrajectorySendToAGV.Where(pt => pt.Point_ID != newTraj.First().Point_ID);
            return lastTrajFiltered.Any(p => newTraj.Select(p => p.Point_ID).Contains(p.Point_ID));
        }
        public override void UpdateMoveStateMessage(string msg)
        {
            string subMsg = string.Empty;
            string remainDistanceMsg = $"{Math.Round(Agv.NavigationState.remainNavigationDistance, 1)} m->{currentPathChioseType}";
            if (Debugger.IsAttached)
                subMsg = CurrentNavigationState == NAVIGATION_STATE.Pendding ? "" : $"\r\n[{_navigationStateDescription}_{subStage}_isWaitingForLeaveWorkStation :{Agv.IsWaitingLeaveWorkstationNow()}]";
            base.UpdateMoveStateMessage($"{msg}{subMsg}({remainDistanceMsg})");
        }

        private PATH_CHIOSE GetPathChoise(bool lastPtRgistFail, bool noPathTooLong, bool isWaitingForNotMovableVehicle)
        {
            bool isFarToDestineAndNoConflic = Agv.NavigationState.currentConflicToAGV != null && Agv.NavigationState.remainNavigationDistance > 10;
            bool isSuperOrder = OrderData.IsHighestPriorityTask;

            if (isWaitingForNotMovableVehicle)
                return PATH_CHIOSE.SECONDARY_PATH;

            if (isSuperOrder)
                return PATH_CHIOSE.SHOREST_PATH;

            if (lastPtRgistFail || noPathTooLong || subStage == VehicleMovementStage.AvoidPath || subStage == VehicleMovementStage.AvoidPath_Park)
                return PATH_CHIOSE.SECONDARY_PATH;

            //if (VMSManager.IsHighProrityVehicle(Agv, out double weight))
            //    return PATH_CHIOSE.SHOREST_PATH;
            //else
            return PATH_CHIOSE.SECONDARY_PATH;
        }
        private bool IsRotationAndConflicToOtherVehicleAtWorkStations(IEnumerable<MapPoint>? path, out List<MapRectangle> conflicPathes)
        {

            conflicPathes = new List<MapRectangle>();
            if (path != null && path.Any())
            {
                var _path = path.ToList();
                IAGV refAGV = this.Agv;
                //first spin

                for (int i = 0; i < _path.Count; i++)
                {
                    var pathSegments = _path.Skip(i).Take(3).ToList();

                    if (pathSegments.Count() == 3)
                    {
                        double forwardTheta1 = Tools.CalculationForwardAngle(pathSegments[0], pathSegments[1]);
                        double forwardTheta2 = Tools.CalculationForwardAngle(pathSegments[1], pathSegments[2]);

                        if (Tools.CalculateTheateDiff(forwardTheta1, forwardTheta2) >= 45)
                        {
                            var rotationArea = pathSegments[1].GetCircleArea(ref refAGV, 1);

                            bool conflicToOtherAgv = OtherAGV.Where(agv => agv.currentMapPoint.StationType != MapPoint.STATION_TYPE.Normal).ToList()
                                                             .Any(agv => agv.AGVRealTimeGeometery.IsIntersectionTo(rotationArea));
                            if (conflicToOtherAgv)
                                conflicPathes.Add(Tools.GetPathRegionsWithRectangle(new List<MapPoint> { pathSegments[1], pathSegments[2] }, Agv.NavigationState.vehicleWidth, Agv.NavigationState.vehicleLength).First());
                        }
                    }

                }

            }

            return conflicPathes.Any();



        }
        private bool IsRotationAndForbidFirstMove(IEnumerable<MapPoint>? path, out MapRectangle firstPath)
        {
            firstPath = null;
            if (path != null && path.Count() > 1 && Agv.currentMapPoint.TagNumber == path.First().TagNumber && path.First().SpinMode == 1)
            {
                List<MapPoint> _pathDetecting = path.ToList();
                //檢查是否當前位置是否為不可旋轉點且轉向下一個目標需旋轉
                double agvCurrentAngle = Agv.states.Coordination.Theta;
                //行駛至下一個點的朝向角
                double forwardAngleToNextPoint = Tools.CalculationForwardAngle(_pathDetecting[0], _pathDetecting[1]);
                double angleToTurn = Tools.CalculateTheateDiff(agvCurrentAngle, forwardAngleToNextPoint);
                if (angleToTurn > 45)
                {
                    firstPath = new AGVSystemCommonNet6.MAP.Geometry.MapRectangle()
                    {
                        StartPoint = _pathDetecting[0],
                        EndPoint = _pathDetecting[1]
                    };
                    return true;
                }
                else
                    return false;
            }
            else
                return false;
        }


        private bool IsRotationOnEntryPointHasWhenWorkStationHasVehicle(IEnumerable<MapPoint>? path, out MapRectangle firstPath)
        {
            firstPath = null;
            if (path == null || !path.Any() || path.Count() < 2)
                return false;

            MapPoint firstPt = path.First();

            bool isAgvLocatinFirstPt = Agv.currentMapPoint.TagNumber == firstPt.TagNumber;

            if (!isAgvLocatinFirstPt)
                return false;

            var workStationPtTags = firstPt.TargetWorkSTationsPoints().ToList().Select(pt => pt.TagNumber).ToList();
            var conflicVehilces = OtherAGV.Where(agv => workStationPtTags.Contains(agv.currentMapPoint.TagNumber))
                    .Where(agv => agv.AGVCurrentPointGeometery.IsIntersectionTo(Agv.AGVRotaionGeometry)).ToList();
            if (!conflicVehilces.Any())
                return false;

            List<MapPoint> _pathDetecting = path.ToList();
            double agvCurrentAngle = Agv.states.Coordination.Theta;
            double forwardAngleToNextPoint = Tools.CalculationForwardAngle(_pathDetecting[0], _pathDetecting[1]);
            double angleToTurn = Tools.CalculateTheateDiff(agvCurrentAngle, forwardAngleToNextPoint);

            bool willRotation = angleToTurn > 45;
            if (!willRotation)
                return false;

            firstPath = new AGVSystemCommonNet6.MAP.Geometry.MapRectangle()
            {
                StartPoint = _pathDetecting[0],
                EndPoint = _pathDetecting[1]
            };
            return true;
        }


        private bool IsRotationOnEntryPointHasWhenWorkStationHasVehicle(IEnumerable<MapPoint>? path, out MapRectangle[] conflicPathes)
        {
            conflicPathes = null;
            bool beginDetect = IsRotationOnEntryPointHasWhenWorkStationHasVehicle(path, out MapRectangle _);
            if (!beginDetect)
                return false;
            else
            {
                //擴充. 返回所有須迴轉路線

                MapPoint firstPoint = path.First();

                conflicPathes = firstPoint.TargetNormalPoints().Where(nextPoint => _willRotation(new List<MapPoint>() { firstPoint, nextPoint }))
                                                                .Select(nextPoint => new MapRectangle() { StartPoint = firstPoint, EndPoint = nextPoint })
                                                                .ToArray();
                bool _willRotation(List<MapPoint> path)
                {
                    double agvCurrentAngle = Agv.states.Coordination.Theta;
                    double forwardAngleToNextPoint = Tools.CalculationForwardAngle(path[0], path[1]);
                    double angleToTurn = Tools.CalculateTheateDiff(agvCurrentAngle, forwardAngleToNextPoint);
                    return angleToTurn > 45;
                }
                return conflicPathes.Any();
            }
        }
    }
}
