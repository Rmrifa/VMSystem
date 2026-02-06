using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using AGVSystemCommonNet6.Notify;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualBasic;
using NLog;
using SQLitePCL;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using VMSystem.AGV.TaskDispatch.OrderHandler.OrderTransferSpace;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Dispatch;
using VMSystem.Extensions;
using VMSystem.Services.Navigation;
using VMSystem.TrafficControl;
using static AGVSystemCommonNet6.DATABASE.DatabaseCaches;
using static EquipmentManagment.ChargeStation.IOLocation;
using static VMSystem.AGV.VehicleNavigationState;

namespace VMSystem.AGV
{
    public class VehicleNavigationState
    {
        public VehicleNavigationState()
        {
            OnLaserRangeSettingChanged += VehicleNavigationState_OnLaserRangeSettingChanged;
        }
        private void DetermineLaserRangerUse()
        {
            laserRange = Vehicle.model == clsEnums.AGV_TYPE.SUBMERGED_SHIELD ? laserRangeSet.submaineAGVLaser : laserRangeSet.forkAGVLaserRange;
        }
        private void VehicleNavigationState_OnLaserRangeSettingChanged(object? sender, LaserRangeSet e)
        {
            DetermineLaserRangerUse();
        }

        public static event EventHandler<IAGV> OnAGVStartWaitConflicSolve;
        public static event EventHandler<IAGV> OnAGVNoWaitConflicSolve;
        public static event EventHandler<IAGV> OnAGVStartWaitLeavingWorkStation;
        public static event EventHandler<LaserRangeSet> OnLaserRangeSettingChanged;

        internal event EventHandler OnStartWaitConflicSolve;
        internal event EventHandler OnEndWaitConflicSolve;
        public Logger logger;
        public enum REGION_CONTROL_STATE
        {
            WAIT_AGV_CYCLE_STOP,
            WAIT_AGV_REACH_ENTRY_POINT,
            NONE
        }

        public enum NAV_STATE
        {
            WAIT_SOLVING,
            RUNNING,
            IDLE,
            WAIT_REGION_ENTERABLE,
            WAIT_TAG_PASSABLE_BY_EQ_PARTS_REPLACING,
            AVOIDING_PATH
        }

        /// <summary>
        /// 雷射範圍偵測 單位:cm
        /// </summary>
        public class LaserRange
        {
            /// <summary>
            /// 前方停止偵測距離
            /// </summary>
            public double front { get; set; } = 15;

            /// <summary>
            /// 後方停止偵測距離
            /// </summary>
            public double back { get; set; } = 5;
            /// <summary>
            /// 右側延伸偵測距離
            /// </summary>
            public double right { get; set; } = 5;

            /// <summary>
            /// 左側延伸偵測距離
            /// </summary>
            public double left { get; set; } = 5;

            /// <summary>
            /// 旋轉偵測擴張
            /// </summary>
            public double rotation { get; set; } = 10;
        }

        public static void UpdateLaserRange(LaserRangeSet _laserRangeSet)
        {
            laserRangeSet = _laserRangeSet;
            OnLaserRangeSettingChanged?.Invoke("", _laserRangeSet);
        }

        public class LaserRangeSet
        {
            public string Notes { get; set; } = "Unit : cm";
            public LaserRange submaineAGVLaser { get; set; } = new LaserRange();
            public LaserRange forkAGVLaserRange { get; set; } = new LaserRange();
        }

        internal static LaserRangeSet laserRangeSet = new LaserRangeSet();

        private LaserRange laserRange = new LaserRange();

        public double vehicleLength => Vehicle.options.VehicleLength / 100.0;
        public double vehicleWidth => Vehicle.options.VehicleWidth / 100.0;
        public double lengthWithExpand => vehicleLength + laserRange.front / 100.0 * 2;
        public double widthWithExpand => vehicleWidth + laserRange.right / 100.0 + laserRange.left / 100.0;
        public double rotationSquareSideLen => vehicleLength + laserRange.rotation / 100.0 * 2;

