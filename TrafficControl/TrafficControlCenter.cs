using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.AGVDispatch.Model;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.DATABASE.Helpers;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Notify;
using Newtonsoft.Json;
using NLog;
using System.Collections.Concurrent;
using System.Data;
using System.Threading.Tasks;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch;
using VMSystem.AGV.TaskDispatch.OrderHandler;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Dispatch;
using VMSystem.Dispatch.Regions;
using VMSystem.Extensions;
using VMSystem.TrafficControl.ConflicDetection;
using VMSystem.TrafficControl.Solvers;
using VMSystem.VMS;
using static AGVSystemCommonNet6.clsEnums;
using static AGVSystemCommonNet6.MAP.MapPoint;
using static AGVSystemCommonNet6.MAP.PathFinder;
using static VMSystem.AGV.TaskDispatch.Tasks.clsLeaveFromWorkStationConfirmEventArg;

namespace VMSystem.TrafficControl
{
    public partial class TrafficControlCenter
    {
        public static List<clsWaitingInfo> AGVWaitingQueue = new List<clsWaitingInfo>();
        internal static clsTrafficControlParameters TrafficControlParameters { get; set; } = new clsTrafficControlParameters();
        private static FileSystemWatcher TrafficControlParametersChangedWatcher;

        static Logger logger = LogManager.GetCurrentClassLogger();

        internal static void Initialize()
        {
            LoadTrafficControlParameters();
            SystemModes.OnRunModeON += HandleRunModeOn;
            TaskBase.BeforeMoveToNextGoalTaskDispatch += ProcessTaskRequest;
            TaskBase.OnPathConflicForSoloveRequest += HandleOnPathConflicForSoloveRequest;
            TaskBase.OnWaitVehicleActionFinishReportedTimeout += HandleWaitVehicleActionFinishReportedTimeout;
            MoveTaskDynamicPathPlanV3.OnRequestVehicleLeaveWorkStationRequest += HandleOnRequestVehicleLeaveWorkStationRequest;
            LoadUnloadTask.OnReleaseEntryPointRequesting += LoadUnloadTask_OnReleaseEntryPointRequesting;
            LoadAtDestineTask.OnAGVDownBeforeEnteryToWorkstation += LoadAtDestineTask_OnAGVDownBeforeEnteryToWorkstation;
            //TaskBase.BeforeMoveToNextGoalTaskDispatch += HandleAgvGoToNextGoalTaskSend;
            logger.Debug("TrafficControlCenter Initialized");
        }

        private static void HandleWaitVehicleActionFinishReportedTimeout(object? sender, TaskBase.WaitActionFinishTimeoutEventargs e)
        {
            AlarmManagerCenter.AddAlarmAsync(ALARMS.WaitVehicleActionFinishReportedTimeout, ALARM_SOURCE.AGVS, level: ALARM_LEVEL.WARNING, Equipment_Name: e.vehicle.Name, taskName: e.runningTask.TaskName);
        }

        private static void LoadAtDestineTask_OnAGVDownBeforeEnteryToWorkstation(object? sender, (IAGV agv, List<int> alarmCodes) e)
        {
            Task.Factory.StartNew(async () =>
            {
                if (SystemModes.RunMode != AGVSystemCommonNet6.AGVDispatch.RunMode.RUN_MODE.RUN)
                    return;
                //Create a spin to avoid angle order.
                bool isAgvNeedToTurn = Tools.CalculateTheateDiff(e.agv.currentMapPoint.Direction_Avoid, e.agv.states.Coordination.Theta) > 45;

                if (!isAgvNeedToTurn)
                    return;

                clsTaskDto turnToAvoidAngleOrder = new clsTaskDto()
                {
                    RecieveTime = DateTime.Now,
                    Action = ACTION_TYPE.None,
                    TaskName = $"Avoid_{e.agv.Name}_{DateTime.Now.ToString("yyMMddHHmmssfff")}",
                    DesignatedAGVName = e.agv.Name,
                    To_Station = e.agv.currentMapPoint.TagNumber.ToString(),
                    SpeficFinalTheta = e.agv.currentMapPoint.Direction_Avoid,
                    IsTrafficControlTask = true,
                    Priority = 9999
                };
                await AGVSSerivces.DATABASE.AddTaskDto(turnToAvoidAngleOrder);
            });
        }

