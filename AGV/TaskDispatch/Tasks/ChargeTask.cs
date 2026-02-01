using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.MAP;
using VMSystem.VMS;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    public class ChargeTask : TaskBase
    {
        public ChargeTask(IAGV Agv, clsTaskDto orderData) : base(Agv, orderData)
        {
        }
        public ChargeTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.WorkingAtChargeStation;
        public override ACTION_TYPE ActionType => ACTION_TYPE.Charge;

        public override void CreateTaskToAGV()
        {
            ChangeWorkStationMoveStateBackwarding();
            base.CreateTaskToAGV();
            MapPoint destinMapPoint = StaMap.GetPointByTagNumber(OrderData.To_Station_Tag);
            MapPoint sourceMapPoint = StaMap.GetPointByIndex(destinMapPoint.Target.Keys.First());

            if ((VMSManager.hasMixedSubmarineAndForkAgv || VMSManager.hasMixedForkLength) && IsDestineHasTwoTagSetup(destinMapPoint.TagNumber, out List<MapPoint> workStationTagMapPoints))
            {
                var sortedByDistance = workStationTagMapPoints.OrderByDescending(pt => pt.CalculateDistance(sourceMapPoint)).ToArray(); //使用與進入點的距離排序(降序)=> 距離進入點較遠的點-> 短版 | 距離進入點較近的點-> 長版
                bool isShorterAGV = Agv.model == clsEnums.AGV_TYPE.SUBMERGED_SHIELD || Agv.model == clsEnums.AGV_TYPE.FORK;
                destinMapPoint = sortedByDistance[isShorterAGV ? 0 : 1];
            }

            this.TaskDonwloadToAGV.Destination = destinMapPoint.TagNumber;
            this.TaskDonwloadToAGV.Homing_Trajectory = new clsMapPoint[2]
            {
                MapPointToTaskPoint(sourceMapPoint,index:0),
                MapPointToTaskPoint(destinMapPoint,index:1)
            };

            MoveTaskEvent = new clsMoveTaskEvent(Agv, new List<int> { sourceMapPoint.TagNumber, destinMapPoint.TagNumber }, null, false);
        }

        public override void DetermineThetaOfDestine(clsTaskDownloadData _taskDownloadData)
        {
            throw new NotImplementedException();
        }
        public override async Task SendTaskToAGV()
        {
            Agv.NavigationState.UpdateNavigationPoints(TaskDonwloadToAGV.Homing_Trajectory.Select(pt => StaMap.GetPointByTagNumber(pt.Point_ID)));
            MapPoint stationPt = StaMap.GetPointByTagNumber(this.TaskDonwloadToAGV.Homing_Trajectory.Last().Point_ID);
            UpdateMoveStateMessage($"進入充電站-[{stationPt.Graph.Display}]...");
            Agv.NavigationState.LeaveWorkStationHighPriority = Agv.NavigationState.IsWaitingForLeaveWorkStation = false;
            Agv.OnAGVStatusDown += HandleAGVStatusDown;
            try
            {
                isGoInToWorkStationNow = true;
                await base.SendTaskToAGV();
                await WaitAGVRunning();
                await WaitAGVNotRunningAndActionFinishReported("Charge Task", WAIT_AGV_ACTION_FINISH_SITUATION.MOVE_ACTION_DONE, _TaskCancelTokenSource.Token, waitActionFinishReportTimeout: 3);
            }
            finally
            {
                isGoInToWorkStationNow = false;
                if (Agv.currentMapPoint.TagNumber == stationPt.TagNumber)
                    ChangeWorkStationMoveStateForwarding();
            }
        }

        public override bool IsThisTaskDone(FeedbackData feedbackData)
        {
            if (!base.IsThisTaskDone(feedbackData))
                return false;
            return feedbackData.PointIndex == 1;
        }

        public override async void UpdateMoveStateMessage(string msg)
        {
            await Task.Delay(1000);
            base.UpdateMoveStateMessage(msg);
        }
        public override void HandleTrafficControlAction(clsMoveTaskEvent confirmArg, ref clsTaskDownloadData OriginalTaskDownloadData)
        {
            throw new NotImplementedException();
        }
        internal override bool CheckCargoStatus(out ALARMS alarmCode)
        {
            alarmCode = ALARMS.AGVCargoStatusNotMatchWithTask;
            return !Agv.IsAGVHasCargoOrHasCargoID(out string cstID);
        }
    }
}