        public double lengthExpandRatio => lengthWithExpand / vehicleLength;
        public static Map CurrentMap => StaMap.Map;
        public NAV_STATE State { get; set; } = NAV_STATE.IDLE;
        public IAGV _Vehicle;
        public IAGV Vehicle
        {
            get => _Vehicle;
            set
            {
                _Vehicle = value;

                DetermineLaserRangerUse();
            }
        }
        public MapPoint CurrentMapPoint
        {
            get => _CurrentMapPoint;
            set
            {
                if (_CurrentMapPoint.TagNumber == value.TagNumber)
                    return;

                //更新預估路徑

                if (NextEstimatedPathPoints.Any(pt => pt.TagNumber == value.TagNumber) && Vehicle.CurrentRunningTask().Stage == VehicleMovementStage.Traveling_To_Destine)
                {
                    try
                    {
                        var agvCurrentTagIndex = NextEstimatedPathPoints.FindIndex(pt => pt.TagNumber == value.TagNumber);
                        NextEstimatedPathPoints = NextEstimatedPathPoints.Skip(agvCurrentTagIndex).ToList();
                        NextPathOccupyOfEstimatedPath = GeneratePathConverGeometry(NextEstimatedPathPoints.ToList(), lengthWithExpand, widthWithExpand
                                                                                      , rotateLen: lengthWithExpand, firstRotateSquareLen: lengthWithExpand, isUseForCalculateConflic: true);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, $"CurrentMapPoint 變更時更新預估路徑但發生錯誤");
                    }
                }

                bool isReachWorkStation = value.StationType != MapPoint.STATION_TYPE.Auto_Door && value.StationType != MapPoint.STATION_TYPE.Normal;

                if (!isReachWorkStation)
                {
                    NextNavigtionPoints = NextNavigtionPoints.Where(pt => pt.TagNumber != _CurrentMapPoint.TagNumber).ToList();
                    NextPathOccupyRegions = NextPathOccupyRegions.Where(reg => reg.StartPoint.TagNumber != _CurrentMapPoint.TagNumber && reg.EndPoint.TagNumber != _CurrentMapPoint.TagNumber).ToList();
                }

                _CurrentMapPoint = value;
                CurrentRegion = _CurrentMapPoint.GetRegion();
            }
        }
        private MapPoint _CurrentMapPoint = new MapPoint();

        private MapRegion _CurrentRegion = new MapRegion();
        public MapRegion CurrentRegion
        {
            get => _CurrentRegion;
            set
            {
                if (_CurrentRegion == value) return;
                _CurrentRegion = value;
                logger.Info($"Region Change to {value.Name}(Is Narrow Path?{value.IsNarrowPath})");
            }
        }

        public enum WORKSTATION_MOVE_STATE
        {
            FORWARDING,
            BACKWARDING
        }
        private WORKSTATION_MOVE_STATE _WorkStationMoveState = WORKSTATION_MOVE_STATE.BACKWARDING;
        public WORKSTATION_MOVE_STATE WorkStationMoveState
        {
            get => _WorkStationMoveState;
            set
            {
                if (_WorkStationMoveState != value)
                {
                    _WorkStationMoveState = value;
                    logger.Info($"WorkStationMoveState 現在是 {_WorkStationMoveState}");
                }
            }
        }
        public List<MapPoint> NextNavigtionPoints { get; private set; } = new List<MapPoint>();
        public List<MapPoint> NextNavigtionPointsForPathCalculation { get; private set; } = new List<MapPoint>();

        /// <summary>
        /// 下個動作預估路線
        /// </summary>
        public List<MapPoint> NextEstimatedPathPoints { get; private set; } = new List<MapPoint>();
        public clsSpinAtPointRequest SpinAtPointRequest { get; set; } = new();
        public clsAvoidActionState AvoidActionState { get; set; } = new();

        public clsRegionControlState RegionControlState { get; set; } = new();
        public List<MapRectangle> NextPathOccupyRegionsForPathCalculation = new List<MapRectangle>();
        public List<MapRectangle> NextPathOccupyOfEstimatedPath = new List<MapRectangle>();
        public List<MapRectangle> NextPathOccupyRegions = new List<MapRectangle>();
        public List<MapRectangle> NextPathOccupyRegionsWithRealTimeGeogmery
        {
            get
            {
                List<MapRectangle> outputs = new List<MapRectangle>();
                outputs.AddRange(NextPathOccupyRegions);
                outputs.Add(Vehicle.AGVRealTimeGeometery);

                if (Vehicle.currentMapPoint.StationType == MapPoint.STATION_TYPE.Normal)
                    outputs.Add(Vehicle.AGVCurrentPointGeometery);
                return outputs;
            }
        }