        private static void LoadTrafficControlParameters()
        {
            string _fullFileName = Path.Combine(AGVSConfigulator.ConfigsFilesFolder, "TrafficControlParams.json");
            if (File.Exists(_fullFileName))
            {
                TrafficControlParameters = JsonConvert.DeserializeObject<clsTrafficControlParameters>(File.ReadAllText(_fullFileName));
            }

            File.WriteAllText(_fullFileName, JsonConvert.SerializeObject(TrafficControlParameters, Formatting.Indented));
            TrafficControlParametersChangedWatcher = new FileSystemWatcher(AGVSConfigulator.ConfigsFilesFolder, "TrafficControlParams.json");
            TrafficControlParametersChangedWatcher.Changed += TrafficControlParametersChangedWatcher_Changed;
            TrafficControlParametersChangedWatcher.EnableRaisingEvents = true;
            logger.Debug("TrafficControlCenter Load TrafficControl Parameters done");
        }

        private static void TrafficControlParametersChangedWatcher_Changed(object sender, FileSystemEventArgs e)
        {
            logger.Debug($"TrafficControlParametersChangedWatcher_Changed event triggered.({e.ChangeType})");
            try
            {
                TrafficControlParametersChangedWatcher.EnableRaisingEvents = false;
                string tempFile = Path.Combine(Path.GetTempPath(), $"{DateTime.Now.Ticks}_{Path.GetFileName(e.FullPath)}");

                // 添加重試機制
                const int maxRetries = 3;
                const int delayMs = 100;

                for (int i = 0; i < maxRetries; i++)
                {
                    try
                    {
                        File.Copy(e.FullPath, tempFile, true);
                        break; // 如果複製成功，跳出循環
                    }
                    catch (IOException ioEx)
                    {
                        if (i == maxRetries - 1) // 最後一次嘗試
                        {
                            logger.Error(ioEx, $"無法複製檔案 {e.FullPath}，已重試 {maxRetries} 次");
                            throw;
                        }
                        logger.Warn($"複製檔案時發生 IO 錯誤，正在重試 ({i + 1}/{maxRetries})");
                        Thread.Sleep(delayMs); // 等待一段時間後重試
                    }
                }
                var _newTrafficControlParameters = JsonConvert.DeserializeObject<clsTrafficControlParameters>(File.ReadAllText(tempFile));
                if (_newTrafficControlParameters != null)
                {
                    TrafficControlParameters = _newTrafficControlParameters;
                    logger.Debug($"Update TrafficControlParameters DTO :\r\n {TrafficControlParameters.ToJson()}");
                }
                // Ensure temp file is deleted even if deserialization fails
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                    logger.Debug($"Delete temp file :{tempFile}");

                }

            }
            catch (Exception ex)
            {
                logger.Error(ex, $"處理{e.FullPath}檔案修改變化的過程中發生例外:{ex.Message}");
            }
            finally
            {
                TrafficControlParametersChangedWatcher.EnableRaisingEvents = true;
            }
        }

        public static AGVSDbContext AGVDbContext { get; internal set; }

        private static async void HandleRunModeOn()
        {
            var needGoToChargeAgvList = VMSManager.AllAGV.Where(agv => agv.currentMapPoint != null)
                                                         .Where(agv => !agv.currentMapPoint.IsCharge &&
                                                                        agv.main_state == MAIN_STATUS.IDLE &&
                                                                        agv.states.Cargo_Status == 0 &&
                                                                        agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.NO_ORDER)
                                                                        .ToList();
            foreach (var agv in needGoToChargeAgvList)
            {
                if (agv.states.Cargo_Status != 0)
                {
                    await AlarmManagerCenter.AddAlarmAsync(ALARMS.Cannot_Auto_Parking_When_AGV_Has_Cargo, level: ALARM_LEVEL.WARNING, Equipment_Name: agv.Name, location: agv.currentMapPoint.Name);
                    return;
                }
                agv.taskDispatchModule.OrderExecuteState = clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTABLE;
                //using (TaskDatabaseHelper TaskDBHelper = new TaskDatabaseHelper())
                //{
                //    TaskDBHelper.Add(new clsTaskDto
                //    {
                //        Action = ACTION_TYPE.Charge,
                //        TaskName = $"Charge_{DateTime.Now.ToString("yyyyMMdd_HHmmssfff")}",
                //        DispatcherName = "VMS",
                //        DesignatedAGVName = agv.Name,
                //        RecieveTime = DateTime.Now,
                //    });
                //}
                await Task.Delay(1000);
            }
        }

