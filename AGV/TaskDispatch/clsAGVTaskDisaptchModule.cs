using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.AGVDispatch.RunMode;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.DATABASE.Helpers;
using AGVSystemCommonNet6.Exceptions;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Notify;
using Microsoft.EntityFrameworkCore;
using NLog;
using System.Diagnostics;
using VMSystem.AGV.TaskDispatch;
using VMSystem.AGV.TaskDispatch.OrderHandler;
using VMSystem.AGV.TaskDispatch.OrderHandler.DestineChangeWokers;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Dispatch;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.Solvers;
using VMSystem.VMS;
using static AGVSystemCommonNet6.clsEnums;
using static VMSystem.AGV.TaskDispatch.IAGVTaskDispather;

namespace VMSystem.AGV
{
    /// <summary>
    /// 任務派送模組
    /// </summary>
    public partial class clsAGVTaskDisaptchModule : IAGVTaskDispather
    {
        public enum AGV_ORDERABLE_STATUS
        {
            EXECUTABLE,
            EXECUTING,
            AGV_STATUS_ERROR,
            NO_ORDER,
            AGV_OFFLINE,
            EXECUTING_RESUME,
            BatteryLowLevel,
            ChargingButBatteryUnderMiddleLevel,
            BatteryStatusError,
            SystemError,
            Disconnection,
            Initializing
        }
        public CancellationTokenSource autoChargeDelayCts { get; set; } = new CancellationTokenSource();

        internal int previousNoUsableChargerTag = -1;
        public IAGV agv;
        private PathFinder pathFinder = new PathFinder();
        private DateTime LastNonNoOrderTime;
        private bool _IsChargeTaskCreating;
        private bool _IsChargeStatesChecking = false;
        private NLog.Logger logger;

        private AGV_ORDERABLE_STATUS previous_OrderExecuteState = AGV_ORDERABLE_STATUS.AGV_STATUS_ERROR;
        private bool _IsChargeTaskNotExcutableCauseCargoExist = false;
        static int TASK_PER_AGV_FULL_LOAD => TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy.dynamicWeightAdjustRatio.TASK_PER_AGV_FULL_LOAD;
        private bool IsChargeTaskNotExcutableCauseCargoExist
        {
            get => _IsChargeTaskNotExcutableCauseCargoExist;
            set
            {
                if (_IsChargeTaskNotExcutableCauseCargoExist != value)
                {
                    if (value)
                    {

                    }
                    else
                    {

                    }
                    _IsChargeTaskNotExcutableCauseCargoExist = value;
                }
            }
        }
        DateTime lastStatusErrorTime = DateTime.MaxValue;
        public AGV_ORDERABLE_STATUS OrderExecuteState
        {
            get => previous_OrderExecuteState;
            set
            {
                if (previous_OrderExecuteState != value)
                {
                    previous_OrderExecuteState = value;
                    logger.Info($"{agv.Name} Order Execute State Changed to {value}(System Run Mode={SystemModes.RunMode}");
                    lastStatusErrorTime = value == AGV_ORDERABLE_STATUS.AGV_STATUS_ERROR ? DateTime.Now : DateTime.MaxValue;
                }
            }
        }
        private static SemaphoreSlim semaphore = new SemaphoreSlim(1, 1);