        private List<MapRectangle> _CreateInitOcuupyRegions(bool useOriginalVehicleSize)
        {
            double x = Vehicle.states.Coordination.X;
            double y = Vehicle.states.Coordination.Y;
            double theta = Vehicle.states.Coordination.Theta;
            int tag = Vehicle.currentMapPoint.TagNumber;
            bool isAGVAtMainPath = Vehicle.currentMapPoint.StationType == MapPoint.STATION_TYPE.Normal;
            double width = vehicleWidth;
            double length = vehicleLength;
            if (!isAGVAtMainPath)
            {
                length *= 0.5;
                width *= 0.5;
            }
            else
            {
                length = useOriginalVehicleSize ? vehicleLength : lengthWithExpand;
                width = useOriginalVehicleSize ? vehicleWidth : widthWithExpand;
            }
            var rect = Tools.CreateRectangle(x, y, theta, width, length, tag, tag);
            return new List<MapRectangle>() { rect };
        }
        private List<MapRectangle> GeneratePathConverGeometry(List<MapPoint> navingPathToCalculate, double length, double width, double rotateLen, double firstRotateSquareLen
                                                                , bool isUseForCalculateConflic, bool useHalfLenOfEndPoint = false)
        {
            var _navingPathToCalculateClone = navingPathToCalculate.ToList();

            if (useHalfLenOfEndPoint && _navingPathToCalculateClone.Count() >= 2)
            {
                //將最後一個點的座標往前
                PointF lastPtF = new PointF((float)_navingPathToCalculateClone.Last().X, (float)_navingPathToCalculateClone.Last().Y);
                PointF lastSecondaryPtF = new PointF((float)_navingPathToCalculateClone[_navingPathToCalculateClone.Count() - 2].X, (float)_navingPathToCalculateClone[_navingPathToCalculateClone.Count() - 2].Y);

                PointF newLastPtF = MoveTowards(lastSecondaryPtF, lastPtF, (float)(length / 2.0));

                _navingPathToCalculateClone.Last().X = newLastPtF.X;
                _navingPathToCalculateClone.Last().Y = newLastPtF.Y;

                PointF MoveTowards(PointF A, PointF B, float distance)
                {
                    // 計算向量 BA
                    float dx = A.X - B.X;
                    float dy = A.Y - B.Y;

                    // 計算長度
                    float length = (float)Math.Sqrt(dx * dx + dy * dy);

                    // 避免除以 0
                    if (length == 0)
                        return B;

                    // 單位向量
                    float ux = dx / length;
                    float uy = dy / length;

                    // 新座標：B + 單位向量 * 距離（方向是往 A 靠近）
                    return new PointF(
                        B.X + ux * distance,
                        B.Y + uy * distance
                    );
                }
            }

            _navingPathToCalculateClone = _navingPathToCalculateClone.DistinctBy(pt => pt.TagNumber).ToList();
            List<MapRectangle> outputs = new List<MapRectangle>();
            var lastPt = _navingPathToCalculateClone.Last();
            double finalTheta = lastPt.Direction;
            double agvCurrentAngle = Vehicle.states.Coordination.Theta;

            if (willRotation(agvCurrentAngle, getFirstForwardTheta(_navingPathToCalculateClone)))
                outputs.Add(Tools.CreateSquare(_navingPathToCalculateClone.First(), firstRotateSquareLen)); //判斷開始導航時是否先旋轉面向下一個點

            outputs.AddRange(Tools.GetPathRegionsWithRectangle(_navingPathToCalculateClone, width, length).Where(p => !double.IsNaN(p.Theta)).ToList()); //所有路徑連線的涵蓋矩形

            //所有會旋轉的轉角
            for (int i = 0; i < _navingPathToCalculateClone.Count; i++)
            {
                var line = _navingPathToCalculateClone.Skip(i).Take(3).ToList();
                if (line.Count() == 3)
                {
                    double forwardTheta_1 = Tools.CalculationForwardAngle(line[0], line[1]);
                    double forwardTheta_2 = Tools.CalculationForwardAngle(line[1], line[2]);
                    double rotationThres = isUseForCalculateConflic ? line[1].judgeRotationThresholdValue_Conflic_Calculate : line[1].judgeRotationThresholdValue_Actual_Move;
                    if (willRotation(forwardTheta_1, forwardTheta_2, threshold: rotationThres))
                    {
                        var squareShape = Tools.CreateSquare(line[1], rotateLen);
                        outputs.Add(squareShape);
                    }
                }
            }

            var rect = Tools.CreateRectangle(lastPt.X, lastPt.Y, getLastForwardTheta(_navingPathToCalculateClone), width, length, lastPt.TagNumber, lastPt.TagNumber);
            outputs.Add(rect);

            //判斷最後是否旋轉或一律視作會旋轉 (保守VS奔放)
            //if (willRotation(finalTheta, getLastForwardTheta(navingPathToCalculate)))
            outputs.Add(Tools.CreateSquare(_navingPathToCalculateClone.Last(), rotateLen));


            return outputs;
            double getFirstForwardTheta(List<MapPoint> navingPath)
            {
                if (navingPath.Count < 2)
                    return navingPath.Last().Direction;
                else
                    return Tools.CalculationForwardAngle(navingPath[0], navingPath[1]);
            }

            double getLastForwardTheta(List<MapPoint> navingPath)
            {
                if (navingPath.Count < 2)
                    return Vehicle.states.Coordination.Theta;
                else
                    return Tools.CalculationForwardAngle(navingPath[navingPath.Count - 2], navingPath.Last());
            }
            bool willRotation(double forwardTheta1, double forwardTheta2, double threshold = 15)
            {
                return Tools.CalculateTheateDiff(forwardTheta1, forwardTheta2) > threshold;
            }

        }