        private static void StaMap_OnTagUnregisted(object? sender, int unregisted_tag)
        {
        }
        private static DateTime _lastForbiddenNotifyMsgSendTime = DateTime.MinValue;

        public static async Task<(bool accept, string message)> AGVLeaveWorkStationRequest(string AGVName, int eQTag)
        {
            logger.Trace($"Get {AGVName} Leave from work station(Tag-{eQTag}) request");
            IAGV agv = VMSManager.GetAGVByName(AGVName);
            ACTION_TYPE currentAction = agv.CurrentRunningTask().ActionType;
            clsMapPoint[] agvCurrentHomingTraj = agv.CurrentRunningTask().TaskDonwloadToAGV.Homing_Trajectory;
            bool _isDischargeOrUnParkActionOfAGV = currentAction == ACTION_TYPE.Discharge || currentAction == ACTION_TYPE.Unpark;

            int entryTag = _isDischargeOrUnParkActionOfAGV ? agvCurrentHomingTraj.Last().Point_ID :
                                                             agvCurrentHomingTraj.First().Point_ID;
            var EntryPointOfEQ = StaMap.GetPointByTagNumber(entryTag);

            clsLeaveFromWorkStationConfirmEventArg response = await TrafficControlCenter.HandleAgvLeaveFromWorkstationRequest(new clsLeaveFromWorkStationConfirmEventArg()
            {
                Agv = agv,
                GoalTag = EntryPointOfEQ.TagNumber,
            });

            var trafficState = agv.taskDispatchModule.OrderHandler.RunningTask.TrafficWaitingState;
            trafficState.SetStatusWaitingConflictPointRelease(new List<int> { EntryPointOfEQ.TagNumber }, "退出設備確認中...");
            bool allowLeve = response.ActionConfirm == LEAVE_WORKSTATION_ACTION.OK;
            string message = response.Message;
            if (!allowLeve)
            {
                logger.Trace($"{AGVName} Leave from work station(Tag-{eQTag}) request NOT ALLOWED.... Reason:{response.Message}");
                agv.CurrentRunningTask().UpdateMoveStateMessage($"退出設備-等待主幹道可通行..\r\n({response.Message})");
                //trafficState.SetStatusWaitingConflictPointRelease(new List<int> { EntryPointOfEQ.TagNumber }, $"退出設備-等待主幹道可通行..\r\n({response.Message})");
            }
            else
            {
                logger.Trace($"{AGVName} Leave from work station(Tag-{eQTag}) request ALLOWED!");
                agv.CurrentRunningTask().UpdateMoveStateMessage($"退出允許!");
                //trafficState.SetStatusWaitingConflictPointRelease(new List<int> { EntryPointOfEQ.TagNumber }, "退出允許!");
                await Task.Delay(200);
                trafficState.SetStatusNoWaiting();

            }
            return (allowLeve, message);
        }


        private static Dictionary<int, CancellationTokenSource> _EntryPointToLeaveToCTSMap = new Dictionary<int, CancellationTokenSource>();