        /// <summary>
        /// 自動派AGV去充電
        /// 條件 : 運轉模式
        /// </summary>
        protected virtual async Task CheckAutoCharge()
        {
            Task<clsAlarmDto> _charge_forbid_alarm = null;
            while (true)
            {
                await Task.Delay(10);

                _waitAutoSearchStationFailDelaySignal.WaitOne();

                if (agv.online_state == ONLINE_STATE.OFFLINE || SystemModes.RunMode == RUN_MODE.MAINTAIN)
                    continue;

                if (_IsChargeStatesChecking)
                    continue;

                if (previous_OrderExecuteState != AGV_ORDERABLE_STATUS.NO_ORDER)
                    continue;

                if (agv.IsSolvingTrafficInterLock)
                    continue;

                if (agv.main_state == clsEnums.MAIN_STATUS.Charging)
                    continue;

                double speedUpRatio = SystemModes.IsProcessEmulationMode ? AGVSConfigulator.SysConfigs.ProcessFlowSimulationConfig.speedUpFactor : 1;

                try
                {
                    autoChargeDelayCts = new CancellationTokenSource();
                    await Task.Delay(TimeSpan.FromSeconds(AGVSConfigulator.SysConfigs.AutoModeConfigs.AGVIdleTimeUplimitToExecuteChargeTask / speedUpRatio), autoChargeDelayCts.Token);
                }
                catch (TaskCanceledException ex)
                {
                    logger.Warn($"等待自動充電 delay 期間被要求停止等待");
                    if (SystemModes.RunMode == RUN_MODE.MAINTAIN || agv.online_state == ONLINE_STATE.OFFLINE || agv.main_state == MAIN_STATUS.DOWN)
                        continue;
                }

                if (agv.IsAGVHasCargoOrHasCargoID(out string cstID) && !agv.currentMapPoint.IsCharge)
                {
                    bool alarmAddedButNotChecked = DatabaseCaches.Alarms.UnCheckedAlarms.Any(al => al.Equipment_Name == agv.Name && al.AlarmCode == (int)ALARMS.Cannot_Auto_Parking_When_AGV_Has_Cargo);
                    if (alarmAddedButNotChecked)
                        continue;
                    _charge_forbid_alarm = AlarmManagerCenter.AddAlarmAsync(ALARMS.Cannot_Auto_Parking_When_AGV_Has_Cargo, ALARM_SOURCE.AGVS, ALARM_LEVEL.WARNING, agv.Name, agv.currentMapPoint.Graph.Display);
                    await Task.Delay(500);
                    continue;
                }

                bool any_charge_task_run_or_ready_to_run = taskList.Any(task => task != null && task.Action == ACTION_TYPE.Charge && (task.State == TASK_RUN_STATUS.WAIT || task.State == TASK_RUN_STATUS.NAVIGATING));
                if (any_charge_task_run_or_ready_to_run)
                    continue;

                //新增條件:當任務駐列不為空時不指派充電任務

                bool _IsAnyTaskQueuing = DatabaseCaches.TaskCaches.InCompletedTasks.Any(tk => tk.DesignatedAGVName == agv.Name);
                if (_IsAnyTaskQueuing)
                    continue;

                bool _IsAnyChargeTaskAssigned = DatabaseCaches.TaskCaches.InCompletedTasks.Any(tk => tk.DesignatedAGVName == agv.Name && (tk.Action == ACTION_TYPE.Charge || tk.Action == ACTION_TYPE.DeepCharge));

                if (_IsAnyChargeTaskAssigned)
                    continue;

                bool IsNeedCharge = IsAGVIdleNeedCharge(out string caseDescription);
                bool IsAnyBatLevelZero = agv.states.Electric_Volume.Any(v => v == 0);
                if (IsNeedCharge && IsAnyBatLevelZero)
                    await Task.Delay(1000);

                if (GenerateChargeOrderAfterAvoidParking || IsAGVIdleNeedCharge(out caseDescription))
                {

                    logger.Info($"AGV {agv.Name} Auto Dispatch Charge Order.  Reason={caseDescription}");
                    if (_charge_forbid_alarm != null)
                        AlarmManagerCenter.RemoveAlarm(_charge_forbid_alarm.Result);
                    _charge_forbid_alarm = null;

                    ParkStationSearch _parkStationSearcher = new ParkStationSearch(DispatchCenter.ChargeStationDispatchConfigs.DistanceOrderBy,
                                                                                   onlyChargeStation: !DispatchCenter.ChargeStationDispatchConfigs.UseParkableBufferWhenBatteryLevelHigh);
                    try
                    {
                        await semaphore.WaitAsync();
                        ParkStationSearch.ParkStationSearchResult searchReuslt = await _parkStationSearcher.FindStationToPark(this.agv);
                        await CreateAutoParkOrder(searchReuslt.ActionType, searchReuslt.Tag);
                        await Task.Delay(500);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                    //CreateAutoParkOrder(_autoSearchParkStation ? ACTION_TYPE.Park : ACTION_TYPE.Charge);
                }
                else if (IsAnyBatLevelZero)
                {
                    logger.Warn($"Battery Level Zero but reconvery soon. No Charge order created.");
                }

                bool IsAGVIdleNeedCharge(out string caseDescription)
                {
                    caseDescription = "";
                    if (GenerateChargeOrderAfterAvoidParking)
                    {
                        caseDescription = $"AGV 於 RACK 避車且已經過一段時間";
                        return true;
                    }

                    if (agv.IsAGVIdlingAtParkableStationButBatteryLevelLow())
                    {
                        caseDescription = $"AGV在充電站內電量低於閥值且主狀態非充電中(當前狀態={agv.main_state})";
                        return true;
                    }
                    if (agv.IsAGVIdlingAtNormalPoint())
                    {
                        caseDescription = $"AGV在一般點位且IDLE(當前狀態={agv.main_state})";
                        return true;
                    }
                    return false;
                }

            }
        }
        private SemaphoreSlim _syncTaskQueueFronDBSemaphoreSlim = new SemaphoreSlim(1, 1);

        private CancellationTokenSource _DelayWhenAutoSearchStationFailCts = new CancellationTokenSource();
        private ManualResetEvent _waitAutoSearchStationFailDelaySignal = new ManualResetEvent(true);
        private bool _autoSearchParkStation = false;
        public async Task<int> TryAppendTasksToQueue(List<clsTaskDto> tasksCollection)
        {
            try
            {
                var notInQuqueOrders = tasksCollection.FindAll(task => !taskList.Any(tk => tk.TaskName == task.TaskName))
                                                        .SkipWhile(tk => tk.DesignatedAGVName != agv.Name);

                if (!notInQuqueOrders.Any())
                    return 0;

                foreach (var order in notInQuqueOrders)
                {
                    order.VehicleRecieveTime = DateTime.Now;
                    order.TransferFromVehicleName = string.Empty;
                    try
                    {
                        var result = await AGVSSerivces.DATABASE.ModifyTaskDto(order);
                        if (!result.IsSuccess)
                            throw new Exception(result.Message);
                    }
                    catch (Exception ex)
                    {
                        logger.Error("嘗試修改資料庫'訂單-VehicleRecieveTime'時發生例外", ex);
                    }
                }
                taskList.AddRange(notInQuqueOrders);
                bool isAnyCarryOrderIn = notInQuqueOrders.Any(tk => tk.Action == ACTION_TYPE.Carry);
                if (SystemModes.RunMode == RUN_MODE.RUN && isAnyCarryOrderIn)
                {
                    _DelayWhenAutoSearchStationFailCts.Cancel();
                    TryAbortCurrentChargeOrderForCarryOrderGet(notInQuqueOrders);
                    TryCancelAllWaitingForRunChargeOrder();
                }
                return notInQuqueOrders.Count();
            }
            catch (Exception ex)
            {
                throw;
            }
            finally
            { }
        }

        private async Task TryCancelAllWaitingForRunChargeOrder()
        {
            await Task.Delay(100).ContinueWith(async tk =>
            {
                try
                {
                    await VMSManager.tasksLock.WaitAsync();
                    AGVSDbContext dbContext = VMSManager.AGVSDbContext;

                    List<string> taskNamesOfChargeWaiting = taskList.Where(_order => _order.State == TASK_RUN_STATUS.WAIT && _order.Action == ACTION_TYPE.Charge)
                                                                   .Select(waiting_order => waiting_order.TaskName).ToList();
                    if (!taskNamesOfChargeWaiting.Any())
                        return;

                    foreach (var taskName in taskNamesOfChargeWaiting)
                    {
                        taskList.Remove(taskList.First(tk => tk.TaskName == taskName));
                        var dataDto = dbContext.Tasks.FirstOrDefault(task => task.TaskName == taskName);
                        if (dataDto != null)
                        {
                            dataDto.FinishTime = DateTime.Now;
                            dataDto.State = TASK_RUN_STATUS.CANCEL;
                            dataDto.FailureReason = "Carry Order Get.Auto Cancel Charge Task";
                        }
                    }
                    await dbContext.SaveChangesAsync();

                }
                catch (Exception ex)
                {
                    logger.Error(ex);
                    NotifyServiceHelper.WARNING($"嘗試取消駐列中的充電任務過程中發生錯誤({agv.Name})");
                }
                finally
                {
                    VMSManager.tasksLock.Release();
                }
            });
        }

        private async void TryAbortCurrentChargeOrderForCarryOrderGet(IEnumerable<clsTaskDto> newOrders)
        {
            bool isAgvRunningTrafficControlTask = OrderHandler.OrderData.IsTrafficControlTask;
            bool isAgvChargeOrderRunning = this.OrderExecuteState == AGV_ORDERABLE_STATUS.EXECUTING &&
                                            (OrderHandler.OrderAction == ACTION_TYPE.Charge || isAgvRunningTrafficControlTask);
            if (isAgvChargeOrderRunning)
            {
                NotifyServiceHelper.INFO($"[{agv.Name}] 收到搬運任務，準備取消當前{(isAgvRunningTrafficControlTask ? "交管" : "充電")}任務");
                await OrderHandler.CancelOrder(OrderHandler.OrderData.TaskName, false, "更換任務(Change Task)");
            }
        }

        //public virtual List<clsTaskDto> taskList { get; } = new List<clsTaskDto>();
        public virtual List<clsTaskDto> taskList { get; private set; } = new List<clsTaskDto>();

        public List<clsTaskDownloadData> jobs = new List<clsTaskDownloadData>();

        protected TaskDatabaseHelper TaskDBHelper = new TaskDatabaseHelper();

        public Dictionary<int, List<MapPoint>> Dict_PathNearPoint { get; set; } = new Dictionary<int, List<MapPoint>>();

        public clsAGVTaskDisaptchModule()
        {
        }
        public clsAGVTaskDisaptchModule(IAGV agv)
        {
            this.agv = agv;
            logger = agv.logger;
        }


        public virtual async Task Run()
        {
            if (!agv.IsStatusSyncFromThirdPartySystem)
            {
                TaskAssignWorker();
                CheckAutoCharge();
            }
        }
        private AGV_ORDERABLE_STATUS GetAGVReceiveOrderStatus()
        {
            try
            {
                if (agv.main_state == MAIN_STATUS.Initializing)
                    return AGV_ORDERABLE_STATUS.Initializing;
                if (agv.main_state == clsEnums.MAIN_STATUS.DOWN)
                    return AGV_ORDERABLE_STATUS.AGV_STATUS_ERROR;

                if (agv.online_state == clsEnums.ONLINE_STATE.OFFLINE)
                    return AGV_ORDERABLE_STATUS.AGV_OFFLINE;
                if (!taskList.Any(tk => tk.DesignatedAGVName == agv.Name && tk.State == TASK_RUN_STATUS.WAIT || tk.State == TASK_RUN_STATUS.NAVIGATING))
                    return AGV_ORDERABLE_STATUS.NO_ORDER;
                if (taskList.Any(tk => tk.State == TASK_RUN_STATUS.NAVIGATING && tk.DesignatedAGVName == agv.Name) || agv.main_state == clsEnums.MAIN_STATUS.RUN)
                    return AGV_ORDERABLE_STATUS.EXECUTING;

                return AGV_ORDERABLE_STATUS.EXECUTABLE;
            }
            catch (Exception ex)
            {
                logger.Error(ex);
                return AGV_ORDERABLE_STATUS.SystemError;
            }
        }
        public OrderHandlerBase OrderHandler { get; set; } = new MoveToOrderHandler();

        public IReadOnlyList<clsTaskDto> TasksByPriority
        {
            get
            {
                return taskList.Where(tk => tk.State == TASK_RUN_STATUS.WAIT)
                                                                .OrderByDescending(task => task.Priority)
                                                                .ThenBy(task => task.RecieveTime)
                                                                .Where(tk => tk.DesignatedAGVName == agv.Name)
                                                                .ToList();
            }
        }
        protected virtual async Task TaskAssignWorker()
        {
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        OrderExecuteState = GetAGVReceiveOrderStatus();
                        switch (OrderExecuteState)
                        {
                            case AGV_ORDERABLE_STATUS.EXECUTABLE:
                                OrderHandler.RunningTask.UpdateStateDisplayMessage("任務指派中...");
                                await Task.Delay(200);
                                if (!TasksByPriority.Any())
                                {
                                    taskList.Clear();
                                    continue;
                                }
                                clsTaskDto _ExecutingTask = TasksByPriority.First();

                                if (_ExecutingTask.Action == ACTION_TYPE.Carry && _ExecutingTask.From_Station != agv.Name && agv.IsAGVHasCargoOrHasCargoID(out string cstID))
                                {

                                    _ExecutingTask.DesignatedAGVName = "";
                                    _ExecutingTask.StartTime = DateTime.MinValue;
                                    await this.OrderHandler.ModifyOrder(_ExecutingTask);
                                    await Task.Delay(200);
                                    while (DatabaseCaches.TaskCaches.WaitExecuteTasks.Any(tk => tk.TaskName == _ExecutingTask.TaskName && tk.DesignatedAGVName == agv.Name))
                                    {
                                        await Task.Delay(100);
                                    }
                                    taskList.Remove(_ExecutingTask);
                                    continue;
                                }

                                //double check with database
                                bool IsOrderReallyWaitingExcute = DatabaseCaches.TaskCaches.WaitExecuteTasks.Any(dto => dto.DesignatedAGVName == agv.Name && dto.TaskName == _ExecutingTask.TaskName);

                                if (!IsOrderReallyWaitingExcute)
                                {
                                    taskList.Remove(taskList.First(t => t.TaskName == _ExecutingTask.TaskName));
                                    continue;
                                }

                                ALARMS alarm_code = ALARMS.NONE;
                                agv.StopDeepCharge(true);


                                bool isAnyTaskInRunningState(out List<clsTaskDto> runningRemainTasks)
                                {
                                    runningRemainTasks = DatabaseCaches.TaskCaches.RunningTasks
                                                                                     .Where(order => order.DesignatedAGVName == agv.Name && order.TaskName != _ExecutingTask.TaskName)
                                                                                     .ToList();
                                    return runningRemainTasks.Any();
                                }

                                try
                                {
                                    Stopwatch stopwatch = Stopwatch.StartNew();
                                    while (isAnyTaskInRunningState(out var runningTasks))
                                    {
                                        logger.Info($"執行新訂單但有狀態為執行中的其他訂單殘留");
                                        if (stopwatch.Elapsed.TotalSeconds > 10)
                                        {
                                            break;
                                        }

                                        foreach (var item in runningTasks)
                                        {
                                            item.State = TASK_RUN_STATUS.CANCEL;
                                            await AGVSSerivces.DATABASE.ModifyTaskDto(item);
                                        }
                                        await Task.Delay(500);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    logger.Error(ex);
                                }

                                OrderHandlerFactory factory = new OrderHandlerFactory();
                                OrderHandler = factory.CreateHandler(_ExecutingTask);
                                bool isAutoSearchChargeStation = _ExecutingTask.Action == ACTION_TYPE.Charge || _ExecutingTask.Action == ACTION_TYPE.DeepCharge;
                                (bool autoSearchConfrim, ALARMS autoSearch_alarm_code) = await CheckTaskOrderContentAndTryFindBestWorkStation(_ExecutingTask);

                                previousNoUsableChargerTag = -1;
                                _autoSearchParkStation = false;
                                if (!autoSearchConfrim)
                                {
                                    if (autoSearch_alarm_code != ALARMS.NONE && AlarmManagerCenter.AlarmCodes.TryGetValue(autoSearch_alarm_code, out var alarmDto))
                                        _ExecutingTask.FailureReason = alarmDto.Description;
                                    else
                                        _ExecutingTask.FailureReason = isAutoSearchChargeStation ? "找不到可用的充電站()" : autoSearch_alarm_code.ToString();
                                    _ExecutingTask.FinishTime = DateTime.Now;
                                    _ExecutingTask.State = _ExecutingTask.TaskName.Contains("NewChargeStation") ? TASK_RUN_STATUS.CANCEL : TASK_RUN_STATUS.FAILURE;

                                    await AlarmManagerCenter.AddAlarmAsync(autoSearch_alarm_code, ALARM_SOURCE.AGVS, ALARM_LEVEL.WARNING);
                                    if (!isAutoSearchChargeStation)
                                        await OrderHandler.ModifyOrder(_ExecutingTask);
                                    else
                                        await AGVSSerivces.DATABASE.DeleteTaskDto(_ExecutingTask);

                                    try
                                    {
                                        _waitAutoSearchStationFailDelaySignal.Reset();
                                        _DelayWhenAutoSearchStationFailCts = new CancellationTokenSource();
                                        if (isAutoSearchChargeStation)
                                        {
                                            _autoSearchParkStation = true;
                                            OrderHandler.RunningTask.UpdateStateDisplayMessage("無可用充電樁,將尋找可停車點...");
                                            await Task.Delay(3000, _DelayWhenAutoSearchStationFailCts.Token);
                                        }
                                        else
                                        {
                                            OrderHandler.RunningTask.UpdateStateDisplayMessage("無可用充電樁...等待中");
                                            await Task.Delay(10000, _DelayWhenAutoSearchStationFailCts.Token);
                                        }
                                    }
                                    catch (Exception)
                                    {
                                    }
                                    finally
                                    {
                                        _waitAutoSearchStationFailDelaySignal.Set();
                                    }

                                    continue;
                                }
                                agv.IsTrafficTaskExecuting = _ExecutingTask.DispatcherName.ToUpper() == "TRAFFIC";
                                _ExecutingTask.State = TASK_RUN_STATUS.NAVIGATING;
                                //await ExecuteTaskAsync(_ExecutingTask);

                                if (OrderHandler.OrderAction == ACTION_TYPE.Charge || OrderHandler.OrderAction == ACTION_TYPE.DeepCharge)
                                {
                                    if (GenerateChargeOrderAfterAvoidParking)
                                        GenerateChargeOrderAfterAvoidParking = false;

                                    if (OrderHandler.OrderAction == ACTION_TYPE.DeepCharge)
                                    {
                                        DeepChargeRecorder deepChargeRecorder = new DeepChargeRecorder(this.agv, OrderHandler.OrderData.TaskName);
                                        this.agv.UpdateDeepChargeRecorder(deepChargeRecorder);
                                    }
                                }
                                else
                                {
                                    genChargeOrderAfterAvoidParkCancelTokenSource?.Cancel();
                                }
                                agv.NavigationState.StateReset();
                                OrderHandler.StartOrder(agv);
                                OrderHandler.OnTaskCanceled += OrderHandler_OnTaskCanceled;
                                OrderHandler.OnOrderFinish += OrderHandler_OnOrderFinish;
                                OrderExecuteState = AGV_ORDERABLE_STATUS.EXECUTING;

                                _ = CheckAndTryReleaseLastOrderIfVeryBusy();
                                // _taskListFromAGVS.RemoveAt(_taskListFromAGVS.FindIndex(tk => tk.TaskName == _ExecutingTask.TaskName));
                                await Task.Delay(1000);
                                break;
                            case AGV_ORDERABLE_STATUS.Disconnection:
                                OrderHandler.RunningTask.UpdateStateDisplayMessage("Disconnection");
                                break;
                            case AGV_ORDERABLE_STATUS.EXECUTING:
                                //confirm 
                                List<clsTaskDto> _completedButStillExistTasks = taskList.Where(tk => DatabaseCaches.TaskCaches.CompleteTasks.Any(_ctk => _ctk.DesignatedAGVName == agv.Name && _ctk.TaskName == tk.TaskName)).ToList();
                                foreach (clsTaskDto item in _completedButStillExistTasks)
                                {
                                    taskList.Remove(item);
                                    logger.Warn($"Remove {item.TaskName} from queue because it already mark as completed");
                                }

                                break;
                            case AGV_ORDERABLE_STATUS.AGV_STATUS_ERROR:
                                OrderHandler.RunningTask.UpdateStateDisplayMessage("STATUS_ERROR");

                                bool isagvHasCargo = agv.IsAGVHasCargoOrHasCargoID(out _);
                                if ((isagvHasCargo || (DateTime.Now - lastStatusErrorTime).TotalSeconds > 10) && TasksByPriority.Any())
                                {
                                    await CheckAndTryReleaseLastOrderIfVeryBusy(forceAllRelease: isagvHasCargo, reason: $"因 {agv.Name} 狀態異常({agv.main_state})");
                                    lastStatusErrorTime = DateTime.Now;
                                }

                                break;
                            case AGV_ORDERABLE_STATUS.NO_ORDER:
                                bool isCharging = agv.main_state == clsEnums.MAIN_STATUS.Charging;
                                if (!_IsChargeStatesChecking)
                                {
                                    string _chargingText = agv.batteryStatus == IAGV.BATTERY_STATUS.DEEPCHARGING ? "深度充電中..." : "充電中...";
                                    OrderHandler.RunningTask.UpdateStateDisplayMessage(isCharging ? _chargingText : "IDLE");
                                }
                                break;
                            case AGV_ORDERABLE_STATUS.AGV_OFFLINE:
                                OrderHandler.RunningTask.UpdateStateDisplayMessage("OFFLINE");
                                break;
                            case AGV_ORDERABLE_STATUS.EXECUTING_RESUME:
                                break;
                            case AGV_ORDERABLE_STATUS.Initializing:
                                OrderHandler.RunningTask.UpdateStateDisplayMessage("Initializing");
                                break;
                            default:
                                break;
                        }
                        //int removeNum = _taskListFromAGVS.RemoveAll(task => task.State == TASK_RUN_STATUS.CANCEL || task.State == TASK_RUN_STATUS.FAILURE || task.State == TASK_RUN_STATUS.ACTION_FINISH);
                    }
                    catch (NoPathForNavigatorException ex)
                    {
                        ExecutingTaskName = "";
                        AlarmManagerCenter.AddAlarmAsync(ALARMS.TRAFFIC_ABORT);
                    }
                    catch (IlleagalTaskDispatchException ex)
                    {
                        logger.Error(ex);
                        ExecutingTaskName = "";
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex);
                        ExecutingTaskName = "";
                        AlarmManagerCenter.AddAlarmAsync(ALARMS.TRAFFIC_ABORT);
                    }
                    finally
                    {
                        await Task.Delay(500);
                    }
                }
            });
        }

        private async Task CheckAndTryReleaseLastOrderIfVeryBusy(bool forceAllRelease = false, string reason = "因柱列任務數過多")
        {
            try
            {
                if (SystemModes.RunMode != RUN_MODE.RUN || !TasksByPriority.Any())
                    return;

                var notExecuteCarryOrders = TasksByPriority.Where(order => !order.IsFromAGV && order.Action == ACTION_TYPE.Carry).ToList();

                if (forceAllRelease)
                {
                    for (int i = 0; i < notExecuteCarryOrders.Count; i++)
                    {

                        await _ProcessRelease(notExecuteCarryOrders[i]);
                    }
                }
                else
                {
                    if (notExecuteCarryOrders.Count >= TASK_PER_AGV_FULL_LOAD)
                    {
                        var lastOrder = notExecuteCarryOrders.FirstOrDefault();
                        if (lastOrder == null)
                            return;

                        await _ProcessRelease(lastOrder);
                    }

                }

                async Task _ProcessRelease(clsTaskDto _order)
                {
                    if (_order == null || _order.IsFromAGV)
                        return;

                    var lastOrderToRemove = taskList.FirstOrDefault(order => order.TaskName == _order.TaskName);
                    if (lastOrderToRemove == null)
                        return;

                    logger.Warn($"{reason}，將任務-{lastOrderToRemove.TaskName} 釋出給調度中心重新指派車輛(Maybe rollback to...)");
                    taskList.Remove(lastOrderToRemove);
                    lastOrderToRemove.DesignatedAGVName = string.Empty;
                    await ReleaseOrder(lastOrderToRemove);
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex);
            }
            finally
            {
            }

        }

        private async Task ReleaseOrder(clsTaskDto order)
        {
            DBDataService.OperationResult result = await AGVSSerivces.DATABASE.ModifyTaskDto(order);

            if (!result.IsSuccess)
            {
                order.DesignatedAGVName = agv.Name;
                taskList.Add(order);//加回來

                logger.Warn($"任務 {order.TaskName} 釋出失敗(呼叫 AGVS API 修改資料庫失敗)，重新返回柱列");
            }
        }

        private async void OrderHandler_OnOrderFinish(object? sender, OrderHandlerBase e)
        {
            var order = OrderHandler.OrderData.Clone();

            if (order.TaskName.Contains($"Avoid-{ACTION_TYPE.Park.ToString()}") && order.IsTrafficControlTask && agv.currentMapPoint.StationType != MapPoint.STATION_TYPE.Normal)
            {
                //倒數計時 然後叫去充電
                OnChargeFlagAfterAvoidParkActionFinishAsync();
            }

            OrderHandler.OnOrderFinish -= OrderHandler_OnOrderFinish;
            taskList.RemoveAll(task => task == null || task?.TaskName == e.OrderData.TaskName);

            NotifyServiceHelper.SUCCESS($"任務-{e.OrderData.TaskName} 已完成.");
        }

        private async Task OnChargeFlagAfterAvoidParkActionFinishAsync()
        {
            try
            {
                genChargeOrderAfterAvoidParkCancelTokenSource = new CancellationTokenSource();
                double _delayTime = TrafficControlCenter.TrafficControlParameters.Experimental.GoToChargeStationTimeAfterAvoidAtRackSec;
                await Task.Delay(TimeSpan.FromSeconds(Debugger.IsAttached ? 10 : _delayTime), genChargeOrderAfterAvoidParkCancelTokenSource.Token);
                GenerateChargeOrderAfterAvoidParking = true;
            }
            catch
            {
                GenerateChargeOrderAfterAvoidParking = false;
            }
            finally
            {

            }
        }

        private void OrderHandler_OnTaskCanceled(object? sender, OrderHandlerBase e)
        {
            OrderHandler.OnTaskCanceled -= OrderHandler_OnTaskCanceled;
            taskList.RemoveAll(task => task == null || task?.TaskName == e.OrderData.TaskName);
            NotifyServiceHelper.INFO($"任務-{e.OrderData.TaskName} 已取消.");
        }

        private async Task CreateAutoParkOrder(ACTION_TYPE action, int StationTag = -1)
        {
            await TaskDBHelper.Add(new clsTaskDto
            {
                Action = action,
                TaskName = $"{action}-{agv.Name}_{DateTime.Now.ToString("yyMMdd_HHmmssff")}",
                DispatcherName = "",
                DesignatedAGVName = agv.Name,
                RecieveTime = DateTime.Now,
                To_Station = StationTag + ""
            });
        }

        public string ExecutingTaskName { get; set; } = "";

        private bool GenerateChargeOrderAfterAvoidParking;
        private CancellationTokenSource genChargeOrderAfterAvoidParkCancelTokenSource = new CancellationTokenSource();

        private TASK_RUN_STATUS TaskTrackerQueryOrderStatusCallback(string taskName)
        {
            var _taskEntity = taskList.FirstOrDefault(task => task.TaskName == taskName);
            if (_taskEntity != null)
                return _taskEntity.State;
            else
                return TASK_RUN_STATUS.FAILURE;
        }

        public async Task<int> TaskFeedback(FeedbackData feedbackData)
        {
            var task_tracking = taskList.Where(task => task != null && task.TaskName == feedbackData.TaskName).FirstOrDefault();
            if (task_tracking == null)
            {
                //AsyncTaskQueueFromDatabase();
                logger.Warn($"{agv.Name} task feedback, but order already not tracking");
                return 0;
            }

            var task_status = feedbackData.TaskStatus;
            if (task_status == TASK_RUN_STATUS.ACTION_FINISH || task_status == TASK_RUN_STATUS.FAILURE || task_status == TASK_RUN_STATUS.CANCEL || task_status == TASK_RUN_STATUS.NO_MISSION)
            {
                ExecutingTaskName = "";
                agv.IsTrafficTaskExecuting = false;
            }
            //_ = Task.Run(() => TaskStatusTracker.HandleAGVFeedback(feedbackData));
            OrderHandler.HandleAGVFeedbackAsync(feedbackData);
            return 0;
        }

        public async Task<SimpleRequestResponse> PostTaskRequestToAGVAsync(clsTaskDownloadData data)
        {
            try
            {
                if (agv.options.Simulation)
                    return new SimpleRequestResponse();
                //return await AgvSimulation.ActionRequestHandler(data);

                SimpleRequestResponse taskStateResponse = await agv.AGVHttp.PostAsync<SimpleRequestResponse, clsTaskDownloadData>($"/api/TaskDispatch/Execute", data);
                return taskStateResponse;
            }
            catch (Exception ex)
            {
                return new SimpleRequestResponse
                {
                    ReturnCode = RETURN_CODE.System_Error
                };
            }
        }



        public void DispatchTrafficTask(clsTaskDownloadData task_download_data)
        {
            var _ExecutingTask = new clsTaskDto()
            {
                DesignatedAGVName = agv.Name,
                DispatcherName = "Traffic",
                Carrier_ID = task_download_data.CST.FirstOrDefault().CST_ID,
                TaskName = task_download_data.Task_Name,
                Priority = 10,
                Action = task_download_data.Action_Type,
                To_Station = task_download_data.Destination.ToString(),
                RecieveTime = DateTime.Now,
                State = TASK_RUN_STATUS.WAIT,
                IsTrafficControlTask = true,
            };
            TaskDBHelper.Add(_ExecutingTask);
        }

        private List<IAGV> WaitingForYieldedAGVList = new List<IAGV>();
        public WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY AGVWaitingYouNotify(IAGV waiting_for_move_agv)
        {
            if (OrderExecuteState == AGV_ORDERABLE_STATUS.EXECUTING)
            {

                if (WaitingForYieldedAGVList.Contains(waiting_for_move_agv))
                    return WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY.PLEASE_WAIT;

                bool isMoving = this.OrderHandler.RunningTask.ActionType == ACTION_TYPE.None;
                if (!isMoving)
                    return WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY.PLEASE_WAIT;


                //若這部AGV目前的軌跡終點將不會阻擋
                var _waiting_agv_order_handler = waiting_for_move_agv.taskDispatchModule.OrderHandler;
                ACTION_TYPE order_action_of_waiting_agv = _waiting_agv_order_handler.OrderAction;
                ACTION_TYPE order_action_of_be_request_agv = this.OrderHandler.OrderAction;
                var remainTags_of_yield_AGV = this.OrderHandler.RunningTask.MoveTaskEvent.AGVRequestState.RemainTagList;
                remainTags_of_yield_AGV = remainTags_of_yield_AGV.Skip(remainTags_of_yield_AGV.IndexOf(this.agv.states.Last_Visited_Node)).ToList();
                int destineOfCurrentpath = remainTags_of_yield_AGV.Count == 0 ? this.agv.states.Last_Visited_Node : remainTags_of_yield_AGV.Last();

                if (order_action_of_be_request_agv == ACTION_TYPE.Charge)
                {
                    int chargeStationTag = this.OrderHandler.OrderData.To_Station_Tag;
                    int secondaryTagOfChargeStation = StaMap.GetPointByIndex(StaMap.GetPointByTagNumber(chargeStationTag).Target.Keys.First()).TagNumber;
                    if (secondaryTagOfChargeStation == this.agv.states.Last_Visited_Node)
                        return WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY.PLEASE_WAIT;
                }

                bool notBlockedlater = !_waiting_agv_order_handler.RunningTask.MoveTaskEvent.AGVRequestState.NextSequenceTaskRemainTagList.Contains(destineOfCurrentpath);
                bool waitingAGVBlockedYieldAGV = remainTags_of_yield_AGV.Contains(waiting_for_move_agv.states.Last_Visited_Node);

                if (notBlockedlater && !waitingAGVBlockedYieldAGV)
                    return WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY.PLEASE_WAIT;


                if (order_action_of_waiting_agv == ACTION_TYPE.Charge)
                    return WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY.PLEASE_YIELD_ME;

                OrderHandler.StartTrafficControl();
                //先實作退讓
                WaitingForYieldedAGVList.Add(waiting_for_move_agv);
                this.OrderHandler.RunningTask.WaitingForAGV = WaitingForYieldedAGVList;

                StartYieldAGVAction(waiting_for_move_agv);

            }
            return WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY.PLEASE_WAIT;
        }

        /// <summary>
        /// 開始進行讓路
        /// </summary>
        /// <param name="waiting_for_move_agv"></param>
        private void StartYieldAGVAction(IAGV waiting_for_move_agv)
        {
            Task.Run(async () =>
            {
                TrafficEventCommanderFactory factory = new TrafficEventCommanderFactory();
                var commander = factory.CreateYieldWayEventWhenAGVMovingCommander(waiting_for_move_agv, this.agv);
                var _solveReuslt = await commander.StartSolve();
                OrderHandler.FinishTrafficControl();
                if (_solveReuslt.Status != clsSolverResult.SOLVER_RESULT.SUCCESS)
                {
                    return;
                }
                WaitAGVPass(waiting_for_move_agv);
                logger.Trace($"Continue Task-{this.OrderHandler.OrderData.TaskName} {this.agv.main_state}");
                this.OrderHandler.RunningTask.DistpatchToAGV();
                void WaitAGVPass(IAGV waiting_for_move_agv)
                {
                    this.OrderHandler.RunningTask.CreateTaskToAGV();
                    var nextTrajTags = (this.OrderHandler.RunningTask as MoveTask).TaskSequenceList.Last().GetTagCollection();
                    var remainTags = nextTrajTags.Skip(nextTrajTags.ToList().IndexOf(this.agv.states.Last_Visited_Node) + 1).ToList();
                    var _waiting_tags = remainTags.ToList();
                    while (remainTags.Contains(waiting_for_move_agv.states.Last_Visited_Node))
                    {
                        _waiting_tags.Remove(waiting_for_move_agv.states.Last_Visited_Node);
                        this.OrderHandler.RunningTask.TrafficWaitingState.SetStatusWaitingConflictPointRelease(_waiting_tags);
                        logger.Trace($"Finish Traffic Control..waiting {string.Join(",", _waiting_tags)} release  >>> {waiting_for_move_agv.Name}(Current Tag={waiting_for_move_agv.states.Last_Visited_Node}) and order will continue...{this.agv.main_state}");
                        Thread.Sleep(1000);
                    }
                    this.OrderHandler.RunningTask.TrafficWaitingState.SetStatusNoWaiting();
                }
            });
        }

        public void AGVNotWaitingYouNotify(IAGV agv)
        {
            WaitingForYieldedAGVList.Remove(agv);
            this.OrderHandler.RunningTask.WaitingForAGV = WaitingForYieldedAGVList;
        }
        public void HandleDestineStartChangeEvent(object? sender, int stationTag)
        {
            bool isChargerChange = (sender as DestineChangeBase).GetType() == typeof(ChargeStationChanger);
            if (isChargerChange)
            {
                previousNoUsableChargerTag = stationTag;
            }
        }
    }
}