        private double _FinalTheta = 0;
        public double FinalTheta
        {
            get => _FinalTheta;
            set
            {
                if (_FinalTheta != value)
                {
                    _FinalTheta = value;
                    logger.Info($"停車角度更新: {value}");
                }
            }
        }

        private bool _IsWaitingConflicSolve = false;

        public DateTime StartWaitConflicSolveTime = DateTime.MinValue;

        /// <summary>
        /// 剩餘導航距離
        /// </summary>
        public double remainNavigationDistance { get; private set; } = 0;

        public bool IsWaitingConflicSolve
        {
            get => _IsWaitingConflicSolve;
            set
            {
                if (_IsWaitingConflicSolve != value)
                {
                    _IsWaitingConflicSolve = value;
                    if (_IsWaitingConflicSolve)
                    {
                        OrderTransfer orderTransfer = Vehicle?.CurrentRunningTask()?.OrderTransfer;
                        if (orderTransfer != null && orderTransfer.State == OrderTransfer.STATES.ABORTED)
                        {
                            _ = orderTransfer.ReStartAsync("Waiting for traffic conflic solving");
                        }
                        StartWaitConflicSolveTime = DateTime.Now;
                    }
                    else
                    {
                        StartWaitConflicSolveTime = DateTime.MinValue;
                        OnEndWaitConflicSolve?.Invoke(this, EventArgs.Empty);
                        OnAGVNoWaitConflicSolve?.Invoke(Vehicle, Vehicle);
                    }
                }

                if (_IsWaitingConflicSolve)
                {
                    OnStartWaitConflicSolve?.Invoke(this, EventArgs.Empty);
                    OnAGVStartWaitConflicSolve?.Invoke(Vehicle, Vehicle);
                }
            }
        }
        public bool IsConflicSolving { get; set; } = false;
        public MoveTaskDynamicPathPlanV2 CurrentAvoidMoveTask { get; internal set; }

        public bool _IsWaitingForLeaveWorkStation = false;

        internal bool IsWaitingForLeaveWorkStationTimeout = false;

        private Stopwatch _LeaveWorkStationWaitTimer = new Stopwatch();
        private IAGV? _currentConflicToAGV;
        internal IAGV? currentConflicToAGV
        {
            get => _currentConflicToAGV;
            set
            {
                if (_currentConflicToAGV?.Name != value?.Name)
                {
                    _currentConflicToAGV = value;
                    if (_currentConflicToAGV != null)
                    {
                        _currentConflicToAGV.taskDispatchModule.AbortAutoChargeDelayWait();
                    }
                }
            }
        }

        public bool IsWaitingForLeaveWorkStation
        {
            get => _IsWaitingForLeaveWorkStation;
            set
            {
                if (_IsWaitingForLeaveWorkStation != value)
                {
                    _IsWaitingForLeaveWorkStation = value;
                    if (_IsWaitingForLeaveWorkStation)
                    {
                        IsWaitingForLeaveWorkStationTimeout = false;
                        _WaitLeaveWorkStationTimeToolongDetection();
                        OnAGVStartWaitLeavingWorkStation?.Invoke(Vehicle, Vehicle);

                    }
                    else
                    {
                        IsWaitingForLeaveWorkStationTimeout = false;
                        MapPoint entryPoint = GetEntryPoint();
                        if (!entryPoint.Enable)
                        {
                            Task.Run(async () =>
                            {
                                await Task.Delay(1000);
                                entryPoint.Enable = true;
                                NotifyServiceHelper.SUCCESS($"動態鎖定點位-{entryPoint.TagNumber} 已解除.");
                            });
                        }
                        _LeaveWorkStationWaitTimer.Reset();
                    }
                }
            }
        }

        public bool LeaveWorkStationHighPriority { get; internal set; }
        public bool IsConflicWithVehicleAtWorkStation { get; internal set; }


        /// <summary>
        /// 當前衝突的區塊
        /// </summary>
        public MapRectangle CurrentConflicRegion { get; internal set; } = new();
        /// <summary>
        /// 當前因為等待可通行但超時的點位
        /// </summary>
        public MapPoint LastWaitingForPassableTimeoutPt { get; internal set; } = new MapPoint("", 0);