        internal static async Task<clsLeaveFromWorkStationConfirmEventArg> HandleAgvLeaveFromWorkstationRequest(clsLeaveFromWorkStationConfirmEventArg args)
        {
            await Task.Delay(300);
            IAGV _RaiseReqAGV = args.Agv;
            bool _waitTrafficHandleSignalTimeout = true;
            try
            {
                _waitTrafficHandleSignalTimeout = !await DispatchCenter.pathDispatchLock.WaitAsync(TimeSpan.FromSeconds(8));
                if (_waitTrafficHandleSignalTimeout)
                {
                    throw new TimeoutException($"wait _leaveWorkStaitonReqSemaphore release timeout");
                }
                var otherAGVList = VMSManager.AllAGV.FilterOutAGVFromCollection(_RaiseReqAGV);
                MapPoint goalPoint = StaMap.GetPointByTagNumber(args.GoalTag);

                if (!_EntryPointToLeaveToCTSMap.TryGetValue(args.GoalTag, out CancellationTokenSource cts))
                {
                    cts = new CancellationTokenSource();
                    _EntryPointToLeaveToCTSMap.Add(args.GoalTag, cts);
                }
                else
                {
                    cts.Dispose();
                    cts = new CancellationTokenSource();
                }

                bool isLeaveFromChargeStation = _RaiseReqAGV.currentMapPoint.IsCharge;
                string _waitMessage = "";
                clsConflicDetectResultWrapper _result = new(DETECTION_RESULT.NG, "");
                if (isLeaveFromChargeStation)
                {
                    LeaveChargeStationConflicDetection _LeaveChargeDetector = new LeaveChargeStationConflicDetection(goalPoint, _RaiseReqAGV.states.Coordination.Theta, _RaiseReqAGV);
                    _result = _LeaveChargeDetector.Detect();
                    _waitMessage += _result.Message;
                }
                else
                {
                    LeaveWorkstationConflicDetection _LeaveMainEQDetector = new LeaveWorkstationConflicDetection(goalPoint, _RaiseReqAGV.states.Coordination.Theta, _RaiseReqAGV);
                    _result = _LeaveMainEQDetector.Detect();
                }

                EnterWorkStationDetection enterWorkStationDetection = new(goalPoint, _RaiseReqAGV.states.Coordination.Theta, _RaiseReqAGV);
                clsConflicDetectResultWrapper workstationLeaveAddictionCheckResult = enterWorkStationDetection.Detect();
                _waitMessage += workstationLeaveAddictionCheckResult.Result == DETECTION_RESULT.OK ? "" : "\r\n" + workstationLeaveAddictionCheckResult.Message;

                LeaveParkStationConflicDetection _LeaveParkDetector = new LeaveParkStationConflicDetection(goalPoint, _RaiseReqAGV.states.Coordination.Theta, _RaiseReqAGV);
                clsConflicDetectResultWrapper _parkResult = _LeaveParkDetector.Detect();
                _waitMessage += _parkResult.Result == DETECTION_RESULT.OK ? "" : "\r\n" + _parkResult.Message;

                List<IAGV> conflicVehicleCollection = new List<IAGV>();
                conflicVehicleCollection.AddRange(_result.ConflicToAGVList);
                conflicVehicleCollection.AddRange(workstationLeaveAddictionCheckResult.ConflicToAGVList);
                conflicVehicleCollection.AddRange(_parkResult.ConflicToAGVList);

                conflicVehicleCollection = conflicVehicleCollection.DistinctBy(v => v.Name)
                                                                   .OrderByDescending(v =>
                                                                   {
                                                                       return v.currentMapPoint.StationType == STATION_TYPE.Normal ? 1000 : 1;
                                                                   }).ToList();

                var entryPointOfWorkStation = StaMap.GetPointByTagNumber(args.GoalTag);
                bool _isAllowLeaveByDeadLockDetection = _RaiseReqAGV.NavigationState.LeaveWorkStationHighPriority;
                bool _isNeedWait = _isAllowLeaveByDeadLockDetection ?
                    (conflicVehicleCollection.Any() && conflicVehicleCollection.Count() > 1) ://強制讓在WIP內互相等待的其中一台退出時，若這一台車衝突檢測的車輛數不止一台，也不允許退出
                    (_result.Result == DETECTION_RESULT.NG || workstationLeaveAddictionCheckResult.Result == DETECTION_RESULT.NG) || _parkResult.Result == DETECTION_RESULT.NG;

                CONFLIC_STATUS_CODE conflicStatus = _result.ConflicStatusCode;

                if (_isNeedWait)
                {
                    _RaiseReqAGV.NavigationState.currentConflicToAGV = conflicVehicleCollection.FirstOrDefault();
                    _RaiseReqAGV.NavigationState.IsWaitingForLeaveWorkStation = true;
                    if ((DateTime.Now - _lastForbiddenNotifyMsgSendTime).TotalSeconds > 1)
                    {
                        NotifyServiceHelper.WARNING($"AGV {_RaiseReqAGV.Name} 請求退出至 Tag-{args.GoalTag}尚不允許:{_waitMessage}");
                        LogLeaveWorkStationNotAllowedInformation(_RaiseReqAGV, _result);
                        _lastForbiddenNotifyMsgSendTime = DateTime.Now;
                    }
                    args.WaitSignal.Reset();
                    args.ActionConfirm = clsLeaveFromWorkStationConfirmEventArg.LEAVE_WORKSTATION_ACTION.WAIT;
                    args.Message = _waitMessage;
                    //await UnLockRegistProcessWhenLeaveWorkStationReject(_RaiseReqAGV);
                }
                else
                {
                    await Task.Delay(200);
                    if (!StaMap.RegistPoint(_RaiseReqAGV.Name, new MapPoint[] { entryPointOfWorkStation }, out string _erMsg, out MapPoint registFailPt))
                    {
                        //await UnLockRegistProcessWhenLeaveWorkStationReject(_RaiseReqAGV);
                        NotifyServiceHelper.WARNING($"AGV {_RaiseReqAGV.Name} 請求退出至 Tag-{args.GoalTag}尚不允許!:{_erMsg}");
                        _isNeedWait = true;

                        if (registFailPt != null && StaMap.RegistDictionary.TryGetValue(registFailPt.TagNumber, out clsPointRegistInfo? registInfo) && registInfo != null)
                            _RaiseReqAGV.NavigationState.currentConflicToAGV = otherAGVList.FirstOrDefault(v => v.Name == registInfo.RegisterAGVName);
                        _RaiseReqAGV.NavigationState.currentConflicToAGV = _result.ConflicToAGVList.FirstOrDefault();
                        _RaiseReqAGV.NavigationState.IsWaitingForLeaveWorkStation = true;
                        args.ActionConfirm = clsLeaveFromWorkStationConfirmEventArg.LEAVE_WORKSTATION_ACTION.WAIT;
                        args.Message = _erMsg;
                    }
                    else
                    {

                        _RaiseReqAGV.NavigationState.IsWaitingForLeaveWorkStation = false;
                        var radius = _RaiseReqAGV.AGVRotaionGeometry.RotationRadius;
                        var forbidPoints = StaMap.Map.Points.Values.Where(pt => pt.CalculateDistance(entryPointOfWorkStation) <= radius);
                        List<MapPoint> _navingPointsForbid = new List<MapPoint>();
                        _navingPointsForbid.Add(_RaiseReqAGV.currentMapPoint);
                        _navingPointsForbid.Add(entryPointOfWorkStation);

                        _RaiseReqAGV.NavigationState.UpdateNavigationPoints(_navingPointsForbid);
                        (_RaiseReqAGV.CurrentRunningTask() as LoadUnloadTask)?.UpdateEQActionMessageDisplay();
                        args.ActionConfirm = clsLeaveFromWorkStationConfirmEventArg.LEAVE_WORKSTATION_ACTION.OK;
                        //watch agv reach entry point 

                        _ = Task.Run(async () =>
                        {
                            while (_RaiseReqAGV.currentMapPoint.TagNumber != args.GoalTag)
                            {
                                await Task.Delay(100);
                            }
                            NotifyServiceHelper.SUCCESS($"AGV {_RaiseReqAGV.Name} 已退出至 Tag {args.GoalTag} !");
                            cts.Cancel();
                        });
                    }

                }

                bool _isAcceptAction = args.ActionConfirm == clsLeaveFromWorkStationConfirmEventArg.LEAVE_WORKSTATION_ACTION.OK;

                if (!_isAcceptAction)
                {
                    _RaiseReqAGV.NavigationState.ResetNavigationPoints();
                }
                return args;
            }
            catch (TimeoutException ex)
            {
                args.ActionConfirm = clsLeaveFromWorkStationConfirmEventArg.LEAVE_WORKSTATION_ACTION.WAIT;
                args.Message = $"系統流程等待超時!({ex.Message})";
                return args;

            }
            catch (TaskCanceledException)
            {
                args.ActionConfirm = clsLeaveFromWorkStationConfirmEventArg.LEAVE_WORKSTATION_ACTION.CANCEL;
                return args;
            }
            finally
            {
                if (!_waitTrafficHandleSignalTimeout)
                {
                    try
                    {
                        DispatchCenter.pathDispatchLock.Release();
                    }
                    catch (Exception)
                    {

                    }
                }
            }

            #region region method

            bool IsCycleStopAllow(IAGV vehicle, MapPoint _entryPointOfWorkStation)
            {
                //判斷未經過進入點
                var pathRemain = vehicle.NavigationState.NextNavigtionPoints.DistinctBy(pt => pt.TagNumber).ToList();

                bool isAlreadyPassEntryPt = pathRemain.Skip(1).All(pt => pt.TagNumber != _entryPointOfWorkStation.TagNumber);

                //if (isAlreadyPassEntryPt)
                //    return false;

                bool IsDistanceFarwayEntryPoint = _entryPointOfWorkStation.CalculateDistance(vehicle.states.Coordination) >= 5.0;
                int indexOfPtOfCurrent = pathRemain.FindIndex(pt => pt.TagNumber == vehicle.currentMapPoint.TagNumber); //當前點的index 0.1.2.3
                int indexofCycleStopPoint = indexOfPtOfCurrent + 1;
                if (indexofCycleStopPoint == pathRemain.Count)
                    return false;
                var cycleStopPoint = pathRemain[indexofCycleStopPoint];
                double distanceToEntryPointOfCycleStopPt = cycleStopPoint.CalculateDistance(_entryPointOfWorkStation);
                return IsDistanceFarwayEntryPoint && distanceToEntryPointOfCycleStopPt > 2.0;
            }
            #endregion
        }

