using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Exceptions;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.ResponseModel;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.MapPoint;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    /// <summary>
    /// 到目的地放貨
    /// </summary>
    public class LoadAtDestineTask : LoadUnloadTask
    {
        private bool isChangeToLoadAndParkActionType = false;

        public static event EventHandler<(IAGV agv, List<int> alarmCodes)> OnAGVDownBeforeEnteryToWorkstation;

        public LoadAtDestineTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.WorkingAtDestination;
        public override ACTION_TYPE ActionType => ACTION_TYPE.Load;

        public override void HandleTrafficControlAction(clsMoveTaskEvent confirmArg, ref clsTaskDownloadData OriginalTaskDownloadData)
        {
            throw new NotImplementedException();
        }

        protected override int GetSlotHeight()
        {
            if (int.TryParse(OrderData.To_Slot, out var height))
                return height;
            else
                return 0;
        }

        protected override void UpdateActionDisplay()
        {
            //終點站放貨
            var equipment = StaMap.GetPointByTagNumber(OrderData.To_Station_Tag);
            TrafficWaitingState.SetDisplayMessage($"{equipment.Graph.Display}-放貨");
        }

        internal override async Task<(bool confirmed, ALARMS alarm_code, string message)> DistpatchToAGV()
        {
            if (!OrderData.bypass_eq_status_check)
            {
                if (this.Agv.IsAGVHasCargoOrHasCargoID(out string cstID) == true)
                    OrderData.Actual_Carrier_ID = this.Agv.states.CSTID[0];
                clsAGVSTaskReportResponse response = await VMSystem.Services.AGVSServicesTool.LoadUnloadActionStartReport(OrderData, this, isStartLDULDAction: true);
                if (response.confirm == false)
                {
                    await HandleAGVSRejectLDULDActionStartReport(response.AlarmCode, response.message);
                    return (response.confirm, response.AlarmCode, response.message);
                }
            }

            McsArriveAndTransferingEventReport();
            var result = await base.DistpatchToAGV();
            await WaitAGVNotRunning();
            if (result.confirmed || !Agv.IsCargoExistAndCarrierIDExist())
            {
                await CarrierDepositCompleted();
                await ReportLoadCargoToPortDone();
                //載具在來源
            }

            if (!Agv.IsCargoExistAndCarrierIDExist())
                Agv.ClearAGVTransferingCstState();

            return result;
        }
        public override void CreateTaskToAGV()
        {
            base.CreateTaskToAGV();
            //
            bool isParkActionAllow = TrafficControlCenter.TrafficControlParameters.Experimental.loadActionExtension.isParkWhenLoadActionFinish;

            if (!isParkActionAllow)
                return;

            bool isParkableStationParkable = TrafficControlCenter.TrafficControlParameters.Experimental.loadActionExtension.isParkableStationAllowParkAfterLoadAction;

            var destinePt = TaskDonwloadToAGV.Destination.GetMapPoint();
            bool isdestineParkable = destinePt.StationType == STATION_TYPE.Charge_Buffer ||
                                    (isParkableStationParkable ? destinePt.IsParking : false);

            //可直接停車的條件 : 該車輛柱列任務為空 + 其他車輛的搬運任務起終點皆不為此站點

            isChangeToLoadAndParkActionType = isdestineParkable && !Agv.taskDispatchModule.TasksByPriority.Any() && !_isAnyOrderWillGoThisStation();

            if (isChangeToLoadAndParkActionType)
                TaskDonwloadToAGV.Action_Type = ACTION_TYPE.LoadAndPark;

            bool _isAnyOrderWillGoThisStation()
            {

                var otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(Agv);
                List<int> tagsFeatureGo = otherVehicles.SelectMany(agv =>
                {
                    return agv.taskDispatchModule.TasksByPriority.SelectMany(order =>
                    {
                        return new int[] { order.From_Station_Tag, order.To_Station_Tag };
                    }).ToList();

                }).ToList();

                List<int> runningOrderTagFeaturGo = otherVehicles.Where(agv => agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                             .SelectMany(agv =>
                             {
                                 List<int> tagsWillGo = new List<int>();
                                 var order = agv.CurrentRunningTask().OrderData;
                                 if (!agv.IsAGVHasCargoOrHasCargoID(out _))
                                 {
                                     //起點未來會過去
                                     tagsWillGo.Add(order.From_Station_Tag);
                                 }
                                 ;
                                 tagsWillGo.Add(order.To_Station_Tag);
                                 return tagsWillGo;
                             })
                             .ToList();

                tagsFeatureGo.AddRange(runningOrderTagFeaturGo);

                return tagsFeatureGo.Contains(destinePt.TagNumber);
            }

        }
        protected virtual async Task CarrierDepositCompleted()
        {
            orderHandler.transportCommand.CarrierLoc = OrderData.destinePortID;
            orderHandler.transportCommand.CarrierZoneName = OrderData.destineZoneID;


            if (AGVSConfigulator.SysConfigs.SECSGem.IsGPMSpec())
            {
                //要上報 remove 從車上

                await MCSCIMService.CarrierRemoveCompletedReport(new MCSCIMService.CarrierRemoveBody
                {
                    CarrierID = OrderData.Carrier_ID,
                    CarrierLoc = OrderData.destinePortID,
                    CarrierZoneName = OrderData.destineZoneID,
                    HandoffType = 1,
                    vehicleID = Agv.AgvIDStr,
                    commandID = OrderData.TaskName
                });
                //await MCSCIMService.CarrierRemoveCompletedReport(OrderData.Carrier_ID, OrderData.destinePortID, OrderData.destineZoneID, 1, vehicleID: Agv.AgvIDStr, commandID: OrderData.TaskName);
                await Task.Delay(300);
            }

            await MCSCIMService.VehicleDepositCompletedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.destinePortID);
        }
        protected override async Task McsArriveAndTransferingEventReport()
        {
            _ = MCSCIMService.VehicleArrivedReport(Agv.AgvIDStr, OrderData.destinePortID).ContinueWith(async t =>
            {
                await Task.Delay(100);
                await MCSCIMService.TransferringReport(new MCSCIMService.TransportCommandDto
                {
                    CarrierID = OrderData.Carrier_ID,
                    CommandID = OrderData.TaskName,
                    CarrierLoc = this.Agv.AgvIDStr,
                    CarrierZoneName = "",
                    Dest = OrderData.destinePortID
                });
                await Task.Delay(100);
                await MCSCIMService.VehicleDepositStartedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.destinePortID);

            });
        }

        public override async Task<(bool continuetask, clsTaskDto task, ALARMS alarmCode, string errorMsg)> ActionFinishInvoke()
        {
            await ReportLoadCargoToPortDone();
            return await base.ActionFinishInvoke();
        }

        internal override bool CheckCargoStatus(out ALARMS alarmCode)
        {
            alarmCode = ALARMS.CANNOT_DISPATCH_LOAD_TASK_WHEN_AGV_NO_CARGO;
            return Agv.IsAGVHasCargoOrHasCargoID(out string cstID);
        }

        private async Task<(bool, List<int>)> IsAGVDownWithHSFailBeforeEntryWorkstationAsync()
        {
            var agvCurrentAlarms = Agv.states.Alarm_Code.ToList();
            List<int> alarmCodesCheck = new List<int>() {
                (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.Precheck_IO_EQ_PIO_State_Not_Reset,
                (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.Precheck_IO_Fail_EQ_GO,
                (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.Handshake_Fail_EQ_GO,
                (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.Handshake_Fail_EQ_L_REQ,
                (int)AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM.AlarmCodes.Handshake_Fail_EQ_READY,
            };

            List<int> alarmCodesCheckOut = agvCurrentAlarms.Where(al => alarmCodesCheck.Contains(al.Alarm_ID)).Select(al => al.Alarm_ID).ToList();
            return (alarmCodesCheckOut.Any(), alarmCodesCheckOut);
        }

    }



}