        private async Task _WaitLeaveWorkStationTimeToolongDetection()
        {

            _LeaveWorkStationWaitTimer.Restart();
            while (_IsWaitingForLeaveWorkStation)
            {
                await Task.Delay(1);
                if (_LeaveWorkStationWaitTimer.Elapsed.TotalSeconds > 5 && !IsWaitingForLeaveWorkStationTimeout)
                {
                    IsWaitingForLeaveWorkStationTimeout = true;
                }
                //if (_LeaveWorkStationWaitTimer.Elapsed.TotalSeconds > 15)
                //{
                //    MapPoint entryPoint = GetEntryPoint();
                //    entryPoint.Enable = false;
                //    NotifyServiceHelper.WARNING($"動態[Disable]點位-{entryPoint.TagNumber}");
                //    return;
                //}

            }
        }

        private MapPoint GetEntryPoint()
        {
            int entryPointTag = Vehicle.CurrentRunningTask().TaskDonwloadToAGV.ExecutingTrajecory.First().Point_ID;
            return StaMap.Map.Points.Values.First(pt => pt.TagNumber == entryPointTag);
        }
        public void RaiseSpintAtPointRequest(double forwardAngle, bool isRaisedByAvoidingVehicleRequeset)
        {
            SpinAtPointRequest.ForwardAngle = forwardAngle;
            SpinAtPointRequest.IsSpinRequesting = true;
            SpinAtPointRequest.IsRaiseByAvoidingVehicleReqest = isRaisedByAvoidingVehicleRequeset;

        }
        public void UpdateNavigationPointsForPathCalculation(IEnumerable<MapPoint> pathPoints)
        {
            try
            {
                var _pathPoints = pathPoints.Clone().ToList();
                var runningTask = Vehicle.CurrentRunningTask();
                var orderData = runningTask.OrderData;
                _pathPoints.Last().Direction = _pathPoints.GetStopDirectionAngle(orderData, Vehicle, runningTask.Stage, _pathPoints.Last());
                List<MapPoint> output = new List<MapPoint>() { Vehicle.currentMapPoint };
                output.AddRange(_pathPoints);
                NextNavigtionPointsForPathCalculation = output.Where(pt => pt.TagNumber != 0).Distinct().ToList();
                try
                {
                    NextPathOccupyRegionsForPathCalculation = GeneratePathConverGeometry(NextNavigtionPointsForPathCalculation.ToList(), lengthWithExpand, widthWithExpand
                                                                                 , rotateLen: lengthWithExpand, firstRotateSquareLen: lengthWithExpand, isUseForCalculateConflic: true);
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "更新預估路徑涵蓋區塊時發生錯誤");
                }

            }
            catch (Exception ex)
            {
                logger.Error(ex);
            }
            //LOG.TRACE($"[{Vehicle.Name}] Update NavigationPointsForPathCalculation: {string.Join("->", NextNavigtionPointsForPathCalculation.Select(pt => pt.TagNumber))} ");
        }

        public void UpdateNavigationPoints(IEnumerable<MapPoint> pathPoints, bool useHalfLenOfEndPoint = false)
        {
            List<MapPoint> output = new List<MapPoint>() { Vehicle.currentMapPoint };

            lock (NextNavigtionPoints)
                NextNavigtionPoints = pathPoints.ToList();

            lock (NextPathOccupyRegions)
                NextPathOccupyRegions = GeneratePathConverGeometry(NextNavigtionPoints.ToList(),
                                                                   lengthWithExpand,
                                                                   widthWithExpand,
                                                                   rotationSquareSideLen,
                                                                   firstRotateSquareLen: rotationSquareSideLen,
                                                                   isUseForCalculateConflic: false,
                                                                   useHalfLenOfEndPoint: useHalfLenOfEndPoint);

            Vehicle.TryUnRegistNoNeedToRegistPointsOfVehicle(out _);
        }

        public void ResetNavigationPoints(bool useOriginalVehicleSize = false)
        {
            lock (NextNavigtionPoints)
                NextNavigtionPoints = new List<MapPoint> { Vehicle.currentMapPoint };
            bool isAgvAtMainPath = Vehicle.currentMapPoint.StationType == MapPoint.STATION_TYPE.Normal;

            lock (NextPathOccupyRegions)
                NextPathOccupyRegions = _CreateInitOcuupyRegions(useOriginalVehicleSize: true);
        }
        public void ResetNavigationPointsOfPathCalculation()
        {
            var currentMpt = Vehicle.currentMapPoint;
            NextNavigtionPointsForPathCalculation = new List<MapPoint> { currentMpt };
            UpdateNavigationPointsForPathCalculation(new List<MapPoint> { currentMpt });
        }

        public async Task UpdateRemainNavigationDistance(double delaySec = 0.001)
        {
            //當前導航路徑
            await Task.Delay(TimeSpan.FromSeconds(delaySec));
            remainNavigationDistance = await _CalculateRemainDistance();
            async Task<double> _CalculateRemainDistance()
            {
                try
                {
                    TaskBase? currentTask = Vehicle.CurrentRunningTask();
                    if (currentTask == null || currentTask.ActionType != ACTION_TYPE.None)
                        return 999;
                    int destineTag = currentTask.DestineTag;

                    PathFinder pf = new PathFinder();
                    var result = pf.FindShortestPath(Vehicle.currentMapPoint.TagNumber, destineTag, new PathFinder.PathFinderOption
                    {
                        Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                        OnlyNormalPoint = true,
                    });

                    if (result == null)
                        return 0;
                    return result.total_travel_distance;
                }
                catch (Exception)
                {
                    return -1;
                }
            }
        }
        private void Log(string message)
        {
            logger.Trace($"[VehicleNavigationState]-[{Vehicle.Name}] " + message);
        }

        internal void StateReset(WORKSTATION_MOVE_STATE work_station_move_state = WORKSTATION_MOVE_STATE.BACKWARDING)
        {
            State = NAV_STATE.IDLE;
            RegionControlState.State = REGION_CONTROL_STATE.NONE;
            RegionControlState.IsWaitingForEntryRegion = false;
            IsConflicWithVehicleAtWorkStation = IsConflicSolving = IsWaitingConflicSolve = RegionControlState.IsWaitingForEntryRegion = false;
            CancelSpinAtPointRequest();
            LastWaitingForPassableTimeoutPt = new MapPoint("", 0);
            currentConflicToAGV = null;
            AvoidActionState.Reset();
            WorkStationMoveState = work_station_move_state;
        }

        internal void CancelSpinAtPointRequest()
        {
            SpinAtPointRequest.IsSpinRequesting = false;
        }

        internal void AddCannotReachPointWhenAvoiding(MapPoint avoidDestinePoint)
        {
            if (AvoidActionState.CannotReachHistoryPoints.TryGetValue(avoidDestinePoint.TagNumber, out MapPoint _existPoint))
                return;

            if (AvoidActionState.CannotReachHistoryPoints.TryAdd(avoidDestinePoint.TagNumber, avoidDestinePoint))
            {
                NotifyServiceHelper.ERROR($"{Vehicle.Name} 避車至 {avoidDestinePoint.Graph.Display} 失敗.");
            }
        }

        internal void RemoveMissTagPtOfNextNavigationPoints(List<int> needUnRegistTags)
        {
            var newNavPoints = NextNavigtionPoints.Where(pt => !needUnRegistTags.Contains(pt.TagNumber)).ToList();
            UpdateNavigationPoints(newNavPoints);
        }

        /// <summary>
        ///  更新下一段預估路徑
        /// </summary>
        /// <param name="orderData"></param>
        /// <param name="nextAction"></param>
        internal void UpdateNextEstimationPath(clsTaskDto orderData, ACTION_TYPE nextAction)
        {
            if (nextAction == ACTION_TYPE.NoAction)
            {
                ClearEstimatePathInfo();
            }

            var currentTaskStage = Vehicle.CurrentRunningTask().Stage;

            bool isCarryOrder = orderData.Action == ACTION_TYPE.Carry;
            bool isNormalMoveOrder = orderData.Action == ACTION_TYPE.None;
            bool isChargeOrder = orderData.Action == ACTION_TYPE.Charge || orderData.Action == ACTION_TYPE.DeepCharge;
            bool isUnloadOrder = orderData.Action == ACTION_TYPE.Unload;
            bool isLoadOrder = orderData.Action == ACTION_TYPE.Load;
            bool isParkOrder = orderData.Action == ACTION_TYPE.Park;
            //路線預估
            int fromTag = -1;
            int toTag = -1;
            if (isNormalMoveOrder || isChargeOrder || isUnloadOrder || isLoadOrder || isParkOrder)
            {
                //若目前為退出充電站階段-> 下一個路徑為 充電站出口點 -> 終點
                if (currentTaskStage == VehicleMovementStage.LeaveFrom_ChargeStation)
                {
                    var pointOutOfChargeStation = Vehicle.currentMapPoint.TargetNormalPoints().FirstOrDefault();
                    if (pointOutOfChargeStation != null)
                        fromTag = pointOutOfChargeStation.TagNumber;

                    if (isNormalMoveOrder)
                        toTag = orderData.To_Station_Tag;
                    else
                    {
                        var pointOutOfDestineWorkStation = orderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                        if (pointOutOfDestineWorkStation != null)
                            fromTag = pointOutOfDestineWorkStation.TagNumber;
                    }
                }

                if (currentTaskStage == VehicleMovementStage.Traveling_To_Destine)
                {
                    fromTag = Vehicle.currentMapPoint.TagNumber;
                    toTag = orderData.To_Station_Tag;
                }

                if (currentTaskStage == VehicleMovementStage.WorkingAtDestination)
                {

                    fromTag = orderData.To_Station_Tag;
                    var pointOutOfDestineWorkStation = orderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                    if (pointOutOfDestineWorkStation != null)
                        toTag = pointOutOfDestineWorkStation.TagNumber;
                }

            }

            if (isCarryOrder)
            {
                //若目前為退出充電站階段-> 下一個路徑為 充電站出口點 -> 來源設備門口
                if (currentTaskStage == VehicleMovementStage.LeaveFrom_ChargeStation)
                {

                    //需考慮是否為換車站
                    if (!string.IsNullOrEmpty(orderData.changeVehicleStationPortID))
                    {

                        bool isNextStationIsChangeVStation = orderData.need_change_agv;

                        if (isNextStationIsChangeVStation)
                        {
                            var pointOutOfChargeStation = Vehicle.currentMapPoint.TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfChargeStation != null)
                                fromTag = pointOutOfChargeStation.TagNumber;
                            var pointOutOfDestineWorkStation = orderData.From_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfDestineWorkStation != null)
                                toTag = pointOutOfDestineWorkStation.TagNumber;
                        }
                        else
                        {
                            var pointOutOfChargeStation = Vehicle.currentMapPoint.TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfChargeStation != null)
                                fromTag = pointOutOfChargeStation.TagNumber;
                            var pointOutOfDestineWorkStation = orderData.TransferFromTag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfDestineWorkStation != null)
                                toTag = pointOutOfDestineWorkStation.TagNumber;
                        }
                    }
                    else
                    {
                        var pointOutOfChargeStation = Vehicle.currentMapPoint.TargetNormalPoints().FirstOrDefault();
                        if (pointOutOfChargeStation != null)
                            fromTag = pointOutOfChargeStation.TagNumber;

                        var pointOutOfSourceWorkStation = orderData.From_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                        if (pointOutOfSourceWorkStation != null)
                            toTag = pointOutOfSourceWorkStation.TagNumber;
                    }


                }
                //若目前是移動至來源工作站階段-> 下一個路徑為 來源設備門口 -> 終點設備門口
                if (currentTaskStage == VehicleMovementStage.Traveling_To_Source || currentTaskStage == VehicleMovementStage.Traveling_To_Destine || currentTaskStage == VehicleMovementStage.Traveling_To_Transfer_Station_Source)
                {
                    //需考慮是否為換車站 
                    //若需換車，且目前是移動去來源 下一個路徑為來源設備門口->換車站門口
                    if (!string.IsNullOrEmpty(orderData.changeVehicleStationPortID))
                    {
                        bool isNextStationIsChangeVStation = orderData.need_change_agv;
                        if (isNextStationIsChangeVStation)
                        {
                            var pointOutOfSourceWorkStation = orderData.From_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfSourceWorkStation != null)
                                fromTag = pointOutOfSourceWorkStation.TagNumber;

                            var pointOutOfDestineWorkStation = orderData.TransferFromTag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfDestineWorkStation != null)
                                toTag = pointOutOfDestineWorkStation.TagNumber;
                        }
                        else
                        {
                            var pointOutOfSourceWorkStation = orderData.TransferFromTag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfSourceWorkStation != null)
                                fromTag = pointOutOfSourceWorkStation.TagNumber;

                            var pointOutOfDestineWorkStation = orderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfDestineWorkStation != null)
                                toTag = pointOutOfDestineWorkStation.TagNumber;
                        }


                    }
                    else
                    {

                        var pointOutOfSourceWorkStation = orderData.From_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                        if (pointOutOfSourceWorkStation != null)
                            fromTag = pointOutOfSourceWorkStation.TagNumber;

                        var pointOutOfDestineWorkStation = orderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                        if (pointOutOfDestineWorkStation != null)
                            toTag = pointOutOfDestineWorkStation.TagNumber;
                    }
                }

                //若目前是在來源設備取貨中階段-> 下一個路徑為 來源設備門口 -> 終點設備門口
                if (currentTaskStage == VehicleMovementStage.WorkingAtSource)
                {
                    int toStattionTag = orderData.To_Station_Tag;
                    //需考慮是否為換車站
                    if (string.IsNullOrEmpty(orderData.changeVehicleStationPortID))
                    {
                        var pointOutOfSourceWorkStation = orderData.From_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                        if (pointOutOfSourceWorkStation != null)
                            fromTag = pointOutOfSourceWorkStation.TagNumber;

                        var pointOutOfDestineWorkStation = orderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                        if (pointOutOfDestineWorkStation != null)
                            toTag = pointOutOfDestineWorkStation.TagNumber;
                    }
                    else
                    {

                        //isUnloadAction ? => 換車站到終點; otherwise, 
                        bool isNextStationIsChangeVStation = orderData.need_change_agv;
                        if (isNextStationIsChangeVStation)
                        {
                            var pointOutOfSourceWorkStation = orderData.From_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfSourceWorkStation != null)
                                fromTag = pointOutOfSourceWorkStation.TagNumber;

                            var pointOutOfDestineWorkStation = orderData.TransferFromTag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfDestineWorkStation != null)
                                toTag = pointOutOfDestineWorkStation.TagNumber;
                        }
                        else
                        {
                            var pointOutOfSourceWorkStation = orderData.TransferFromTag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfSourceWorkStation != null)
                                fromTag = pointOutOfSourceWorkStation.TagNumber;

                            var pointOutOfDestineWorkStation = orderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                            if (pointOutOfDestineWorkStation != null)
                                toTag = pointOutOfDestineWorkStation.TagNumber;
                        }
                    }

                }

                ////若目前是移動至終點工作站階段-> 下一個路徑為 終點設備門口 -> 終點設備
                //if (currentTaskStage == VehicleMovementStage.Traveling_To_Destine)
                //{

                //    var pointOutOfDestineWorkStation = orderData.To_Station_Tag.GetMapPoint().TargetNormalPoints().FirstOrDefault();
                //    if (pointOutOfDestineWorkStation != null)
                //        fromTag = pointOutOfDestineWorkStation.TagNumber;
                //    toTag = orderData.To_Station_Tag;
                //}

                //若目前是在終點設備放貨中階段-> 無下一個路徑(可能是充電或其他任務)
                if (currentTaskStage == VehicleMovementStage.WorkingAtDestination)
                {

                }

            }

            if (fromTag != -1 && toTag != -1)
            {

                PathFinder pf = new PathFinder();
                var result = pf.FindShortestPath(fromTag, toTag, new PathFinder.PathFinderOption
                {
                    Algorithm = TrafficControlCenter.TrafficControlParameters.Navigation.PathPlanAlgorithm,
                    OnlyNormalPoint = false,
                    MapUse = StaMap.Map
                });

                if (result.stations.Any())
                {
                    var estimatedPathTags = result.stations.Select(pt => pt.TagNumber).ToList();
                    logger.Info($"{Vehicle.Name} 下一動作預估路徑: {string.Join(" -> ", estimatedPathTags)}");
                    NextEstimatedPathPoints = result.stations;
                    NextPathOccupyOfEstimatedPath = GeneratePathConverGeometry(NextEstimatedPathPoints.ToList(), lengthWithExpand, widthWithExpand
                                                                                   , rotateLen: lengthWithExpand, firstRotateSquareLen: lengthWithExpand, isUseForCalculateConflic: true);

                }
                else
                {
                    ClearEstimatePathInfo();
                }
            }
            else
            {
                // 清空預估路徑
                ClearEstimatePathInfo();
            }
            //GeneratePathConverGeometry
        }

        internal void ClearEstimatePathInfo()
        {

            // 清空預估路徑
            NextEstimatedPathPoints.Clear();
            NextPathOccupyOfEstimatedPath.Clear();
        }
    }


    public class clsSpinAtPointRequest
    {
        public bool IsSpinRequesting { get; set; } = false;
        public double ForwardAngle { get; set; } = 0;
        public bool IsRaiseByAvoidingVehicleReqest { get; internal set; } = false;
    }

    public class clsAvoidActionState
    {
        public MapPoint AvoidPt { get; internal set; }
        public bool IsAvoidRaising { get; internal set; } = false;
        public int AvoidRaiseCounter { get; set; } = 0;
        public IAGV AvoidToVehicle { get; internal set; }

        public MapPoint AvoidToPtMoveDestine
        {
            get
            {
                return AvoidAction == ACTION_TYPE.None ? AvoidPt : AvoidPt.TargetNormalPoints().First();
            }
        }
        public ACTION_TYPE AvoidAction { get; set; } = ACTION_TYPE.None;
        public ConcurrentDictionary<int, MapPoint> CannotReachHistoryPoints { get; set; } = new();
        public double StopAngle { get; set; } = 0;
        public bool IsParkToWIPButNoPathToGo { get; internal set; }
        public bool AvoidFailFlag { get; internal set; }

        public DeadLockSolveRecord deadLockSolveRecord { get; set; } = new DeadLockSolveRecord();

        internal void Reset()
        {
            CannotReachHistoryPoints.Clear();
            IsParkToWIPButNoPathToGo = IsAvoidRaising = false;
            AvoidFailFlag = false;
            AvoidPt = null;
            deadLockSolveRecord = null;
            //AvoidToPtMoveDestine = null;
        }
    }

    public class clsRegionControlState
    {
        public REGION_CONTROL_STATE State { get; set; } = REGION_CONTROL_STATE.NONE;
        public MapRegion NextToGoRegion { get; set; } = new();
        public bool IsWaitingForEntryRegion { get; internal set; }
        public ManualResetEvent CurrentAllowEnterRegionSignal { get; internal set; }
    }
}