        private static void LogLeaveWorkStationNotAllowedInformation(IAGV raiseReqAGV, clsConflicDetectResultWrapper result)
        {

            string conflicAgvsInfoString = string.Join(";", result.ConflicToAGVList.Select(conflicAgv =>
             {

                 string conflicAGVInfo = "";
                 bool isRunningOrder = conflicAgv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;
                 string currentLocation = conflicAgv.currentMapPoint.ToString();
                 string mainStatus = conflicAgv.main_state.ToString();
                 string onlineStatus = conflicAgv.online_state.ToString();
                 string currentNavigationMesg = conflicAgv.CurrentRunningTask().TrafficWaitingState.Descrption;
                 conflicAGVInfo = $"[{conflicAgv.Name}] 當前位置:{currentLocation},主狀態:{mainStatus},上線狀態:{onlineStatus}, 當前導航訊息:{(!isRunningOrder ? "(未在執行任務)" : currentNavigationMesg)}]";

                 return conflicAGVInfo;
             }));

            //throw new NotImplementedException();
            logger.Info($"{raiseReqAGV.Name}請求退出工作站({raiseReqAGV.currentMapPoint.ToString()}尚不允許,{result.Message},衝突車輛狀態=>{conflicAgvsInfoString}");
        }

        private static async Task UnLockRegistProcessWhenLeaveWorkStationReject(IAGV raiseReqAGV)
        {
            bool entryPtUnregist = TrafficControlParameters.Basic.UnLockEntryPointWhenParkAtEquipment;
            if (entryPtUnregist)
                await StaMap.UnRegistPointsOfAGVRegisted(raiseReqAGV);
            else
            {
                List<int> keepRegistStateTags = new List<int>() { raiseReqAGV.currentMapPoint.TagNumber };
                var entryPts = raiseReqAGV.currentMapPoint.TargetNormalPoints().Select(pt => pt.TagNumber).ToList();
                keepRegistStateTags.AddRange(entryPts);
                //除了當前位置跟進入點，以外全部解註冊
                List<int> toUnRegistTags = StaMap.RegistDictionary.Where(pair => pair.Value.RegisterAGVName == raiseReqAGV.Name)
                                            .Where(pair => !keepRegistStateTags.Contains(pair.Key))
                                            .Select(pair => pair.Key).ToList();

                await StaMap.UnRegistPoints(raiseReqAGV.Name, toUnRegistTags);
            }
        }

