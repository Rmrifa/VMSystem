using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Exceptions;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.ResponseModel;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    /// <summary>
    /// 到目的地放貨
    /// </summary>
    public class LoadAtDestineTask : LoadUnloadTask
    {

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

            var result = await base.DistpatchToAGV();
            await WaitAGVNotRunning();
            if (Agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.DOWN)
            {
                return (false, ALARMS.AGV_STATUS_DOWN, "");
            }
            if (result.confirmed)
            {
                //載具在來源
                orderHandler.transportCommand.CarrierLoc = OrderData.destinePortID;
                orderHandler.transportCommand.CarrierZoneName = OrderData.destineZoneID;
                //CarrierTransferFromAGVToPortReport(OrderData.destinePortID, OrderData.destineZoneID);
                await MCSCIMService.VehicleDepositCompletedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.destinePortID);
            }
            return result;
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

        protected override async Task HandleAgvStatusDownWhenLoadUnload()
        {
            _ = Task.Factory.StartNew(async () =>
            {
                await Task.Delay(1000);
                (bool confirm, List<int> alarmcodes) = await IsAGVDownWithHSFailBeforeEntryWorkstationAsync();
                if (confirm)
                    OnAGVDownBeforeEnteryToWorkstation?.Invoke(this, (this.Agv, alarmcodes));
            });

            await base.HandleAgvStatusDownWhenLoadUnload();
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
