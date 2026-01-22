using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.ResponseModel;
using EquipmentManagment.Manager;
using VMSystem.Extensions;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    /// <summary>
    /// 在起點設備取貨任務
    /// </summary>
    public class UnloadAtSourceTask : LoadUnloadTask
    {
        public UnloadAtSourceTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.WorkingAtSource;
        public override ACTION_TYPE ActionType => ACTION_TYPE.Unload;

        public override void HandleTrafficControlAction(clsMoveTaskEvent confirmArg, ref clsTaskDownloadData OriginalTaskDownloadData)
        {
            throw new NotImplementedException();
        }

        protected override int GetSlotHeight()
        {
            if (int.TryParse(OrderData.From_Slot, out var height))
                return height;
            else
                return 0;
        }

        protected override void UpdateActionDisplay()
        {
            //終點站放貨
            var equipment = StaMap.GetPointByTagNumber(OrderData.From_Station_Tag);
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
            McsArriveAndTransferingEventReport();

            var result = await base.DistpatchToAGV();
            if (this.Agv.IsAGVHasCargoOrHasCargoID(out string cstID) == true) //載具在車上
            {
                OrderData.Actual_Carrier_ID = this.Agv.states.CSTID[0];
                orderHandler.transportCommand.CarrierLoc = Agv.AgvIDStr;
                orderHandler.transportCommand.CarrierZoneName = "";
                Agv.StoreAGVTransferingCstState(OrderData.sourceRackType);
            }
            return result;
        }

        protected override async Task McsArriveAndTransferingEventReport()
        {
            _ = MCSCIMService.VehicleArrivedReport(Agv.AgvIDStr, OrderData.soucePortID).ContinueWith(async t =>
            {
                await Task.Delay(100);
                await MCSCIMService.TransferringReport(new MCSCIMService.TransportCommandDto
                {
                    CarrierID = OrderData.Carrier_ID,
                    CommandID = OrderData.TaskName,
                    CarrierLoc = OrderData.soucePortID,
                    CarrierZoneName = OrderData.sourceZoneID,
                    Dest = OrderData.destinePortID
                });
                await Task.Delay(100);
                await MCSCIMService.VehicleAcquireStartedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.soucePortID);
            });
        }

        public override async Task<(bool continuetask, clsTaskDto task, ALARMS alarmCode, string errorMsg)> ActionFinishInvoke()
        {
            var baseResult = await base.ActionFinishInvoke();
            CarrierDepatedCompoleted();
            await ReportUnloadCargoFromPortDone();
            return baseResult;
        }
        protected virtual async Task CarrierDepatedCompoleted()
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
                await Task.Delay(300);
            }
            MCSCIMService.VehicleAcquireCompletedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.soucePortID).ContinueWith(async t =>
            {
                await Task.Delay(100);
                await MCSCIMService.VehicleDepartedReport(Agv.AgvIDStr, OrderData.soucePortID);
            });
        }
        internal override bool CheckCargoStatus(out ALARMS alarmCode)
        {
            alarmCode = ALARMS.CANNOT_DISPATCH_UNLOAD_TASK_WHEN_AGV_HAS_CARGO;
            return !Agv.IsAGVHasCargoOrHasCargoID(out string cstID);
        }
    }

    /// <summary>
    /// 於換車站取貨
    /// </summary>
    public class UnloadAtTransferStationAsSourceTask : UnloadAtSourceTask
    {
        public UnloadAtTransferStationAsSourceTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }
        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.WorkingAtSource;

        protected override int GetDestineWorkStationTagByOrderInfo(clsTaskDto orderInfo)
        {
            return OrderData.TransferFromTag;
        }
        protected override int GetSlotHeight()
        {
            return 0;
        }
        protected override (int tag, int slot) GetTagSlotUsedToUnloadFromPortDoneReport()
        {
            return (OrderData.TransferFromTag, 0);
        }
        protected override async Task CarrierDepatedCompoleted()
        {
            if (AGVSConfigulator.SysConfigs.SECSGem.IsGPMSpec())
            {
                //要上報 install 在車上
                await MCSCIMService.CarrierInstallCompletedReport(

                    new MCSCIMService.CarrierInstallBody
                    {
                        CarrierID = OrderData.Carrier_ID,
                        CarrierLoc = Agv.AgvIDStr,
                        CarrierZoneName = "",
                        HandoffType = 1,
                        vehicleID = Agv.AgvIDStr,
                        commandID = OrderData.TaskName
                    });
                await Task.Delay(300);
            }
            MCSCIMService.VehicleAcquireCompletedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.changeVehicleStationPortID).ContinueWith(async t =>
            {
                await Task.Delay(100);
                await MCSCIMService.VehicleDepartedReport(Agv.AgvIDStr, OrderData.changeVehicleStationPortID);
            });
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
                    CarrierLoc = OrderData.changeVehicleStationPortID,
                    CarrierZoneName = OrderData.changeVehicleStationZoneID,
                    Dest = OrderData.destinePortID
                });
                await Task.Delay(100);
                await MCSCIMService.VehicleAcquireStartedReport(this.Agv.AgvIDStr, OrderData.Carrier_ID, OrderData.soucePortID);
            });
        }
    }
}