        public static List<TrafficControlCommander> TrafficEventCommanders = new List<TrafficControlCommander>();
        private static void OrderHandlerBase_OnBufferOrderStarted(object? sender, OrderHandlerBase.BufferOrderState bufferOrderState)
        {
            IAGV orderOwnerAGV = bufferOrderState.orderBase.Agv;
            VehicleEvacuationService vehicleEvacuationService_SourceStation = null;
            VehicleEvacuationService vehicleEvacuationService_DestineStation = null;
            AvoidVehicleSolver? makeVehicleLeavingFromSourcePortSolver = vehicleEvacuationService_SourceStation != null ? null : _TryCreateAvoidSolver(bufferOrderState.bufferFrom);
            AvoidVehicleSolver? makeVehicleLeavingFromDestinePortSolver = vehicleEvacuationService_DestineStation != null ? null : _TryCreateAvoidSolver(bufferOrderState.bufferTo);
            if (makeVehicleLeavingFromDestinePortSolver == null && makeVehicleLeavingFromSourcePortSolver == null)
            {
                bufferOrderState.message = "Source station and Destine station is reachable!";
                bufferOrderState.returnCode = ALARMS.NONE;

                return;
            }
            List<Task<ALARMS>> solverTasks = new List<Task<ALARMS>>();

            bool isSourceDestineSameRack = (makeVehicleLeavingFromDestinePortSolver != null && makeVehicleLeavingFromSourcePortSolver != null &&
                                            bufferOrderState.bufferFrom.TagNumber == bufferOrderState.bufferTo.TagNumber);

            solverTasks.Add(_WaitSolverDoneTask(makeVehicleLeavingFromSourcePortSolver, bufferOrderState.cancellationToken));
            if (!isSourceDestineSameRack)
                solverTasks.Add(_WaitSolverDoneTask(makeVehicleLeavingFromDestinePortSolver, bufferOrderState.cancellationToken));

            //if (bufferOrderState.bufferFrom != null && bufferOrderState.bufferFrom.TagNumber != bufferOrderState.bufferTo.TagNumber)
            //    solverTasks.Add(_WaitSolverDoneTask(makeVehicleLeavingFromSourcePortSolver));

            Task.WhenAll(solverTasks.ToArray());

            var failureSolver = solverTasks.FirstOrDefault(task => task.Result != ALARMS.NONE);
            bufferOrderState.returnCode = failureSolver == null ? ALARMS.NONE : failureSolver.Result;

            async Task<ALARMS> _WaitSolverDoneTask(AvoidVehicleSolver solver, CancellationToken cancellationToken)
            {
                if (solver == null)
                    return ALARMS.NONE;
                return await solver.Solve(cancellationToken);
            }

            AvoidVehicleSolver? _TryCreateAvoidSolver(MapPoint pt)
            {
                if (pt == null)
                    return null;
                IAGV orderOwnerAGV = bufferOrderState.orderBase.Agv;
                IAGV? agvAtPoint = VMSManager.AllAGV.FilterOutAGVFromCollection(orderOwnerAGV)
                                                    .FirstOrDefault(vehicle => vehicle.currentMapPoint.TagNumber == pt.TagNumber);
                if (agvAtPoint == null)
                    return null;

                return new AvoidVehicleSolver(agvAtPoint, orderOwnerAGV, ACTION_TYPE.Park, AGVDbContext);
            }
        }


