using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.ResponseModel;

namespace VMSystem.AGV.TaskDispatch.Tasks
{

    /// <summary>
    /// 於換車站放貨
    /// </summary>
    public class LoadAtTransferStationTask : LoadAtDestineTask
    {
        public Dictionary<int, List<int>> dict_Transfer_to_from_tags = new Dictionary<int, List<int>>();

        public LoadAtTransferStationTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.LoadingAtTransferStation;
        public override ACTION_TYPE ActionType => ACTION_TYPE.Load;

        public override void HandleTrafficControlAction(clsMoveTaskEvent confirmArg, ref clsTaskDownloadData OriginalTaskDownloadData)
        {
            throw new NotImplementedException();
        }
        protected override int GetSlotHeight()
        {
            return 0;
        }

        internal override async Task<(bool confirmed, ALARMS alarm_code, string message)> DistpatchToAGV()
        {
            DestineTag = OrderData.need_change_agv ? OrderData.TransferToTag : OrderData.To_Station_Tag;
            if (!OrderData.bypass_eq_status_check)
            {
                clsAGVSTaskReportResponse response = await VMSystem.Services.AGVSServicesTool.LoadUnloadActionStartReport(OrderData, this, isStartLDULDAction: true);
                if (response.confirm == false)
                    return (response.confirm, response.AlarmCode, response.message);
            }
            return await base.DistpatchToAGV();
        }
        protected override async Task CarrierDepositCompleted()
        {
            orderHandler.transportCommand.CarrierLoc = OrderData.changeVehicleStationPortID;
            orderHandler.transportCommand.CarrierZoneName = OrderData.changeVehicleStationZoneID;

            if (AGVSConfigulator.SysConfigs.SECSGem.IsGPMSpec())
            {
                //要上報 remove 從車上
                await MCSCIMService.CarrierRemoveCompletedReport(new MCSCIMService.CarrierRemoveBody
                {
                    CarrierID = OrderData.Carrier_ID,
                    CarrierLoc = OrderData.changeVehicleStationPortID,
                    CarrierZoneName = OrderData.changeVehicleStationZoneID,
                    HandoffType = 1,
                    vehicleID = Agv.AgvIDStr,
                    commandID = OrderData.TaskName
                });
                await Task.Delay(300);
            }

            await MCSCIMService.VehicleDepositCompletedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.changeVehicleStationPortID);
        }
        protected override async Task McsArriveAndTransferingEventReport()
        {
            _ = MCSCIMService.VehicleArrivedReport(Agv.AgvIDStr, OrderData.changeVehicleStationPortID).ContinueWith(async t =>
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
                await MCSCIMService.VehicleDepositStartedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.changeVehicleStationPortID);

            });
        }
        protected override int GetDestineWorkStationTagByOrderInfo(clsTaskDto orderInfo)
        {
            return orderInfo.TransferToTag;
        }

        public override async Task<(bool continuetask, clsTaskDto task, ALARMS alarmCode, string errorMsg)> ActionFinishInvoke()
        {
            await ReportLoadCargoToPortDone();
            return await base.ActionFinishInvoke();
        }

        protected override (int tag, int slot) GetTagSlotUsedToLoadToPortDoneReport()
        {
            return (OrderData.TransferToTag, 0);
        }
    }
}
