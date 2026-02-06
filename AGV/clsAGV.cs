using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.AGVDispatch.Model;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Availability;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.DATABASE.Helpers;
using AGVSystemCommonNet6.Equipment.AGV;
using AGVSystemCommonNet6.Exceptions;
using AGVSystemCommonNet6.GPMRosMessageNet.Messages;
using AGVSystemCommonNet6.HttpTools;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using AGVSystemCommonNet6.MAP.YunTech;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.VMS;
using AGVSystemCommonNet6.Notify;
using AGVSystemCommonNet6.StopRegion;
using AGVSystemCommonNet6.Utilis;
using AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM;
using EquipmentManagment.MainEquipment;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using NLog;
using Polly;
using RosSharp.RosBridgeClient.MessageTypes.Std;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using VMSystem.AGV.TaskDispatch;
using VMSystem.AGV.TaskDispatch.OrderHandler;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Dispatch.Regions;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;
using WebSocketSharp;
using static AGVSystemCommonNet6.clsEnums;
using static AGVSystemCommonNet6.MAP.MapPoint;
using static AGVSystemCommonNet6.Microservices.MCS.MCSCIMService;
using static VMSystem.AGV.clsGPMInspectionAGV;

namespace VMSystem.AGV
{
    public class clsAGV : IAGV
    {
        static List<int> ignoreAlCodes = new List<int>() { 1110, 1120, 1130, 1140 };
        static List<int> agvNearLaserTriggeringAlarmCodes = new List<int>() {
            (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.FrontProtection_Area3,
            (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.BackProtection_Area3,
            (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.RightProtection_Area3,
            (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.LeftProtection_Area3,
        };

        public NLog.Logger logger { get; set; }
        public TaskExecuteHelper TaskExecuter { get; set; }
        public clsAGVSimulation AgvSimulation { get; set; } = new clsAGVSimulation();

        private DeepCharger? deepCharger;

        private readonly AGVSDbContext dbContext;

        private static SemaphoreSlim DBPassInfoTablelockSemaphoreSlim = new SemaphoreSlim(1, 1);

        public Stopwatch NearLaserTriggeringStopWatch { get; set; } = new Stopwatch();

        private string agvDownNotificationKey = "";
        private string agvNearLaserObsDetectingNotificationKey = "";

        public clsAGV()
        {

        }
        public clsAGV(string name, clsAGVOptions options, AGVSDbContext aGVSDbContext)
        {
            this.options = options;
            this.options.OnTransferingCargoContentStateChanged += Options_OnTransferingCargoContentStateChanged;
            dbContext = aGVSDbContext;
            IsStatusSyncFromThirdPartySystem = AGVSConfigulator.SysConfigs.kgsWebAGVSysConfig.BaseOnKGSWebAGVSystem;
            Name = name;
            TaskExecuter = new TaskExecuteHelper(this);
            logger = LogManager.GetLogger($"AGVLog/{name}");
            logger.Info($"AGV {name} Create. MODEL={model} ");
            NavigationState.logger = logger;
            NavigationState.Vehicle = this;
            NavigationState.OnStartWaitConflicSolve += NavigationState_OnStartWaitConflicSolve;
            NavigationState.OnEndWaitConflicSolve += NavigationState_OnEndWaitConflicSolve;
            //重置座標
            states.Last_Visited_Node = options.InitTag;
            MapPoint previousPt = StaMap.GetPointByTagNumber(options.InitTag);
            states.Coordination = new clsCoordination(previousPt.X, previousPt.Y, previousPt.Direction);
            states.AppVersion = options.AppVersion;
            states.AvailableDiskSpace = options.AvailableDiskSpace;
            states.Electric_Volume = new double[2] { options.BatteryLevel1, options.BatteryLevel2 };
            this.states = states;
            deepCharger = new DeepCharger(this);
            if (options.Simulation)
            {
                online_state = ONLINE_STATE.ONLINE;
                TagSetup();
            }
            Task.Run(() => HandleAlarmCodesReported());
            StaMap.OnDefaultMapChanged += HandleMapChanged;
        }

        private void HandleMapChanged(object? sender, Map e)
        {
            previousMapPoint = StaMap.GetPointByTagNumber(states.Last_Visited_Node);
            if (online_state == ONLINE_STATE.ONLINE)
            {
                TryRegistCurrentPtSubRegistPointsAsync();
            }
        }

        private void Options_OnTransferingCargoContentStateChanged(object? sender, EquipmentManagment.MainEquipment.clsEQ.RACK_CONTENT_STATE e)
        {
            //TODO Update DB

            Task.Run(async () =>
            {
                try
                {
                    var agvState = await dbContext.AgvStates.FirstOrDefaultAsync(v => v.AGV_Name == this.Name);
                    if (agvState != null)
                    {
                        agvState.TransferingCargoContentState = e;
                        dbContext.Entry(agvState).State = EntityState.Modified;
                        int changed = await dbContext.SaveChangesAsync();
                        if (changed > 0)
                        {
                            logger.Info($"{this.Name} 貨物類型寫入資料庫完成[{e.ToString()}({(int)e})]");
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.Error(ex);
                }
            });
        }
        SemaphoreSlim alarmHandleSemaphoreSlim = new SemaphoreSlim(1, 1);
        private async Task HandleAlarmCodesReported()
        {
            while (true)
            {
                await Task.Delay(100);
                try
                {
                    await alarmHandleSemaphoreSlim.WaitAsync();
                    int[] currentAlarmIDList = AlarmCodes.Where(al => al.Alarm_ID != 0).Select(alarm => alarm.Alarm_ID).ToArray();

                    bool anyNearLaserTriggering = currentAlarmIDList.Any(al => agvNearLaserTriggeringAlarmCodes.Contains(al));

                    if (online_state == ONLINE_STATE.ONLINE && anyNearLaserTriggering)
                    {
                        if (string.IsNullOrEmpty(agvNearLaserObsDetectingNotificationKey))
                            agvNearLaserObsDetectingNotificationKey = await this.SendNotification("因障礙物偵測停止中!", title: "障礙物偵測", type: "error");
                        NearLaserTriggeringStopWatch.Start();
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(agvNearLaserObsDetectingNotificationKey))
                        {
                            this.CloseNotification(agvNearLaserObsDetectingNotificationKey);
                            agvNearLaserObsDetectingNotificationKey = string.Empty;
                        }
                        NearLaserTriggeringStopWatch.Reset();
                    }

                    int[] _previousAlarmCodes = previousAlarmCodes.Select(alarm => alarm.AlarmCode).ToArray();

                    var newAlarmodes = currentAlarmIDList.Where(id => !_previousAlarmCodes.Contains(id)).ToList();
                    var checkedAlarmCodes = _previousAlarmCodes.Where(id => !currentAlarmIDList.Contains(id)).ToList();
                    List<Task> alarmOpterationsList = new List<Task>();

                    if (newAlarmodes.Any())
                    {

                        foreach (var alarCode in newAlarmodes)
                        {

                            var alarm = AlarmCodes.FirstOrDefault(al => al.Alarm_ID == alarCode);
                            if (alarm == null)
                                continue;
                            var alarmDto = new clsAlarmDto
                            {
                                AlarmCode = alarm.Alarm_ID,
                                Level = alarm.Alarm_Level == 1 ? ALARM_LEVEL.ALARM : ALARM_LEVEL.WARNING,
                                Description_En = alarm.Alarm_Description_EN,
                                Description_Zh = alarm.Alarm_Description,
                                Equipment_Name = Name,
                                Checked = false,
                                OccurLocation = currentMapPoint.Name,
                                Time = DateTime.Now,
                                Task_Name = taskDispatchModule.ExecutingTaskName,
                                Source = ALARM_SOURCE.EQP,

                            };
                            alarmOpterationsList.Add(Task.Run(async () =>
                            {
                                if (!ignoreAlCodes.Contains(alarmDto.AlarmCode))
                                    await AlarmManagerCenter.AddAlarmAsync(alarmDto);
                                previousAlarmCodes.Add(alarmDto);
                                OnAGVAlarmAdded?.Invoke(this, alarm);
                            }));
                        }

                    }
                    if (checkedAlarmCodes.Any())
                    {
                        foreach (var alarCode in checkedAlarmCodes)
                        {
                            var alarm = previousAlarmCodes.FirstOrDefault(al => al.AlarmCode == alarCode);
                            if (alarm != null)
                                alarmOpterationsList.Add(Task.Run(async () =>
                                {
                                    await AlarmManagerCenter.SetAlarmCheckedAsync(Name, alarm.AlarmCode);
                                    previousAlarmCodes.RemoveAll(al => al.AlarmCode == alarCode);
                                }));
                        }
                    }

                    if (alarmOpterationsList.Any())
                    {
                        Task.WaitAll(alarmOpterationsList.ToArray());
                    }

                }
                catch (Exception ex)
                {
                    logger.Error(ex);
                }
                finally
                {
                    alarmHandleSemaphoreSlim.Release();
                }
            }
        }

        /// <summary>
        /// 判斷AGV是否因為障礙物停車超過10秒
        /// </summary>
        /// <param name="agv"></param>
        /// <returns></returns>
        public bool IsStopByObstcleForALongTime()
        {
            if (NearLaserTriggeringStopWatch == null)
                return false;
            if (!NearLaserTriggeringStopWatch.IsRunning)
                return false;
            return Debugger.IsAttached ? NearLaserTriggeringStopWatch.Elapsed.TotalSeconds > 30 :
                                            NearLaserTriggeringStopWatch.Elapsed > TimeSpan.FromMinutes(3);
        }

        private void TagSetup()
        {
            Task.Run(async () =>
            {
                await Task.Delay(1000);
                AgvSimulation.SetTag(options.InitTag);
            });
        }

        public VehicleNavigationState NavigationState { get; set; } = new VehicleNavigationState();
        public virtual clsEnums.VMS_GROUP VMSGroup { get; set; } = clsEnums.VMS_GROUP.GPM_FORK;
        public int AgvID { get; set; } = 0;
        public bool simulationMode => options.Simulation;
        public string Name { get; set; }
        public virtual AGV_TYPE model { get; set; } = AGV_TYPE.FORK;
        private bool _connected = false;
        public DateTime lastTimeAliveCheckTime = DateTime.MinValue;

        public event EventHandler<(int newTag, int oldTag)> OnMapPointChanged;
        public static event EventHandler<(IAGV agv, double currentMileage)> OnMileageChanged;
        public event EventHandler<string> OnTaskCancel;
        public event EventHandler OnAGVStatusDown;
        public event EventHandler<AGVSystemCommonNet6.AGVDispatch.Model.clsAlarmCode> OnAGVAlarmAdded;

        public IAGV.BATTERY_STATUS batteryStatus
        {
            get
            {
                var volumes = states.Electric_Volume;
                if (volumes == null || volumes.Length == 0)
                    return IAGV.BATTERY_STATUS.UNKNOWN;

                if (deepCharger.GetIsDeepCharging())
                    return IAGV.BATTERY_STATUS.DEEPCHARGING;

                double avgVolume = volumes.Average();
                if (avgVolume < options.BatteryOptions.LowLevel)
                    return IAGV.BATTERY_STATUS.LOW;
                else if (avgVolume > options.BatteryOptions.HightLevel)
                    return IAGV.BATTERY_STATUS.HIGH;
                else
                {
                    if (avgVolume < options.BatteryOptions.MiddleLevel)
                        return IAGV.BATTERY_STATUS.MIDDLE_LOW;
                    else
                        return IAGV.BATTERY_STATUS.MIDDLE_HIGH;
                }
            }
        }

        public AvailabilityHelper availabilityHelper { get; private set; }
        public StopRegionHelper StopRegionHelper { get; private set; }
        private clsRunningStatus _states = new clsRunningStatus() { Odometry = -1 };
        private clsPointPassInfo tagPointStayInfo = new clsPointPassInfo();
        private DateTime lastNavigationRemainUpdateTime = DateTime.MinValue;
        public clsRunningStatus states
        {
            get => _states;
            set
            {
                if (currentMapPoint.TagNumber != value.Last_Visited_Node)
                {

                    StorePointStayInfo(value.Last_Visited_Node, currentMapPoint.TagNumber);

                    MapRegion previousRegion = currentMapPoint.GetRegion();

                    currentMapPoint = StaMap.GetPointByTagNumber(value.Last_Visited_Node);

                    MapRegion currentRegion = currentMapPoint.GetRegion();

                    //if (currentRegion.Name == NavigationState.RegionControlState.NextToGoRegion.Name) //抵達預計前往的區域
                    //{
                    //    NavigationState.RegionControlState.NextToGoRegion = new MapRegion();
                    //}
                }

                if (value.Odometry != _states.Odometry)
                {
                    OnMileageChanged?.Invoke(this, (this, value.Odometry));
                }
                Task.Run(async () =>
                {
                    try
                    {
                        await alarmHandleSemaphoreSlim.WaitAsync();
                        AlarmCodes = value.Alarm_Code;
                    }
                    finally
                    {
                        alarmHandleSemaphoreSlim.Release();
                    }
                });
                main_state = value.AGV_Status;
                //在非運轉中或離線狀態移除卡匣判斷
                if (_states.CSTID.AnyIDExist() && !value.CSTID.AnyIDExist() && main_state != MAIN_STATUS.RUN)
                {
                    MCSCIMService.CarrierRemoveCompletedReport(new MCSCIMService.CarrierRemoveBody { CarrierID = _states.CSTID.FirstOrDefault(), CarrierLoc = options.AGV_ID, CarrierZoneName = "", HandoffType = 1 });
                    ClearAGVTransferingCstState();
                }

                _states = value;
                if (deepCharger != null)
                    deepCharger.DeepChargeRequesting = IsDeepChargeRequired();
                if (taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING && (DateTime.Now - lastNavigationRemainUpdateTime).TotalSeconds > 1)
                {
                    NavigationState.UpdateRemainNavigationDistance();
                    lastNavigationRemainUpdateTime = DateTime.Now;
                }

                //若 AGV當機，但位置變更->通常都是作業員在推車子移動，為了避免作業員把車推至其他點位後但未做初始化
                if (main_state == MAIN_STATUS.DOWN)
                    NavigationState.ResetNavigationPoints();


            }
        }

        private void NavigationState_OnEndWaitConflicSolve(object? sender, EventArgs e)
        {
            Task.Factory.StartNew(async () =>
            {
                bool waitDone = await DBPassInfoTablelockSemaphoreSlim.WaitAsync(TimeSpan.FromSeconds(1));
                if (!waitDone)
                    return;
                try
                {
                    tagPointStayInfo.EndWaitTrafficSolveTime = DateTime.Now;
                    dbContext.Entry(tagPointStayInfo).State = EntityState.Modified;
                    await dbContext.SaveChangesAsync();
                }
                catch (Exception)
                {
                    throw;
                }
                finally
                {
                    DBPassInfoTablelockSemaphoreSlim.Release();
                }

            });
        }

        private void NavigationState_OnStartWaitConflicSolve(object? sender, EventArgs e)
        {

            Task.Factory.StartNew(async () =>
            {
                bool waitDone = await DBPassInfoTablelockSemaphoreSlim.WaitAsync(TimeSpan.FromSeconds(1));
                if (!waitDone)
                    return;
                try
                {
                    if (tagPointStayInfo.StartWaitTrafficSolveTime != DateTime.MinValue)
                        return;
                    tagPointStayInfo.StartWaitTrafficSolveTime = DateTime.Now;
                    dbContext.Entry(tagPointStayInfo).State = EntityState.Modified;
                    await dbContext.SaveChangesAsync();
                }
                catch (Exception)
                {
                    throw;
                }
                finally
                {
                    DBPassInfoTablelockSemaphoreSlim.Release();
                }

            });


        }
        private Task StorePointStayInfo(int currentTag, int previousTag)
        {
            return Task.Run(async () =>
            {
                bool waitDone = await DBPassInfoTablelockSemaphoreSlim.WaitAsync(TimeSpan.FromSeconds(1));
                if (!waitDone)
                    return;
                try
                {
                    bool isExecutingOrder = taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;
                    var currentOrderStage = isExecutingOrder ? this.CurrentRunningTask().Stage : VehicleMovementStage.Not_Start_Yet;
                    //leave previous
                    if (tagPointStayInfo.Tag != 0)
                    {
                        DateTime time = DateTime.Now;
                        tagPointStayInfo.StageWhenLeaving = (int)currentOrderStage;
                        tagPointStayInfo.LeaveTime = time;
                        tagPointStayInfo.Duration = (tagPointStayInfo.LeaveTime - tagPointStayInfo.Time).TotalSeconds;
                        dbContext.Entry(tagPointStayInfo).State = EntityState.Modified;
                        await dbContext.SaveChangesAsync();

                    }
                    tagPointStayInfo = new clsPointPassInfo();
                    tagPointStayInfo.Tag = currentTag;
                    tagPointStayInfo.DataKey = $"{DateTime.Now.ToString("yyyyMMddHHmmssffff")}_{tagPointStayInfo.Tag}";
                    tagPointStayInfo.AGVName = Name;
                    tagPointStayInfo.TaskName = isExecutingOrder ? taskDispatchModule.OrderHandler.OrderData.TaskName : "";
                    tagPointStayInfo.Time = DateTime.Now;
                    tagPointStayInfo.StageWhenReach = (int)currentOrderStage;
                    tagPointStayInfo.StartWaitTrafficSolveTime = DateTime.MinValue;
                    tagPointStayInfo.EndWaitTrafficSolveTime = DateTime.MinValue;
                    dbContext.PointPassTime.Add(tagPointStayInfo);
                    await dbContext.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    logger.Error("StorePointStayInfo Fail", ex);
                }
                finally
                {
                    DBPassInfoTablelockSemaphoreSlim.Release();
                }

            });
        }

        public Map map { get; set; }

        public IAGVTaskDispather taskDispatchModule { get; set; } = new clsAGVTaskDisaptchModule();
        public clsAGVOptions options { get; set; }

        public bool IsStatusSyncFromThirdPartySystem { get; set; } = false;
        private bool _pingSuccess = true;
        public bool pingSuccess
        {
            get => _pingSuccess;
            set
            {
                if (_pingSuccess != value)
                {
                    _pingSuccess = value;
                    if (!value)
                    {
                        logger.Warn($"Ping Fail({options.IP})");
                        string location = currentMapPoint == null ? states.Last_Visited_Node + "" : currentMapPoint.Name;
                        AlarmManagerCenter.AddAlarmAsync(ALARMS.VMSDisconnectwithVehicle, Equipment_Name: Name, location: location, level: ALARM_LEVEL.WARNING);
                    }
                    else
                    {
                        AlarmManagerCenter.SetAlarmCheckedAsync(Name, ALARMS.VMSDisconnectwithVehicle, "SystemAuto");
                    }
                }
            }
        }
        private clsAlarmDto _lastDisconnectAlarmDto;
        private DateTime _lastDisconnectAddedTime = DateTime.MinValue;

        public bool connected
        {
            get => _connected;
            set
            {
                if (value)
                {
                    lastTimeAliveCheckTime = DateTime.Now;
                    _lastDisconnectAddedTime = DateTime.MinValue;
                    if (_lastDisconnectAlarmDto != null)
                    {
                        _lastDisconnectAlarmDto = null;
                        AlarmManagerCenter.SetAlarmCheckedAsync(this.Name, ALARMS.VMSDisconnectwithVehicle, "Automation");
                    }

                }

                if (!value && (taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING || main_state == MAIN_STATUS.RUN))
                {
                    if (_lastDisconnectAlarmDto == null && (DateTime.Now - _lastDisconnectAddedTime).TotalSeconds > 5)
                    {
                        _lastDisconnectAddedTime = DateTime.Now;
                        AlarmManagerCenter.AddAlarmAsync(ALARMS.VMSDisconnectwithVehicle, level: ALARM_LEVEL.WARNING, Equipment_Name: this.Name, location: currentMapPoint.Graph.Display).ContinueWith(t =>
                        {
                            _lastDisconnectAlarmDto = t.Result;
                        });
                    }
                    return;
                }

                if (_connected != value)
                {
                    _connected = value;
                }
            }
        }


        public ONLINE_STATE online_mode_req { get; set; } = ONLINE_STATE.OFFLINE;

        public clsEnums.ONLINE_STATE _online_state;

        public virtual clsEnums.ONLINE_STATE online_state
        {
            get => _online_state;
            set
            {
                if (_online_state != value)
                {
                    _online_state = value;
                    NavigationState.StateReset();
                    if (value == ONLINE_STATE.ONLINE)
                    {
                        //TryRestoreOccupiedRackColumn();
                        taskDispatchModule.OrderHandler.RunningTask = new MoveToDestineTask();
                        TryRegistCurrentPtSubRegistPointsAsync();
                    }
                    else
                    {
                        taskDispatchModule.AbortAutoChargeDelayWait();
                        StaMap.UnRegistPointsOfAGVRegisted(this, true);
                        //TryDisableOccupiedRackColumn();
                    }
                    //taskDispatchModule.AsyncTaskQueueFromDatabase();
                    if (main_state == clsEnums.MAIN_STATUS.IDLE)
                    {
                        availabilityHelper.ResetIDLEStartTime();
                    }
                }
            }
        }

        private async Task TryRegistCurrentPtSubRegistPointsAsync()
        {
            try
            {
                if (currentMapPoint.StationType != STATION_TYPE.Normal)
                    return;

                foreach (var item in currentMapPoint.GetRegistPoints())
                    StaMap.RegistPoint(this.Name, item, out string msg);
            }
            catch (Exception ex)
            {
                logger.Error(ex);
            }
        }

        public clsEnums.MAIN_STATUS _main_state = MAIN_STATUS.Unknown;

        private Debouncer _StopDeepChargeDebouncer = new Debouncer();

        public clsEnums.MAIN_STATUS main_state
        {
            get => _main_state;
            set
            {
                if (value == _main_state)
                    return;

                var old = _main_state;   // ⭐ 關鍵：保留舊狀態
                _main_state = value;

                if (old == MAIN_STATUS.Charging && value != MAIN_STATUS.Charging)
                    _StopDeepChargeDebouncer.Debounce(() => StopDeepCharge(true), 1000);

                if (old == MAIN_STATUS.DOWN && value == MAIN_STATUS.IDLE)
                    NavigationState.ResetNavigationPoints();

                if (value == MAIN_STATUS.DOWN)
                {
                    _ = Task.Run(async () =>
                    {
                        taskDispatchModule.AbortAutoChargeDelayWait();
                        agvDownNotificationKey = await this.SendNotification("Down!", "狀態異常");
                    });
                    _ = Task.Run(() =>
                    {
                        OnAGVStatusDown?.Invoke(this, EventArgs.Empty);
                    });
                }
                else if (old == MAIN_STATUS.DOWN)
                {
                    this.CloseNotification(agvDownNotificationKey);
                }

                availabilityHelper?.UpdateAGVMainState(value);
                StopRegionHelper?.UpdateStopRegionData(value, states.Last_Visited_Node.ToString());
            }


            //set
            //{
            //    if (value != _main_state)
            //    {
            //        _main_state = value;

            //        if (value != MAIN_STATUS.Charging && _main_state == MAIN_STATUS.Charging)
            //            _StopDeepChargeDebouncer.Debounce(() => StopDeepCharge(true), 1000);

            //        if (value == MAIN_STATUS.IDLE && _main_state == MAIN_STATUS.DOWN)
            //            NavigationState.ResetNavigationPoints();

            //        if (value == MAIN_STATUS.DOWN)
            //        {
            //            //TryDisableOccupiedRackColumn();
            //            Task.Factory.StartNew(async () =>
            //            {
            //                agvDownNotificationKey = await this.SendNotification("Down!", "狀態異常");
            //            });
            //            OnAGVStatusDown?.Invoke(this, EventArgs.Empty);
            //        }
            //        else
            //        {
            //            this.CloseNotification(agvDownNotificationKey);
            //        }
            //        availabilityHelper?.UpdateAGVMainState(value);
            //        StopRegionHelper?.UpdateStopRegionData(value, states.Last_Visited_Node.ToString());
            //    }
            //}
        }

        private List<MapPoint> noUnregistTempertoryPtList = new List<MapPoint>();
        public MapPoint previousMapPoint { get; private set; } = new MapPoint("", -1);

        private HashSet<MapPoint> _unregistTempertoryPtQueue = new HashSet<MapPoint>();

        public MapPoint currentMapPoint
        {
            get => previousMapPoint;
            set
            {
                try
                {
                    IAGV _thisAGV = this;
                    var currentCircleArea = value.GetCircleArea(ref _thisAGV);
                    if (previousMapPoint.TagNumber != value.TagNumber)
                    {
                        NavigationState.CurrentMapPoint = value;

                        OnMapPointChanged?.Invoke(this, (value.TagNumber, previousMapPoint.TagNumber));
                        int previousTag = (int)(previousMapPoint?.TagNumber);
                        logger.Info($"[{Name}]-Tag Location Change to {value.TagNumber} (Previous : {previousTag})");
                        if (value.IsEquipment)
                        {
                            StaMap.RegistPoint(Name, value, out string _Registerrmsg);
                            previousMapPoint = value;
                            return;
                        }
                        if (previousMapPoint != null)
                        {
                            UnRegistPointProcess(value.Clone(), previousMapPoint.Clone());

                        }

                        StaMap.RegistPoint(Name, value, out string Registerrmsg);

                        TrafficControl.PartsAGVSHelper.RegistStationRequestToAGVS(new List<string>() { value.Graph.Display }, CancellationToken.None);
                        OnMapPointChanged?.Invoke(this, (value.TagNumber, previousMapPoint.TagNumber));
                        previousMapPoint = value;
                        previousMapPoint.Direction = this.states.Coordination.Theta;
                        _ = MCSCIMService.VehicleCoordinateChangedReport(AgvIDStr, value.X.ToString() + "", value.Y.ToString(), value.TagNumber);
                        RegionManager.UpdateRegion(this);
                    }
                }
                catch (Exception ex)
                {
                    throw ex;
                }

            }
        }
        private List<MapPath> closedPathByEntryWorkStation = new List<MapPath>();

        public List<clsAlarmDto> previousAlarmCodes = new List<clsAlarmDto>();

        public AGVSystemCommonNet6.AGVDispatch.Model.clsAlarmCode[] AlarmCodes = new AGVSystemCommonNet6.AGVDispatch.Model.clsAlarmCode[0];


        private async Task UnRegistPointProcess(MapPoint currentPt, MapPoint previusPt)
        {  //新的點的註冊點

            List<MapPoint> stillShouldBeRegitedcandidates = new List<MapPoint>();
            List<MapPoint> registedByNewPoint = currentPt.GetRegistPoints();

            stillShouldBeRegitedcandidates.AddRange(registedByNewPoint);
            stillShouldBeRegitedcandidates.AddRange(NavigationState.NextNavigtionPoints.SelectMany(pt => pt.GetRegistPoints()).ToList());
            try
            {
                bool isPreviousPtRegistedStill = stillShouldBeRegitedcandidates.Any(pt => pt.TagNumber == previusPt.TagNumber);
                if (isPreviousPtRegistedStill)
                    _unregistTempertoryPtQueue.Add(previousMapPoint);
                else
                {
                    await StaMap.UnRegistPoint(Name, previusPt.TagNumber);
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex);
            }
            finally
            {
                var toRemovePts = _unregistTempertoryPtQueue.Where(pt => !stillShouldBeRegitedcandidates.Any(p => p.TagNumber == pt.TagNumber)).ToList();
                foreach (var item in toRemovePts)
                {
                    _unregistTempertoryPtQueue.Remove(item);
                    (bool success, string message) = await StaMap.UnRegistPoint(Name, item.TagNumber);
                    if (!success)
                    {

                    }
                }
            }
        }
        public HttpHelper AGVHttp { get; set; }

        private bool _IsTrafficTaskExecuting = false;


        public bool IsTrafficTaskExecuting
        {
            get => _IsTrafficTaskExecuting;
            set
            {
                _IsTrafficTaskExecuting = value;
                IsTrafficTaskFinish = !value;
            }
        }
        public bool IsTrafficTaskFinish { get; set; } = false;
        public clsAGVSTcpServer.clsAGVSTcpClientHandler? TcpClientHandler { get; set; }
        public bool IsSolvingTrafficInterLock { get; set; } = false;

        public MapPoint[] PlanningNavigationMapPoints
        {
            get
            {
                clsMapPoint[] _taskTrajectory = taskDispatchModule.OrderHandler.RunningTask.TaskDonwloadToAGV.Trajectory;
                if (_taskTrajectory.Count() == 0)
                    return new MapPoint[0];
                else
                {

                    var tags = _taskTrajectory.Select(pt => pt.Point_ID).ToList();
                    //var _agv_current_tag = currentMapPoint.TagNumber;
                    //var _agv_loc_index = tags.IndexOf(_agv_current_tag);
                    //var _remainTags = tags.Where(tag => tags.IndexOf(tag) >= _agv_loc_index).ToList();
                    //var mapPoints = StaMap.Map.Points.Values;
                    MapPoint[] _remain_points = tags.Select(tag => StaMap.GetPointByTagNumber(tag)).ToArray();
                    return _remain_points;
                }
            }
        }
        public MapCircleArea AGVRotaionGeometry
        {
            get
            {
                return new MapCircleArea((float)(options.VehicleLength / 100f), (float)(options.VehicleWidth / 100f), new System.Drawing.PointF((float)currentMapPoint.X, (float)currentMapPoint.Y));
            }
        }

        public MapRectangle AGVRealTimeGeometery
        {
            get
            {
                return TrafficControl.Tools.CreateAGVRectangle(this);
            }
        }
        public MapRectangle AGVCurrentPointGeometery
        {
            get
            {
                double x = currentMapPoint.X;
                double y = currentMapPoint.Y;
                double theta = states.Coordination.Theta;
                double width = options.VehicleWidth / 100.0;
                double length = options.VehicleLength / 100.0;
                var rect = Tools.CreateRectangle(x, y, theta, width, length);
                rect.StartPoint = rect.EndPoint = currentMapPoint;
                return rect;
            }
        }
        public int currentFloor { get; set; } = 1;
        public string AgvIDStr => options.AGV_ID;

        public double moveWeight
        {
            get
            {
                //VehicleMovementStage.woatso
                VehicleMovementStage[] lowMoveWeightStatges = new[] { VehicleMovementStage.WorkingAtChargeStation,
                                                                      VehicleMovementStage.WorkingAtDestination,
                                                                      VehicleMovementStage.WorkingAtSource,
                                                                      VehicleMovementStage.ParkAtWorkStation,
                                                                      VehicleMovementStage.LeaveFrom_WorkStation,
                                                                      VehicleMovementStage.LeaveFrom_ChargeStation
                };


                double _weight = 1;
                bool isNotOnlineOrDown = main_state == MAIN_STATUS.DOWN || online_state == ONLINE_STATE.OFFLINE;
                bool isExecutingOrder = this.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;

                if (!isExecutingOrder || isNotOnlineOrDown)
                    return 0;


                ACTION_TYPE orderAction = this.taskDispatchModule.OrderHandler.OrderAction;
                bool isHighProrityOrder = this.IsExecutingSuperHighProrityOrderNow();

                VehicleMovementStage currentTaskStage = this.CurrentRunningTask().Stage;
                bool isWaitingForEnterPassRegion = NavigationState.RegionControlState.IsWaitingForEntryRegion;
                if (isWaitingForEnterPassRegion)
                    return 1;
                if (!isHighProrityOrder && lowMoveWeightStatges.Contains(currentTaskStage))
                {
                    return 1;
                }

                var orderStartTime = this.taskDispatchModule.OrderHandler.OrderData.StartTime;
                if (orderAction == ACTION_TYPE.Carry)
                {
                    var stage = this.CurrentRunningTask()?.Stage;
                    if (stage == VehicleMovementStage.Traveling_To_Source)
                        _weight += 6;
                    else if (stage == VehicleMovementStage.WorkingAtSource || stage == VehicleMovementStage.Traveling_To_Destine)
                        _weight += 7;
                    else
                        _weight += 5;
                }
                else if (orderAction == ACTION_TYPE.Load)
                    _weight += 4;
                else if (orderAction == ACTION_TYPE.Unload)
                    _weight += 3;
                else if (orderAction == ACTION_TYPE.None)
                    _weight += 2;
                else if (orderAction == ACTION_TYPE.Charge)
                    _weight += 1;

                if (states.Cargo_Status == 1)
                    _weight *= 1.2;

                if (isHighProrityOrder)
                    _weight *= 1.3;

                _weight *= (double)currentMapPoint.PriorityOfTask;

                if (currentMapPoint.SpinMode == 1 || NavigationState.AvoidActionState.AvoidFailFlag)
                    _weight *= 40000;

                return _weight;
            }
        }

        public async Task Run()
        {
            availabilityHelper = new AvailabilityHelper(Name);
            StopRegionHelper = new StopRegionHelper(Name);
            RestoreStatesFromDatabase();
            CreateTaskDispatchModuleInstance();
            AliveCheck();
            Console.WriteLine($"[{Name}] Alive Check Process Start");
            PingCheck();
            Console.WriteLine($"[{Name}] Ping Process Start");

            if (options.Simulation)
            {
                AgvSimulation = new clsAGVSimulationV2((clsAGVTaskDisaptchModule)taskDispatchModule);
                AgvSimulation.StartSimulation();
                Console.WriteLine($"[{Name}] Simulation Start");
            }


            AGVHttp = new HttpHelper($"http://{options.IP}:{options.Port}");
            logger.Trace($"IAGV-{Name} Created, [vehicle length={options.VehicleLength} cm]");

            taskDispatchModule.Run();

            if (!IsStatusSyncFromThirdPartySystem)
                RaiseOffLineRequestWhenSystemStartAsync();
        }

        private void RaiseOffLineRequestWhenSystemStartAsync()
        {
            Task.Run(async () =>
            {
                while (!AGVOfflineFromAGVS(out string msg))
                {
                    await Task.Delay(1000);
                }
            });
        }

        protected virtual void CreateTaskDispatchModuleInstance()
        {
            taskDispatchModule = new clsAGVTaskDisaptchModule(this);
        }

        public async Task<bool> PingServer()
        {
            using Ping pingSender = new Ping();
            // 設定要 ping 的主機或 IP
            string address = options.IP;
            try
            {  // 創建PingOptions對象，並設置相關屬性
                PingOptions options = new PingOptions
                {
                    Ttl = 128,                // 生存時間，可以根據需求設置
                    DontFragment = false      // 是否允許分段，設為true表示不分段
                };

                PingReply reply = await pingSender.SendPingAsync(address, 3000, new byte[32], options);
                bool ping_success = reply.Status == IPStatus.Success;
                return ping_success;
            }
            catch (PingException ex)
            {
                Console.WriteLine($"Ping Error: {ex.Message}");
                return false;
            }
        }

        private async Task PingCheck()
        {
            while (true)
            {
                pingSuccess = await PingServer();
                await Task.Delay(1000);
            }
        }
        protected virtual int aliveCheckIntervalSec { get; set; } = 20;
        /// <summary>
        /// Alive Check Process for AGV Connection Status Check 
        /// </summary>
        private void AliveCheck()
        {
            Task.Run(async () =>
            {
                while (true)
                {
                    await Task.Delay(1);
                    try
                    {
                        if (simulationMode)
                        {
                            if (AgvSimulation.DiconnectSimulation)
                                connected = false;
                            else
                                connected = true;
                            continue;
                        }
                        if ((DateTime.Now - lastTimeAliveCheckTime).TotalSeconds > (Debugger.IsAttached ? 5 : aliveCheckIntervalSec))
                        {
                            connected = false;
                        }
                    }
                    catch (Exception ex)
                    {

                    }
                }
            });
        }
        public async Task PublishTrafficDynamicData(clsDynamicTrafficState data)
        {
            try
            {
                if (options.Protocol == clsAGVOptions.PROTOCOL.RESTFulAPI)
                {
                    await AGVHttp.PostAsync<clsDynamicTrafficState, object>($"/api/TrafficState/DynamicTrafficState", data);
                }
            }
            catch (Exception ex)
            {
                logger.Fatal($"發送多車動態資訊至AGV- {Name} 失敗", ex);
            }

        }
        /// <summary>
        /// IDLE 一段時間後下發停車任務
        /// </summary>
        private void AutoParkWorker()
        {
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    Thread.Sleep(1000);

                    if (online_state == clsEnums.ONLINE_STATE.OFFLINE || SystemModes.RunMode != AGVSystemCommonNet6.AGVDispatch.RunMode.RUN_MODE.RUN)
                        continue;

                    if (states.Cargo_Status == 1)
                        continue;

                    if (currentMapPoint.IsParking)
                        continue;

                    if (availabilityHelper.IDLING_TIME > 30)
                    {
                        logger.Warn($"{Name} IDLE時間超過設定秒數");
                        var taskData = new clsTaskDto
                        {
                            Action = ACTION_TYPE.Park,
                            Carrier_ID = " ",
                            TaskName = $"*park-{DateTime.Now.ToString("yyyyMMddHHmmssfff")}",
                            DesignatedAGVName = Name,
                            DispatcherName = "VMS",
                            State = TASK_RUN_STATUS.WAIT
                        };

                        TaskDatabaseHelper DatabaseHelper = new TaskDatabaseHelper();
                        DatabaseHelper.Add(taskData);
                        availabilityHelper.ResetIDLEStartTime();

                    }
                }
            });
        }

        private async Task<clsEnums.ONLINE_STATE> GetOnlineState()
        {
            var state_code = await AGVHttp.GetAsync<int>($"/api/AGV/OnlineState");
            return state_code == 1 ? clsEnums.ONLINE_STATE.ONLINE : clsEnums.ONLINE_STATE.OFFLINE;
        }

        public (bool succsss, int resultCode) AGVOnlineFromAGVS(out string message)
        {
            message = string.Empty;
            if (!CheckAGVStateToOnline(IsAGVRaiseRequest: false, out message))
            {
                online_mode_req = ONLINE_STATE.OFFLINE;
                return (false, 1);
            }

            online_mode_req = ONLINE_STATE.ONLINE;

            if (options.Simulation)
            {
                (bool success, int resultCode) = this.AgvSimulation.VMSOnline(out message);
                online_state = success ? clsEnums.ONLINE_STATE.ONLINE : ONLINE_STATE.OFFLINE;
                return (success, resultCode);
            }

            if (IsStatusSyncFromThirdPartySystem)
            {
                KGSWebAGVSystemAPI.Vehicle.AGVAPI.ONLINE(AgvID + "");
                return (true, 0);
            }

            if (options.Protocol == clsAGVOptions.PROTOCOL.RESTFulAPI)
            {
                clsAPIRequestResult resDto = AGVHttp.GetAsync<clsAPIRequestResult>($"/api/AGV/agv_online").Result;
                if (!resDto.Success)
                {
                    online_mode_req = ONLINE_STATE.OFFLINE;
                    AddNewAlarm(ALARMS.GET_ONLINE_REQ_BUT_AGV_STATE_ERROR, ALARM_SOURCE.AGVS);
                }
                else
                    online_state = ONLINE_STATE.ONLINE;
                message = resDto.Message;

                return (resDto.Success, resDto.ReturnCode);
            }
            else
            {
                return (true, 0);
            }
        }

        public bool AGVOfflineFromAGVS(out string message)
        {
            message = string.Empty;

            if (IsStatusSyncFromThirdPartySystem)
            {
                KGSWebAGVSystemAPI.Vehicle.AGVAPI.OFFLINE(this.AgvID + "");
                return true;
            }

            //檢查AGV是否在執行任務中

            bool isAgvExecutingOrdering = main_state == MAIN_STATUS.RUN || taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING;

            if (isAgvExecutingOrdering)
            {
                message = $"{Name} 正在執行任務中無法請求下線";
                return false;
            }

            online_mode_req = ONLINE_STATE.OFFLINE;
            if (options.Simulation)
            {
                AgvSimulation.CancelTask();
                online_state = ONLINE_STATE.OFFLINE;
                states.AGV_Status = MAIN_STATUS.IDLE;


                return true;
            }

            if (options.Protocol == clsAGVOptions.PROTOCOL.RESTFulAPI && !options.Simulation)
            {
                var resDto = AGVHttp.GetAsync<clsAPIRequestResult>($"/api/AGV/agv_offline").Result;
                if (!resDto.Success)
                {
                    AddNewAlarm(ALARMS.GET_ONLINE_REQ_BUT_AGV_STATE_ERROR, ALARM_SOURCE.AGVS);
                }
                else
                    online_state = ONLINE_STATE.OFFLINE;
                message = resDto.Message;
                return resDto.Success;
            }
            else
            {
                online_mode_req = ONLINE_STATE.OFFLINE;
                return true;
            }
        }
        public bool AGVOfflineFromAGVTcpIpBase(out string message)
        {
            message = string.Empty;
            online_mode_req = online_state = clsEnums.ONLINE_STATE.OFFLINE;
            return true;
        }

        public bool AGVOnlineFromAGVTcpIpBase(out string message)
        {
            message = string.Empty;
            if (!CheckAGVStateToOnline(IsAGVRaiseRequest: true, out message))
            {
                online_mode_req = online_state = ONLINE_STATE.OFFLINE;
                return false;
            }
            else
            {
                online_mode_req = online_state = ONLINE_STATE.ONLINE;
                return true;
            }


        }
        private bool CheckAGVStateToOnline(bool IsAGVRaiseRequest, out string message)
        {
            message = string.Empty;
            if (!IsAGVRaiseRequest && !connected) //由派車系統發起上線請求才需要檢查連線狀態
            {
                message = AddNewAlarm(ALARMS.GET_ONLINE_REQ_BUT_AGV_DISCONNECT, ALARM_SOURCE.AGVS);
                return false;
            }
            var currentTag = states.Last_Visited_Node;

            if (!StaMap.CheckTagExistOnMap(currentTag))
            {
                AddNewAlarm(ALARMS.GET_ONLINE_REQ_BUT_AGV_LOCATION_IS_NOT_EXIST_ON_MAP, ALARM_SOURCE.AGVS);
                message = $"{Name}目前位置{currentTag}不存在於圖資，禁止上線";
                return false;
            }

            if (main_state != clsEnums.MAIN_STATUS.IDLE && main_state != clsEnums.MAIN_STATUS.Charging)
            {
                AddNewAlarm(ALARMS.GET_ONLINE_REQ_BUT_AGV_STATE_ERROR, ALARM_SOURCE.AGVS);
                message = $"AGV當前狀態禁止上線({main_state})";
                return false;
            }
            return true;
        }
        public string AddNewAlarm(ALARMS alarm_enum, ALARM_SOURCE source = ALARM_SOURCE.EQP, ALARM_LEVEL Level = ALARM_LEVEL.WARNING)
        {
            AGVSystemCommonNet6.Alarm.clsAlarmCode alarm = AlarmManagerCenter.GetAlarmCode(alarm_enum);
            clsAlarmDto alarmSave = new clsAlarmDto()
            {
                Time = DateTime.Now,
                AlarmCode = (int)alarm.AlarmCode,
                Description_En = alarm.Description_En,
                Description_Zh = alarm.Description_Zh,
                Equipment_Name = Name,
                Level = Level,
                Source = source,

            };
            AlarmManagerCenter.AddAlarmAsync(alarmSave);
            return alarmSave.Description_Zh;
        }

        /// <summary>
        /// 計算導航到目的地的成本花費
        /// </summary>
        /// <param name="map"></param>
        /// <param name="toTag"></param>
        /// <returns></returns>
        public int CalculatePathCost(Map map, object toTag)
        {
            int _toTag = int.Parse(toTag.ToString());
            PathFinder pathFinder = new PathFinder();
            PathFinder.clsPathInfo path_plan_info = pathFinder.FindShortestPathByTagNumber(map, states.Last_Visited_Node, _toTag);
            return (int)Math.Round(path_plan_info.total_travel_distance);
        }

        public void CheckAGVStatesBeforeDispatchTask(ACTION_TYPE action, MapPoint DestinePoint)
        {
            bool IsCheckAGVCargoStatus = TrafficControlCenter.TrafficControlParameters.Basic.CheckAGVCargoStatusWhenLDULDAction;
            if (action == ACTION_TYPE.None && currentMapPoint.StationType != STATION_TYPE.Normal)
            {
                throw new IlleagalTaskDispatchException(ALARMS.CANNOT_DISPATCH_MOVE_TASK_IN_WORKSTATION);
            }

            if (action == ACTION_TYPE.None && DestinePoint.StationType != STATION_TYPE.Normal)
            {
                throw new IlleagalTaskDispatchException(ALARMS.CANNOT_DISPATCH_NORMAL_MOVE_TASK_WHEN_DESTINE_IS_WORKSTATION);
            }

            if (action == ACTION_TYPE.Load)//放貨任務
            {
                if (!DestinePoint.IsEquipment)
                {
                    throw new IlleagalTaskDispatchException(ALARMS.CANNOT_DISPATCH_LOAD_TASK_TO_NOT_EQ_STATION);
                }

                logger.Info($"[{Name}]-Check cargo status  before dispatch Load Task= {states.Cargo_Status}");
                if (states.Cargo_Status == 0 && IsCheckAGVCargoStatus)
                {
                    throw new IlleagalTaskDispatchException(ALARMS.CANNOT_DISPATCH_LOAD_TASK_WHEN_AGV_NO_CARGO);
                }

            }
            if (action == ACTION_TYPE.Unload)
            {
                logger.Info($"[{Name}]-Check cargo status before dispatch Unload Task= {states.Cargo_Status}");
                if (!DestinePoint.IsEquipment)
                {
                    throw new IlleagalTaskDispatchException(ALARMS.CANNOT_DISPATCH_UNLOAD_TASK_TO_NOT_EQ_STATION);

                }
                if (states.Cargo_Status == 1 && IsCheckAGVCargoStatus)
                {
                    throw new IlleagalTaskDispatchException(ALARMS.CANNOT_DISPATCH_UNLOAD_TASK_WHEN_AGV_HAS_CARGO);
                }
            }
            if (action == ACTION_TYPE.Charge && !DestinePoint.IsChargeAble())
            {
                throw new IlleagalTaskDispatchException(ALARMS.CANNOT_DISPATCH_CHARGE_TASK_TO_NOT_CHARGABLE_STATION);

            }
        }

        private void RestoreStatesFromDatabase()
        {
            RestorePreviousAlarmsFromDatabase();
            RestorePreviousLocationFromDatabase();
        }
        private void RestorePreviousAlarmsFromDatabase()
        {
            previousAlarmCodes = AlarmManagerCenter.GetAlarmsByEqName(Name).Where(alarm => alarm.Checked == false).ToList();

        }
        private void RestorePreviousLocationFromDatabase()
        {
            if (simulationMode)
            {
                states.Last_Visited_Node = options.InitTag;
                states.AGV_Status = clsEnums.MAIN_STATUS.IDLE;
            }
            else
            {
                clsAGVStateDto data = DatabaseCaches.Vehicle.VehicleStates.FirstOrDefault(agv => agv.AGV_Name == Name);
                if (data == null)
                    return;

                int.TryParse(data.CurrentLocation, out int tag);
                states.Last_Visited_Node = tag;
                previousMapPoint = StaMap.GetPointByTagNumber(tag);
                states.Coordination.X = previousMapPoint.X;
                states.Coordination.Y = previousMapPoint.Y;
                states.Coordination.Theta = previousMapPoint.Direction;
                StaMap.RegistPoint(Name, previousMapPoint, out string msg);
            }
        }

        public bool IsAGVIdlingAtParkableStationButBatteryLevelLow()
        {
            bool isAtBuffer = currentMapPoint.StationType == STATION_TYPE.Buffer || currentMapPoint.StationType == STATION_TYPE.Charge_Buffer;
            return (currentMapPoint.IsCharge || isAtBuffer) && main_state == clsEnums.MAIN_STATUS.IDLE && (batteryStatus == IAGV.BATTERY_STATUS.LOW || batteryStatus == IAGV.BATTERY_STATUS.MIDDLE_LOW);
        }
        public bool IsAGVIdlingAtNormalPoint()
        {
            return main_state == MAIN_STATUS.IDLE && currentMapPoint.StationType == STATION_TYPE.Normal;
        }

        public bool IsAGVHasCargoOrHasCargoID(out string cstID)
        {
            cstID = string.Empty;
            if (states.CSTID != null)
                cstID = states.CSTID.FirstOrDefault(id => id != "");

            return states.Cargo_Status == 1 || !string.IsNullOrEmpty(cstID);
        }

        public virtual Task<(bool confirm, string message)> Locating(clsLocalizationVM localizationVM)
        {
            throw new NotImplementedException();
        }

        public async Task<bool> SpeedRecovertRequest()
        {
            try
            {
                return await AGVHttp.GetAsync<bool>("/api/TrafficState/SpeedDown");
            }
            catch (Exception ex)
            {
                return false;
            }
        }

        public async Task<bool> SpeedSlowRequest()
        {
            try
            {
                return await AGVHttp.GetAsync<bool>("/api/TrafficState/SpeedRecovery");
            }
            catch (Exception ex)
            {
                return false;
            }
        }

        public virtual bool CheckOutOrderExecutableByBatteryStatusAndChargingStatus(ACTION_TYPE orderAction, out string message)
        {
            message = "";

            //一律接受充電任務
            if (orderAction == ACTION_TYPE.Charge || orderAction == ACTION_TYPE.ExchangeBattery || orderAction == ACTION_TYPE.DeepCharge || batteryStatus == IAGV.BATTERY_STATUS.HIGH)
                return true;
            //電池低電量與電量未知不可接收任務
            if (batteryStatus != IAGV.BATTERY_STATUS.DEEPCHARGING && batteryStatus <= IAGV.BATTERY_STATUS.LOW)
            {
                message = batteryStatus == IAGV.BATTERY_STATUS.LOW ? "電量過低無法接收訂單任務" : "電量狀態未知無法接收訂單任務";
                return false;
            }

            //充電中:
            if (main_state == MAIN_STATUS.Charging)
            {
                if (batteryStatus == IAGV.BATTERY_STATUS.DEEPCHARGING)
                {
                    message = $"深度充電中不可執行任務!";
                    return false;
                }

                bool chargingAndAboveMiddle = batteryStatus == IAGV.BATTERY_STATUS.MIDDLE_HIGH;
                message = chargingAndAboveMiddle ? "" : "充電中但當前電量仍無法接收訂單任務。";
                return chargingAndAboveMiddle;
            }
            else//非充電中
            {
                return true;
            }
        }

        public bool IsDirectionHorizontalTo(IAGV otherAGV)
        {
            double Agv1X = states.Coordination.X;
            double Agv1Y = states.Coordination.Y;
            double Agv1Theta = states.Coordination.Theta;
            double Agv1Width = options.VehicleWidth;
            double Agv1Length = options.VehicleLength;

            double Agv2X = otherAGV.states.Coordination.X;
            double Agv2Y = otherAGV.states.Coordination.Y;
            double Agv2Theta = otherAGV.states.Coordination.Theta;
            double Agv2Width = otherAGV.options.VehicleWidth;
            double Agv2Length = otherAGV.options.VehicleLength;

            // 確定角度差異，調整為介於0和180度之間
            double angleDifference = Math.Abs(Agv1Theta - Agv2Theta);
            angleDifference = angleDifference > 180 ? 360 - angleDifference : angleDifference;
            double distance = Math.Sqrt(Math.Pow(Agv1X - Agv2X, 2) + Math.Pow(Agv1Y - Agv2Y, 2));
            bool isHorizon = angleDifference < 5 && angleDifference > -5 ||
                   angleDifference > 175 && angleDifference <= 180;
            //Console.WriteLine($"Direction To {otherAGV.Name} is Horizon(水平) ? {isHorizon} ");
            return isHorizon;

        }

        public async Task CancelTaskAsync(string task_name, bool ismanual, string reason, string? hostAction = "")
        {
            TaskBase currentTask = this.CurrentRunningTask();
            bool isTaskExecuting = currentTask.TaskName == task_name;
            bool isUserAbortMCSOrder = isTaskExecuting && currentTask.OrderData.isFromMCS && (hostAction != "cancel" && hostAction != "abort");
            try
            {
                TransportCommandDto transferCommand = taskDispatchModule.OrderHandler.transportCommand;
                if (transferCommand != null && !string.IsNullOrEmpty(hostAction))
                {
                    if (hostAction == "cancel")
                    {
                        _ = MCSCIMService.TransferCancelInitiatedReport(transferCommand).ContinueWith(async t =>
                        {
                            taskDispatchModule.OrderHandler.isTransferCanceledByHost = true;
                        });
                    }

                    if (hostAction == "abort" || isUserAbortMCSOrder)
                    {
                        _ = MCSCIMService.TransferAbortInitiatedReport(transferCommand).ContinueWith(async t =>
                        {
                            taskDispatchModule.OrderHandler.isTransferAbortedByHost = true;
                        });

                    }
                }


            }
            catch (Exception ex)
            {
            }

            if (taskDispatchModule.OrderHandler.OrderData.TaskName != task_name)
            {

            }



            OnTaskCancel?.Invoke(this, task_name);


            if (isTaskExecuting && !currentTask.IsTaskCanceled)
            {
                if (currentTask.ActionType == ACTION_TYPE.None)
                    currentTask.CancelTask(hostAction, sendCycleStopToAGV: !TrafficControlCenter.TrafficControlParameters.Experimental.CycleStopWithoutSendCmdToAGV);
                else
                    taskDispatchModule.OrderHandler.CancelOrder(task_name, ismanual, reason, hostAction);
            }

            currentTask.OnTaskDone += (sender, e) =>
            {
                RemoveTask(task_name);
                void RemoveTask(string task_name)
                {
                    try
                    {
                        var taskDto = taskDispatchModule.taskList.FirstOrDefault(tk => tk.TaskName == task_name);
                        if (taskDto != null)
                        {
                            taskDto.State = TASK_RUN_STATUS.CANCEL;
                            VMSManager.HandleTaskDBChangeRequestRaising(this, taskDto);
                        }
                        taskDispatchModule.taskList.RemoveAll(task => task?.TaskName == task_name);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex);
                    }
                }
            };

        }

        private void CurrentTask_OnTaskDone(object? sender, EventArgs e)
        {
            throw new NotImplementedException();
        }

        public void StartDeepCharging()
        {
            deepCharger.StartDeepCharging();
        }

        public void StopDeepCharge(bool isAuto)
        {
            deepCharger.StopDeepCharging(isAuto);
        }

        public bool IsDeepChargeRequired()
        {
            int _socAlarm = 56780;
            return states.Alarm_Code.Any(al => al.Alarm_ID == _socAlarm);
        }

        public void UpdateDeepChargeRecorder(DeepChargeRecorder recoder)
        {
            if (deepCharger.Recorder != null)
                deepCharger.StopDeepCharging(true);
            deepCharger.Recorder = recoder;
        }
        private int _disableRackColumnTagTemp = -1;

        private async Task<bool> TryDisableOccupiedRackColumn()
        {
            try
            {
                bool isAGVAtBuffer = currentMapPoint.StationType == STATION_TYPE.Buffer || currentMapPoint.StationType == STATION_TYPE.Buffer_EQ || currentMapPoint.StationType == STATION_TYPE.Charge_Buffer;
                if (!isAGVAtBuffer)
                {
                    _disableRackColumnTagTemp = -1;
                    return false;
                }
                _disableRackColumnTagTemp = currentMapPoint.TagNumber;
                await Policy.Handle<Exception>()
                            .WaitAndRetryAsync(3, _ => TimeSpan.FromSeconds(1))
                            .ExecuteAsync(async () => await AGVSSerivces.TRAFFICS.DisableRackColumnTemptory(_disableRackColumnTagTemp, 500)
                );
                return true;
            }
            catch (Exception ex)
            {
                logger.Error(ex);
                return false;
            }
        }

        private async Task<bool> TryRestoreOccupiedRackColumn()
        {
            if (_disableRackColumnTagTemp == -1)
                return false;
            try
            {
                await Policy.Handle<Exception>()
                            .WaitAndRetryAsync(3, _ => TimeSpan.FromSeconds(1))
                            .ExecuteAsync(async () => await AGVSSerivces.TRAFFICS.RestoreRackColumnByDisabledTemptory(_disableRackColumnTagTemp));


                return true;
            }
            catch (Exception ex)
            {
                logger.Error(ex);
                return false;
            }
        }

        public void StoreAGVTransferingCstState(clsEQ.RACK_CONTENT_STATE rackType)
        {
            options.TransferingCargoContentState = rackType;
        }

        public void ClearAGVTransferingCstState()
        {
            options.TransferingCargoContentState = clsEQ.RACK_CONTENT_STATE.EMPTY;
        }
    }
}