        private static void LoadUnloadTask_OnReleaseEntryPointRequesting(object? sender, LoadUnloadTask.ReleaseEntryPtRequest releasePtRequest)
        {


            //GOAL:若有其他AGV任務的目標為此TAG 則不允許解註冊,
            int portTagNumber = releasePtRequest.Agv.currentMapPoint.TagNumber;
            List<IAGV> otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(releasePtRequest.Agv).ToList();

            var vehicleCurrentStationType = releasePtRequest.Agv.currentMapPoint.StationType;

            bool IsUnloadAtBuffer = portTagNumber.IsRackPortStation() && releasePtRequest.Agv.CurrentRunningTask().ActionType == ACTION_TYPE.Unload;
            bool IsLoadAtMainEQ = portTagNumber.IsMainEQStation() && releasePtRequest.Agv.CurrentRunningTask().ActionType == ACTION_TYPE.Load;
            bool isAGVAtRack = vehicleCurrentStationType == STATION_TYPE.Buffer || vehicleCurrentStationType == STATION_TYPE.Buffer_EQ || vehicleCurrentStationType == STATION_TYPE.Charge_Buffer;
            var nearPortWorkingVehicles = otherVehicles.Where(vehicle => _IsGoToReleaseTagOrEntryPort(vehicle) || _IsGoToNearPortOfCurrentRack(vehicle));
            bool releaseForbidden = nearPortWorkingVehicles.Any();

            //if (releaseForbidden)
            //{
            //    releasePtRequest.Accept = false;
            //    releasePtRequest.Message = "當有其他車輛的取放貨目標工作站點相同不允許解除進入點註冊";
            //    return;
            //}
            //if (releasePtRequest.Agv.CurrentRunningTask().OrderData.IsHighestPriorityTask) //當超級訂單且沒有任何車子的終點是鄰近點時
            if (releasePtRequest.Agv.CurrentRunningTask().OrderData.IsHighestPriorityTask && !releaseForbidden) //當超級訂單且沒有任何車子的終點是鄰近點時
            {
                releasePtRequest.Accept = false;
                releasePtRequest.Message = "超級訂單[取放貨]時不允許解除進入點註冊!";
                return;
            }
            else
            {
                releasePtRequest.Accept = true;
            }

            //車輛任務是否為鄰近Port
            bool _IsGoToNearPortOfCurrentRack(IAGV _agv)
            {
                if (!isAGVAtRack || _agv == null)
                    return false;
                if (_agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                    return false;
                var _runningTask = _agv.CurrentRunningTask();
                if (_runningTask == null)
                    return false;

                int _tag = -1;
                if (_runningTask.Stage == VehicleMovementStage.Traveling_To_Source || _runningTask.Stage == VehicleMovementStage.WorkingAtSource)
                    _tag = _runningTask.OrderData.From_Station_Tag;
                else
                    _tag = _runningTask.OrderData.To_Station_Tag;
                MapPoint requestVehicleMapPt = StaMap.GetPointByTagNumber(portTagNumber);
                var entryPointsOfRequestVehicle = requestVehicleMapPt.TargetNormalPoints();
                var pointsOfNearByEntryPoints = entryPointsOfRequestVehicle.SelectMany(entry => entry.TargetNormalPoints());

                //判斷目的地是鄰近設備的進入點
                bool parkAtNearPortEntry = pointsOfNearByEntryPoints.Any(pt => pt.TagNumber == _tag);
                if (parkAtNearPortEntry)
                    return true;

                //判斷目的地是鄰近設備
                bool destineWorkStationNearByPort = StaMap.GetPointByTagNumber(_tag).TargetNormalPoints().Any(pt => pointsOfNearByEntryPoints.GetTagCollection().Contains(pt.TagNumber));
                if (destineWorkStationNearByPort)
                    return true;

                return false;
            }

            //
            bool _IsGoToReleaseTagOrEntryPort(IAGV _agv)
            {
                if (_agv == null)
                    return false;
                var _runningTask = _agv.CurrentRunningTask();
                if (_runningTask == null)
                    return false;
                bool _agvDestineIsReleaseTag = _runningTask.ActionType == ACTION_TYPE.None && _runningTask.DestineTag == releasePtRequest.EntryPoint.TagNumber;
                bool _agvNextActionIsEntrySamePort = _runningTask.NextAction != ACTION_TYPE.None && _GetNextActionDestineTag(_runningTask) == portTagNumber;
                return _agvDestineIsReleaseTag || _agvNextActionIsEntrySamePort;
            }

            int _GetNextActionDestineTag(TaskBase _runningTask)
            {
                VehicleMovementStage actionStage = _runningTask.Stage;
                //當前任務動作是移動至來源設備
                if (actionStage == VehicleMovementStage.Traveling_To_Source)
                    return _runningTask.OrderData.From_Station_Tag;
                //當前任務動作是移動至目的地設備或正在來源設備工作中
                else if (actionStage == VehicleMovementStage.Traveling_To_Destine || actionStage == VehicleMovementStage.WorkingAtSource)
                    return _runningTask.OrderData.To_Station_Tag;
                else
                    return -1;
            }

        }
        private static void HandleOnRequestVehicleLeaveWorkStationRequest(MoveTaskDynamicPathPlanV3.RequestVehicleLeaveWorkStationArgs args)
        {

            if (args.toAvoidVehicle == null)
                return;

            if (args.toAvoidVehicle.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING &&
                args.toAvoidVehicle.CurrentRunningTask().Stage != VehicleMovementStage.WorkingAtChargeStation)
            {
                return;
            }
            AvoidVehicleSolver _avoidVehicleSolver = new AvoidVehicleFromWorkStationSolverForV3(args.toAvoidVehicle, args.raisedReqestVehicle, ACTION_TYPE.Park, AGVDbContext);
            ALARMS alarmReturn = _avoidVehicleSolver.Solve(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token).GetAwaiter().GetResult();
            if (alarmReturn == ALARMS.TrafficDriveVehicleAwaybutVehicleNotOnline)
            {
                Task.WaitAll(RetryProcess());
            }
            args.alarmCode = alarmReturn;
            args.isCreateAvoidTaskDone = alarmReturn == ALARMS.TrafficDriveVehicleAwaybutVehicleStatusNotIdle || alarmReturn == ALARMS.NONE;


            async Task<ALARMS> RetryProcess()
            {
                int retryCnt = 0;
                while (alarmReturn != ALARMS.NONE)
                {
                    logger.Warn($"{args.raisedReqestVehicle.Name}要求{args.toAvoidVehicle.Name}退離工作站但該車未上線, 嘗試請求 {args.toAvoidVehicle.Name}上線...");
                    (bool succsss, int resultCode) = args.toAvoidVehicle.AGVOnlineFromAGVS(out string message);

                    if (!succsss)
                        logger.Warn($"嘗試請求 {args.toAvoidVehicle.Name}上線失敗{message}(result code:{resultCode})");

                    alarmReturn = _avoidVehicleSolver.Solve(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token).GetAwaiter().GetResult();
                    if (alarmReturn != ALARMS.NONE)
                    {
                        await Task.Delay(1000);
                        retryCnt++;
                        if (retryCnt >= 5)
                            return alarmReturn;
                    }
                    else
                        break;
                }
                return alarmReturn;
            }
        }
    }
}
