using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.ResponseModel;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    /// <summary>
    /// 到目的地取貨
    /// </summary>
    public class UnloadAtDestineTask : LoadUnloadTask
    {
        public UnloadAtDestineTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.WorkingAtDestination;
        public override ACTION_TYPE ActionType => ACTION_TYPE.Unload;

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
            TrafficWaitingState.SetDisplayMessage($"{equipment.Graph.Display}-取貨");
        }
        internal override async Task<(bool confirmed, ALARMS alarm_code, string message)> DistpatchToAGV()
        {

            if (!OrderData.bypass_eq_status_check)
            {
                clsAGVSTaskReportResponse response = await VMSystem.Services.AGVSServicesTool.LoadUnloadActionStartReport(OrderData, this, isStartLDULDAction: true);
                if (response.confirm == false)
                {
                    await HandleAGVSRejectLDULDActionStartReport(response.AlarmCode, response.message);
                    return (response.confirm, response.AlarmCode, response.message);
                }
            }

            MCSCIMService.VehicleArrivedReport(Agv.AgvIDStr, OrderData.destinePortID).ContinueWith(async t =>
            {
                await MCSCIMService.VehicleAcquireStartedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.destinePortID);
            });

            var result = await base.DistpatchToAGV();

            if (this.Agv.IsAGVHasCargoOrHasCargoID(out string cstID) == true) //載具在車上
            {
                OrderData.Actual_Carrier_ID = this.Agv.states.CSTID[0];
                Agv.StoreAGVTransferingCstState(OrderData.sourceRackType);
            }

            if (result.confirmed)
            {
                if (AGVSConfigulator.SysConfigs.SECSGem.IsGPMSpec())
                {
                    //要上報 install 在車上
                    await MCSCIMService.CarrierInstallCompletedReport(new MCSCIMService.CarrierInstallBody
                    {
                        CarrierID = OrderData.Carrier_ID,
                        CarrierLoc = Agv.AgvIDStr,
                        CarrierZoneName = "",
                        HandoffType = 1,
                        vehicleID = Agv.AgvIDStr,
                        commandID = OrderData.TaskName
                    });
                }
                await Task.Delay(300);
            }
            MCSCIMService.VehicleAcquireCompletedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.destinePortID);
            return result;
        }
        public override async Task<(bool continuetask, clsTaskDto task, ALARMS alarmCode, string errorMsg)> ActionFinishInvoke()
        {
            await ReportUnloadCargoFromPortDone();
            return await base.ActionFinishInvoke();
        }
        internal override bool CheckCargoStatus(out ALARMS alarmCode)
        {
            alarmCode = ALARMS.CANNOT_DISPATCH_UNLOAD_TASK_WHEN_AGV_HAS_CARGO;
            return !Agv.IsAGVHasCargoOrHasCargoID(out string cstID);
        }

        protected override (int tag, int slot) GetTagSlotUsedToUnloadFromPortDoneReport()
        {
            int tag = OrderData.To_Station_Tag;
            int slot = OrderData.GetToSlotInt();
            return (tag, slot);
        }
    }
}
