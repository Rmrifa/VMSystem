using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Exceptions;
using AGVSystemCommonNet6.GPMRosMessageNet.Messages;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.VMS;
using AGVSystemCommonNet6.Notify;
using System.Diagnostics;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.ConflicDetection;
using VMSystem.VMS;
using static EquipmentManagment.MainEquipment.clsEQ;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    public abstract class LoadUnloadTask : TaskBase
    {

        public class ReleaseEntryPtRequest
        {
            public bool Accept { get; set; } = false;
            public MapPoint EntryPoint { get; internal set; } = new MapPoint();
            public IAGV Agv { get; internal set; }

            public string Message { get; internal set; } = string.Empty;
        }

        private MapPoint EntryPoint = new();
        private MapPoint EQPoint = new();
        private MapPoint AGVNeedToReachEQPoint = new();
        private ManualResetEvent WaitAGVReachWorkStationMRE = new ManualResetEvent(false);
        private string cargoIDMounted = "";
        public static event EventHandler<ReleaseEntryPtRequest> OnReleaseEntryPointRequesting;
        public override VehicleMovementStage Stage => throw new NotImplementedException();

        public override ACTION_TYPE ActionType => throw new NotImplementedException();

        public override bool IsAGVReachDestine
        {
            get
            {
                return Agv.states.Last_Visited_Node == this.TaskDonwloadToAGV.Homing_Trajectory[0].Point_ID;
            }
        }
        public override void DetermineThetaOfDestine(clsTaskDownloadData _taskDownloadData)
        {
            throw new NotImplementedException();
        }
        protected abstract void UpdateActionDisplay();

        protected bool isLoadCargoToPortFinishReported = false;
        public override void CreateTaskToAGV()
        {
            base.CreateTaskToAGV();

            EQPoint = AGVNeedToReachEQPoint = StaMap.GetPointByTagNumber(GetDestineWorkStationTagByOrderInfo(OrderData));
            EntryPoint = GetEntryPointsOfWorkStation(EQPoint, Agv.currentMapPoint);

            if ((VMSManager.hasMixedSubmarineAndForkAgv || VMSManager.hasMixedForkLength) && IsDestineHasTwoTagSetup(EQPoint.TagNumber, out List<MapPoint> workStationTagMapPoints))
            {
                var sortedByDistance = workStationTagMapPoints.OrderByDescending(pt => pt.CalculateDistance(EntryPoint)).ToArray(); //使用與進入點的距離排序(降序)=> 距離進入點較遠的點-> 短版 | 距離進入點較近的點-> 長版
                bool isShorterAGV = Agv.model == clsEnums.AGV_TYPE.SUBMERGED_SHIELD || Agv.model == clsEnums.AGV_TYPE.FORK;
                AGVNeedToReachEQPoint = sortedByDistance[isShorterAGV ? 0 : 1];
            }

            cargoIDMounted = Agv.states.CSTID.Any() ? Agv.states.CSTID[0] : "";

            if (cargoIDMounted.ToLower() == "trayunknow" || cargoIDMounted.ToLower().Contains("error"))
                cargoIDMounted = OrderData.Carrier_ID;

            this.TaskDonwloadToAGV.Height = GetSlotHeight();
            this.TaskDonwloadToAGV.Destination = AGVNeedToReachEQPoint.TagNumber;
            this.TaskDonwloadToAGV.Homing_Trajectory = new clsMapPoint[2]
            {
                MapPointToTaskPoint(EntryPoint,index:0),
                MapPointToTaskPoint(AGVNeedToReachEQPoint,index:1)
            };
            MoveTaskEvent = new clsMoveTaskEvent(Agv, new List<int> { EntryPoint.TagNumber, AGVNeedToReachEQPoint.TagNumber }, null, false);
        }

        public override async Task SendTaskToAGV()
        {
            ChangeWorkStationMoveStateBackwarding();
            bool _isHotRun = OrderData.TaskName.ToLower().Contains("hr_");
            if (!_isHotRun && ActionType == ACTION_TYPE.Unload && Agv.IsAGVHasCargoOrHasCargoID(out string cstID))
            {
                throw new UnloadButAGVHasCargoException();

            }
            if (!_isHotRun && ActionType == ACTION_TYPE.Load && !Agv.IsAGVHasCargoOrHasCargoID(out cstID))
            {
                throw new LoadButAGVNoCargoException();
            }
            try
            {
                EnterWorkStationDetection enterWorkStationDetection = new(AGVNeedToReachEQPoint, Agv.states.Coordination.Theta, Agv);

                clsConflicDetectResultWrapper detectResult = enterWorkStationDetection.Detect();

                while (detectResult.Result == DETECTION_RESULT.NG)
                {
                    await Task.Delay(200);
                    detectResult = enterWorkStationDetection.Detect();
                    UpdateStateDisplayMessage(detectResult.Message);
                    if (IsTaskCanceled || Agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING || Agv.CurrentRunningTask().TaskName != this.OrderData.TaskName)
                    {
                        throw new TaskCanceledException();
                    }
                }

                Agv.NavigationState.UpdateNavigationPoints(TaskDonwloadToAGV.Homing_Trajectory.Select(pt => StaMap.GetPointByTagNumber(pt.Point_ID)));
                Agv.NavigationState.LeaveWorkStationHighPriority = Agv.NavigationState.IsWaitingForLeaveWorkStation = false;

                UpdateEQActionMessageDisplay();
                Agv.OnAGVStatusDown += HandleAGVStatusDown;
                isGoInToWorkStationNow = true;
                await base.SendTaskToAGV();
                await WaitAGVRunning();

                if (Agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN || AgvStatusDownFlag)
                    throw new AGVStatusDownException();

                await WaitAGVReachWorkStationTag();

                if (Agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN || AgvStatusDownFlag)
                    throw new AGVStatusDownException();

                ChangeWorkStationMoveStateForwarding();
                ChangeWorkStationMoveStateBackwarding(1000);
                await WaitAGVNotRunningAndActionFinishReported($"{ActionType} Action:", WAIT_AGV_ACTION_FINISH_SITUATION.MOVE_ACTION_DONE, _TaskCancelTokenSource.Token);
                LogInfoAsync("LUDLD Action End.");
                if (this.ActionType == ACTION_TYPE.Unload)
                    UpdateActualCarrierIDFromAGVStateReported();
                UpdateLDULDTime();

                bool isNormalEnd = (Agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN || AgvStatusDownFlag) ? false : true;
                await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, EQPoint.TagNumber, ActionType, isNormalEnd, Agv.Name);
                if (!isNormalEnd)
                    throw new AGVStatusDownException();
            }
            catch (AGVStatusDownException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogErrorAsync(ex.Message, ex);
                throw ex;
            }
            finally
            {
                await RaiseRotateActionAfertLoadUnload();
                InvokeTaskDoneEvent();
            }

        }

        private async Task RaiseRotateActionAfertLoadUnload()
        {
            try
            {
                if (TrafficControlCenter.TrafficControlParameters.Experimental.TurnToSpecificThetaWhenLeaveWorkStation &&
                    !AgvStatusDownFlag && !isDestineTagIsSameAsSource() && isAnyOtherVehicleRunningAndOnMainPath())
                {
                    await TryRotationToAvoidAngle();
                }


                bool isDestineTagIsSameAsSource()
                {
                    if (this.Stage == VehicleMovementStage.WorkingAtDestination)
                        return false;
                    return OrderData.To_Station_Tag == OrderData.From_Station_Tag;
                }
                bool isAnyOtherVehicleRunningAndOnMainPath()
                {
                    return OtherAGV.Where(agv => agv.currentMapPoint.StationType == MapPoint.STATION_TYPE.Normal).Any();
                }
            }
            catch (Exception ex)
            {
                LogErrorAsync("[RaiseRotateActionAfertLoadUnload]" + ex.Message, ex);
            }
        }

        static SemaphoreSlim taskTableUseSemaphorse = new SemaphoreSlim(1, 1);

        protected LoadUnloadTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        protected async Task UpdateLDULDTime()
        {

            if (ActionType == ACTION_TYPE.Load || ActionType == ACTION_TYPE.LoadAndPark)
                this.OrderData.LoadTime = DateTime.Now;
            else if (ActionType == ACTION_TYPE.Unload)
                this.OrderData.UnloadTime = DateTime.Now;
            ModifyOrder(this.OrderData);

        }

        protected void UpdateActualCarrierIDFromAGVStateReported()
        {
            this.OrderData.Actual_Carrier_ID = Agv.states.CSTID[0];
            ModifyOrder(OrderData);
        }
        protected override void HandleAGVStatusDown(object? sender, EventArgs e)
        {
            WaitAGVReachWorkStationMRE.Set();
            HandleAgvStatusDownWhenLoadUnload();
            base.HandleAGVStatusDown(sender, e);
            waitReachPortCancelTokenSource?.Cancel();
        }

        protected virtual async Task HandleAgvStatusDownWhenLoadUnload()
        {

        }


        protected async Task HandleAGVSRejectLDULDActionStartReport(ALARMS alarmCode, string message)
        {
            if (TrafficControlCenter.TrafficControlParameters.Experimental.TurnToAvoidDirectionWhenLDULDActionReject)
                await TryRotationToAvoidAngleOfCurrentTag();
        }

        private async Task WaitAGVReachWorkStationTag()
        {

            WaitAGVReachWorkStationMRE.Reset();
            WaitAGVCurrentTagIsPort();
            WaitAGVReachWorkStationMRE.WaitOne();

            isGoInToWorkStationNow = false;
        }

        CancellationTokenSource waitReachPortCancelTokenSource;
        private async Task WaitAGVCurrentTagIsPort()
        {
            waitReachPortCancelTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await Task.Delay(10).ContinueWith(async t =>
            {
                while (Agv.currentMapPoint.TagNumber != AGVNeedToReachEQPoint.TagNumber)
                {
                    await Task.Delay(1000);
                    if (waitReachPortCancelTokenSource.IsCancellationRequested)
                    {
                        if (Agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN)
                            return;
                        else
                            break;
                    }
                }
                WaitAGVReachWorkStationMRE.Set();
                string currentNavPath = string.Join("->", Agv.NavigationState.NextNavigtionPoints.GetTagCollection());
                string _log = $"AGV {Agv.Name} [{ActionType}] 到達工作站- {AGVNeedToReachEQPoint.Graph.Display}({currentNavPath})";
                LogInfoAsync(_log, false);

                //確認設備站點是否有設定要 lock 進入點

                var homingTrajMapPoints = this.TaskDonwloadToAGV.Homing_Trajectory.ToMapPoints();
                bool isEntryPointLockedByWorkStationPoint = homingTrajMapPoints.Last().GetRegistPoints().Any(pt => pt.TagNumber == homingTrajMapPoints.First().TagNumber);

                ReleaseEntryPtRequest releaseEntryPointByTrafficControlCenterCheck = new ReleaseEntryPtRequest()
                {
                    Agv = Agv,
                    EntryPoint = EntryPoint,
                    Accept = false
                };
                OnReleaseEntryPointRequesting?.Invoke(this, releaseEntryPointByTrafficControlCenterCheck);

                bool isReleaseEntryPointCheck = releaseEntryPointByTrafficControlCenterCheck.Accept;

                //將行駛路徑涵蓋區域變更為 EQ-> 進入點(半車長)

                bool isEntryPointNeedLock = isEntryPointLockedByWorkStationPoint || !isReleaseEntryPointCheck;
                if (isEntryPointNeedLock)
                {
                    //將進入點的鎖定點也都註冊掉
                    RegistPointOfEntryPointNear();
                    Agv.NavigationState.UpdateNavigationPoints(homingTrajMapPoints.Reverse(), true);
                }
                else //釋放入口點[註冊]
                {
                    List<int> cannnotUnregistTags = new List<int>();

                    cannnotUnregistTags.Add(homingTrajMapPoints.Last().TagNumber);
                    //進入點的註冊點們 
                    cannnotUnregistTags.AddRange(homingTrajMapPoints.Last().GetRegistPoints().GetTagCollection().ToList());


                    logger.Trace($"不可解除註冊的 Tag=>{string.Join(",", cannnotUnregistTags)}");
                    //先取出AGV當前所有註冊點(除了目前位置)

                    var allRegistedPtList = StaMap.GetAllRegistedPointsByName(Agv.Name).ToList();
                    var toUnRegistTagList = cannnotUnregistTags.Any() ? allRegistedPtList.Where(pt => !cannnotUnregistTags.Contains(pt.TagNumber)).ToList() : allRegistedPtList;
                    await StaMap.UnRegistPoints(Agv.Name, toUnRegistTagList, false);
                    _log = $"AGV {Agv.Name} 解除註冊=> {string.Join(",", toUnRegistTagList.Select(pt => pt.Graph.Display))}";
                    LogInfoAsync(_log, true);
                    Agv.NavigationState.ResetNavigationPoints();
                }

                var registingPoints = Agv.GetRegistedPoints();

                LogInfoAsync($"{Agv.Name} current registed point: {string.Join(",", registingPoints.GetTagCollection())}", true);

                void RegistPointOfEntryPointNear()
                {
                    try
                    {

                        var toRegistPtList = EntryPoint.GetRegistPoints().ToList();
                        if (!toRegistPtList.Any())
                            return;
                        string registedTagStr = string.Join(",", toRegistPtList.GetTagCollection().ToList());
                        if (!StaMap.RegistPoint(Agv.Name, toRegistPtList, out string msg, out MapPoint failPt))
                        {
                            string _log = $"Regist {registedTagStr} for {Agv.Name} when entry port (Unlock entry point is forbidden case) but some point regist  FAIL :{failPt?.TagNumber}";
                            LogInfoAsync(_log, true);
                        }
                        else
                        {
                            string _log = $"Regist {registedTagStr} for {Agv.Name} when entry port (Unlock entry point is forbidden case)";
                            LogInfoAsync(_log, true);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogInfoAsync(ex.Message, true);

                    }
                }

            });
        }

        /// <summary>
        /// 轉向避車角度設定
        /// </summary>
        /// <returns></returns>
        /// <exception cref="NotImplementedException"></exception>
        private async Task TryRotationToAvoidAngle()
        {
            try
            {
                LogInfoAsync($"Try make {Agv.Name}  turn to avoid angle.");
                clsMapPoint[] trajectory = this.TaskDonwloadToAGV.ExecutingTrajecory.Take(1).Select(pt => pt).ToArray();
                double avoidTheta = GetTurnToAngleAfterLeaveWorkStation();

                if (Tools.CalculateTheateDiff(avoidTheta, Agv.states.Coordination.Theta) < 10)
                    return;

                trajectory.First().Theta = avoidTheta;
                clsTaskDownloadData taskObj = new clsTaskDownloadData
                {
                    Action_Type = ACTION_TYPE.None,
                    Destination = Agv.currentMapPoint.TagNumber,
                    Task_Name = this.TaskName,
                    Trajectory = trajectory
                };

                if (IsConflicWhenAGVRotating(out List<string> conflicVehicleNames))
                {
                    string vehicleNames = string.Join(",", conflicVehicleNames);
                    LogInfoAsync($"預估 [{Agv.Name}] 轉向避車角度與 {vehicleNames} 衝突，禁止旋轉。", true);
                    return;
                }
                MapPoint ptOfRotate = StaMap.GetPointByTagNumber(trajectory.Last().Point_ID);
                ptOfRotate.Direction = avoidTheta;
                Agv.NavigationState.UpdateNavigationPoints(new List<MapPoint> { ptOfRotate });
                string taskDownloadInfoStr = "Trajectory= " + string.Join("->", taskObj.Trajectory.Select(pt => pt.Point_ID)) + $",Theta={taskObj.Trajectory.Last().Theta}";
                LogInfoAsync($"{Agv.Name} 即將旋轉至避車角度:{avoidTheta} !", true);
                (TaskDownloadRequestResponse response, clsMapPoint[] trajectoryReturn) = await Agv.TaskExecuter.TaskDownload(this, taskObj, IsRotateToAvoidAngleTask: true);
                if (response.ReturnCode == TASK_DOWNLOAD_RETURN_CODES.OK)
                    LogInfoAsync($"{Agv.Name} turn to avoid angle task download success.");
                else
                {
                    LogInfoAsync($"{Agv.Name} turn to avoid angle task download  failed.");
                    return;
                }
                await WaitAGVRunning();
                await WaitAGVNotRunningAndActionFinishReported("Rotation to avoid angle", WAIT_AGV_ACTION_FINISH_SITUATION.MOVE_ACTION_DONE, _TaskCancelTokenSource.Token);
            }
            catch (Exception ex)
            {
                LogErrorAsync(ex.Message, ex);
            }
            finally
            {
                Agv.TaskExecuter.OnActionFinishReported -= TaskExecuter_OnActionFinishReported;
                Agv.NavigationState.ResetNavigationPoints();
            }


        }
        private async Task TryRotationToAvoidAngleOfCurrentTag()
        {
            try
            {

                if (Agv.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.IDLE)
                    return;

                bool isAnyAGVBlockedByThisAGV = VMSManager.AllAGV.FilterOutAGVFromCollection(this.Agv)
                                                 .Any(agv => agv.NavigationState.IsWaitingConflicSolve && agv.NavigationState.currentConflicToAGV.Name == this.Agv.Name);

                if (ActionType == ACTION_TYPE.Unload && !isAnyAGVBlockedByThisAGV) //如果是放貨，一律要轉向避車角度，因為車上有貨不會再自動產生充電任務
                {
                    LogInfoAsync($"當前沒有任何AGV因與 {Agv.Name}路徑衝突/干涉而正在等待交管，不用轉向避車角度");
                    return;
                }

                LogInfoAsync($"Try make {Agv.Name} Turn to avoid angle when AGVS Reject action start.");
                int currentTag = Agv.currentMapPoint.TagNumber;
                double avoidTheta = GetTurnToAngleAfterLeaveWorkStation();

                if (Tools.CalculateTheateDiff(avoidTheta, Agv.states.Coordination.Theta) < 10)
                    return;

                clsMapPoint[] traj = PathFinder.GetTrajectory(new List<MapPoint>() { Agv.currentMapPoint });
                traj.First().Theta = avoidTheta;
                clsTaskDownloadData taskObj = new clsTaskDownloadData
                {
                    Action_Type = ACTION_TYPE.None,
                    Destination = Agv.currentMapPoint.TagNumber,
                    Task_Name = this.TaskName,
                    Trajectory = traj
                };

                if (IsConflicWhenAGVRotating(out List<string> conflicVehicleNames))
                {
                    string vehicleNames = string.Join(",", conflicVehicleNames);
                    LogInfoAsync($"預估 [{Agv.Name}] 轉向避車角度與 {vehicleNames} 衝突，禁止旋轉。", true);
                    return;
                }

                MapPoint ptOfRotate = StaMap.GetPointByTagNumber(traj.Last().Point_ID);
                ptOfRotate.Direction = avoidTheta;
                Agv.NavigationState.UpdateNavigationPoints(new List<MapPoint> { ptOfRotate });
                WaitAGVReachWorkStationMRE.Reset();
                Agv.TaskExecuter.OnActionFinishReported += TaskExecuter_OnActionFinishReported;
                string taskDownloadInfoStr = "Trajectory= " + string.Join("->", taskObj.Trajectory.Select(pt => pt.Point_ID)) + $",Theta={taskObj.Trajectory.Last().Theta}";
                LogInfoAsync($"Task download info of {Agv.Name} for turn to avoid angle-> {taskDownloadInfoStr}");
                (TaskDownloadRequestResponse response, clsMapPoint[] trajectoryReturn) = await Agv.TaskExecuter.TaskDownload(this, taskObj, IsRotateToAvoidAngleTask: true);
                if (response.ReturnCode == TASK_DOWNLOAD_RETURN_CODES.OK)
                    LogInfoAsync($"{Agv.Name} turn to avoid angle task download success.");
                else
                {
                    LogInfoAsync($"{Agv.Name} turn to avoid angle task download  failed.");
                    return;
                }
                WaitAGVReachWorkStationMRE.WaitOne();
            }
            catch (Exception ex)
            {
                LogErrorAsync(ex.Message, ex);
            }
            finally
            {
                Agv.TaskExecuter.OnActionFinishReported -= TaskExecuter_OnActionFinishReported;
                Agv.NavigationState.ResetNavigationPoints();
            }
        }

        /// <summary>
        /// 取得離開工作站後的轉向角度
        /// </summary>
        /// <returns></returns>
        private double GetTurnToAngleAfterLeaveWorkStation()
        {
            //TODO : 這裡要改成評估下一個目的地，計算路徑取得航向角度
            MapPoint currentMapPoint = this.EntryPoint;
            MapPoint nextWorkStationMapPoint = null;

            if (Stage == VehicleMovementStage.WorkingAtSource)
                nextWorkStationMapPoint = StaMap.GetPointByTagNumber(OrderData.To_Station_Tag);
            else if (Stage == VehicleMovementStage.WorkingAtDestination)
            {
                if (TryGetFirstWorkStationOfNextOrder(out MapPoint nextOrderFirstWorkStationMapPoint))
                    nextWorkStationMapPoint = nextOrderFirstWorkStationMapPoint;
            }

            if (nextWorkStationMapPoint != null && _TryGetThetaToTurn(nextWorkStationMapPoint, out double thetaCalculated))
                return thetaCalculated;
            else
                return _defaultTheta();

            bool _TryGetThetaToTurn(MapPoint destineWorkStation, out double _theta)
            {
                _theta = 0;

                PathFinder _pf = new PathFinder();
                PathFinder.PathFinderOption option = new PathFinder.PathFinderOption
                {
                    Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                    Strategy = PathFinder.PathFinderOption.STRATEGY.SHORST_DISTANCE,
                    OnlyNormalPoint = false
                };

                List<List<MapPoint>> pathesFound = _pf.FindPathes(PathFinder.defaultMap, currentMapPoint, destineWorkStation, option)
                                                      .Where(wrap => wrap.stations.Any())
                                                      .Select(wrap => wrap.stations)
                                                      .Where(path => _isTrunToForwardAngleLessThanThres(path)) //過濾 AGV當前角度旋轉至路徑第一航向角度所需旋轉角度值須小於93度
                                                      .ToList();

                if (!pathesFound.Any())
                    return false;
                var pathPredict = pathesFound.First();
                _theta = Tools.CalculationForwardAngle(pathPredict[0], pathPredict[1]);
                return true;
            }
            bool _isTrunToForwardAngleLessThanThres(List<MapPoint> path)
            {
                double pathFirstForwardAngle = Tools.CalculationForwardAngle(path[0], path[1]);
                double agvCurrnetAngle = this.Agv.states.Coordination.Theta;
                double angleDiff = Tools.CalculateTheateDiff(agvCurrnetAngle, pathFirstForwardAngle);
                return angleDiff < 93;
            }
            double _defaultTheta()
            {
                clsMapPoint[] trajectory = this.TaskDonwloadToAGV.ExecutingTrajecory.Take(1).Select(pt => pt).ToArray();
                int currentTag = trajectory.First().Point_ID;
                return StaMap.GetPointByTagNumber(currentTag).Direction_Avoid;
            }
            ;
        }

        private bool IsConflicWhenAGVRotating(out List<string> conficVehiclesNames)
        {
            conficVehiclesNames = new List<string>();
            IAGV thisVehicle = Agv;
            var currentCircleRegion = Agv.currentMapPoint.GetCircleArea(ref thisVehicle);
            var bodyOverlapingVehicles = OtherAGV.Where(_agv => _agv.AGVRealTimeGeometery.IsIntersectionTo(currentCircleRegion)).ToList();
            conficVehiclesNames.AddRange(bodyOverlapingVehicles.Select(v => v.Name));
            var pathConflicToVehicles = OtherAGV.Where(_agv => _agv.NavigationState.NextPathOccupyRegions.Any(reg => reg.IsIntersectionTo(currentCircleRegion))).ToList();
            conficVehiclesNames.AddRange(pathConflicToVehicles.Select(v => v.Name));
            return conficVehiclesNames.Any();
        }

        private bool TryGetFirstWorkStationOfNextOrder(out MapPoint nextOrderFirstWorkStationMapPoint)
        {
            nextOrderFirstWorkStationMapPoint = null;
            //TODO 
            if (!this.Agv.TryGetNextOrder(this.OrderData.TaskName, out clsTaskDto nextOrder))
                return false;
            int nextOrderFirstWorkStationTag = nextOrder.Action == ACTION_TYPE.Carry ? nextOrder.From_Station_Tag : nextOrder.To_Station_Tag;
            nextOrderFirstWorkStationMapPoint = StaMap.GetPointByTagNumber(nextOrderFirstWorkStationTag);
            return nextOrderFirstWorkStationMapPoint != null;
        }

        void TaskExecuter_OnActionFinishReported(object? sender, FeedbackData e)
        {
            Agv.TaskExecuter.OnActionFinishReported -= TaskExecuter_OnActionFinishReported;
            WaitAGVReachWorkStationMRE.Set();
        }


        public override bool IsThisTaskDone(FeedbackData feedbackData)
        {
            if (!base.IsThisTaskDone(feedbackData))
                return false;
            return feedbackData.PointIndex == 0;
        }

        internal async Task UpdateEQActionMessageDisplay()
        {
            ACTION_TYPE orderAction = OrderData.Action;
            string actionString = "";
            string sourceDestineString = "";
            if (orderAction == ACTION_TYPE.Carry)
            {
                MapPoint fromPt = StaMap.GetPointByTagNumber(OrderData.From_Station_Tag);
                MapPoint toPt = StaMap.GetPointByTagNumber(OrderData.To_Station_Tag);
                sourceDestineString = ActionType == ACTION_TYPE.Load ? $"(來源 {(OrderData.IsFromAGV ? Agv.Name : fromPt.Graph.Display)})" : $"(終點 {toPt.Graph.Display})";
            }
            actionString = this.ActionType == ACTION_TYPE.Load ? "放貨" : "取貨";
            await Task.Delay(1000);

            bool _isOrderCanceling = orderHandler.TaskCancelledFlag;

            UpdateMoveStateMessage($"{AGVNeedToReachEQPoint.Graph.Display} [{actionString}] 中...\r\n{sourceDestineString}{(_isOrderCanceling ? "\r\nOrder Canceled..." : "")}");

        }
        public override void UpdateMoveStateMessage(string msg)
        {
            string _subMsg = Debugger.IsAttached ? $"\r\n(isWaitingForLeaveWorkStation:{Agv.IsWaitingLeaveWorkstationNow()},b:{Agv.NavigationState.WorkStationMoveState.ToString()})\"" : "";
            TrafficWaitingState.SetDisplayMessage($"{msg}{_subMsg}");
        }
        protected abstract int GetSlotHeight();
        internal override void HandleAGVNavigatingFeedback(FeedbackData feedbackData)
        {
            base.HandleAGVNavigatingFeedback(feedbackData);

            if (feedbackData.LastVisitedNode == DestineTag)
            {
                MoveTaskEvent.AGVRequestState.OptimizedToDestineTrajectoryTagList.Reverse();
            }
        }
        protected virtual int GetDestineWorkStationTagByOrderInfo(clsTaskDto orderInfo)
        {
            if (orderInfo.Action == ACTION_TYPE.Load || orderInfo.Action == ACTION_TYPE.Unload)
            {
                return orderInfo.To_Station_Tag;
            }
            else
            {
                if (this.ActionType == ACTION_TYPE.Unload)
                    return orderInfo.From_Station_Tag;
                else
                    return orderInfo.To_Station_Tag;
            }
        }


        protected bool IsCargoOnAGV()
        {
            return Agv.states.Cargo_Status != 0;
        }


        protected async Task ReportUnloadCargoFromPortDone()
        {
            try
            {

                if (!IsCargoOnAGV())
                    return;
                (int tag, int slot) = GetTagSlotUsedToUnloadFromPortDoneReport();
                await AGVSSerivces.CargoUnloadFromPortDoneReport(OrderData.TaskName, Agv.Name, tag, slot);
            }
            catch (Exception ex)
            {
                LogErrorAsync("[ReportUnloadCargoFromPortDone]" + ex.Message, ex);
            }
        }


        protected async Task ReportLoadCargoToPortDone()
        {
            try
            {
                if (IsCargoOnAGV())
                    return;

                if (isLoadCargoToPortFinishReported)
                    return;

                (int tag, int slot) = GetTagSlotUsedToLoadToPortDoneReport();
                await AGVSSerivces.CargoLoadToPortDoneReport(OrderData.TaskName, Agv.Name, tag, slot, cargoIDMounted);
                isLoadCargoToPortFinishReported = true;
            }
            catch (Exception ex)
            {
                LogErrorAsync("[ReportLoadCargoToPortDone]" + ex.Message, ex);
            }
        }
        protected virtual (int tag, int slot) GetTagSlotUsedToUnloadFromPortDoneReport()
        {
            int tag = OrderData.From_Station_Tag;
            int slot = OrderData.GetFromSlotInt();
            return (tag, slot);
        }
        protected virtual (int tag, int slot) GetTagSlotUsedToLoadToPortDoneReport()
        {
            int tag = OrderData.To_Station_Tag;
            int slot = OrderData.GetToSlotInt();
            return (tag, slot);
        }
        protected virtual async Task McsArriveAndTransferingEventReport()
        {

        }
    }
}
