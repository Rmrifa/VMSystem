using AGVSystemCommonNet6;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.MCSCIM;
using VMSystem.VMS;
using static AGVSystemCommonNet6.Microservices.MCS.MCSCIMService;

namespace VMSystem.AGV.TaskDispatch.OrderHandler
{
    public partial class OrderHandlerBase
    {

        /// <summary>
        /// This is used to store the transport command data for SECS report.
        /// </summary>
        public TransportCommandDto transportCommand = new TransportCommandDto();

        public bool isTransferCanceledByHost = false;
        public bool isTransferAbortedByHost = false;

        public async Task SECS_TranferInitiatedReport()
        {
            if (OrderData.isVehicleAssignedChanged || OrderData.isOrderReStartAtTransferStation)
                return;
            await MCSCIMService.TransferInitiatedReport(transportCommand);
        }

        public async Task SECS_TransferCompletedReport(AGVSystemCommonNet6.Alarm.ALARMS alarm, bool bypassOrderTransferedCheck = false)
        {
            try
            {
                clsTransferCompletedResultCodes transferResultCodes = secsConfigsService.transferReportConfiguration.ResultCodes;

                if (!bypassOrderTransferedCheck && (OrderData.isVehicleAssignedChanged))
                    return;

                if (alarm == ALARMS.AGV_NO_Carge_Cannot_Transfer_Cargo_From_AGV_To_Desinte || alarm == ALARMS.CANNOT_DISPATCH_LOAD_TASK_WHEN_AGV_NO_CARGO)
                {
                    MCSCIMService.CarrierRemoveCompletedReport(new MCSCIMService.CarrierRemoveBody { CarrierID = OrderData.Carrier_ID, CarrierLoc = Agv.options.AGV_ID, CarrierZoneName = "", HandoffType = 1 });
                }

                bool isCargoOnVehicle = Agv.IsAGVHasCargoOrHasCargoID(out string cstID);
                bool isIDReadFail = alarm == AGVSystemCommonNet6.Alarm.ALARMS.UNLOAD_BUT_CARGO_ID_READ_FAIL;
                bool isIDReadMissmatch = alarm == AGVSystemCommonNet6.Alarm.ALARMS.UNLOAD_BUT_CARGO_ID_NOT_MATCHED;
                if (isCargoOnVehicle)
                {
                    transportCommand.CarrierLoc = Agv.options.AGV_ID;
                    transportCommand.CarrierZoneName = "";
                }
                else
                {
                    if (RunningTask.Stage == AGVSystemCommonNet6.AGVDispatch.VehicleMovementStage.WorkingAtDestination)
                    {
                        transportCommand.CarrierLoc = OrderData.destinePortID;
                        transportCommand.CarrierZoneName = OrderData.destineZoneID;
                    }
                    else if (RunningTask.Stage == AGVSystemCommonNet6.AGVDispatch.VehicleMovementStage.WorkingAtSource)
                    {
                        transportCommand.CarrierLoc = OrderData.soucePortID;
                        transportCommand.CarrierZoneName = OrderData.sourceZoneID;
                    }
                }

                if (alarm == ALARMS.NONE && Agv.main_state != clsEnums.MAIN_STATUS.DOWN)
                    transportCommand.ResultCode = 0;
                else
                {
                    if ((!isIDReadMissmatch && !isIDReadFail) && Agv.main_state == clsEnums.MAIN_STATUS.DOWN || alarm == ALARMS.AGV_STATUS_DOWN)
                    {
                        if (RunningTask.ActionType == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Load) // 放貨
                            transportCommand.ResultCode = isCargoOnVehicle ? transferResultCodes.AGVDownWhenLDULDWithCargoResultCode : transferResultCodes.AGVDownWhenLDWithoutCargoResultCode; //AGV車上還有貨:表示放貨前就異常 反之在放好貨後(退出設備)時異常
                        else if (RunningTask.ActionType == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Unload) //取貨
                            transportCommand.ResultCode = isCargoOnVehicle ? transferResultCodes.AGVDownWhenLDULDWithCargoResultCode : transferResultCodes.AGVDownWhenULDWithoutCargoResultCode; //AGV車上有貨:表示取貨後異常 反之在侵入設備時異常
                        else
                            transportCommand.ResultCode = transferResultCodes.AGVDownWhenMovingToDestineResultCode;
                    }
                    else
                    {
                        transportCommand.ResultCode = secsConfigsService.transferReportConfiguration.GetTransferCompResultCode(alarm);
                    }
                    await Task.Delay(100);
                }

                if (transportCommand.ResultCode == transferResultCodes.AGVDownWhenLDULDWithCargoResultCode)
                {
                    transportCommand.CarrierID = OrderData.Carrier_ID;
                    VMSManager.UpdateCarrierIDOfAGVAsync(Agv.Name, transportCommand.CarrierID); //要求AGV更新當前帳籍
                    await MCSCIMService.CarrierIDReadReport(Agv.AgvIDStr, OrderData.soucePortID, OrderData.Carrier_ID, Agv.AgvIDStr, ID_READ_STATE.SUCCESS);
                }
                else if (isIDReadMissmatch || isIDReadFail)
                {
                    bool isTrayTypeCargo = OrderData.Carrier_ID.StartsWith("T");
                    string newInstallID = "";
                    ID_READ_STATE cstIdReadState = ID_READ_STATE.Failure;
                    if (isIDReadFail)
                    {
                        cstIdReadState = ID_READ_STATE.Failure;
                        string agvCstIDReadVal = Agv.states.CSTID == null || !Agv.states.CSTID.Any() ? "" : Agv.states.CSTID[0];
                        bool isAgvHasVirtualID = agvCstIDReadVal.ToLower().Contains("un");
                        if (isAgvHasVirtualID)
                            newInstallID = agvCstIDReadVal;
                        else
                            newInstallID = isTrayTypeCargo ? await AGVSConfigulator.GetTrayUnknownFlowID() : await AGVSConfigulator.GetRackUnknownFlowID();

                        VMSManager.UpdateCarrierIDOfAGVAsync(Agv.Name, newInstallID); //要求AGV更新當前帳籍
                    }
                    else // misbatch
                    {
                        cstIdReadState = ID_READ_STATE.Mismatch;
                        newInstallID = cstID.ToLower().Contains("trayunknow") ? await AGVSConfigulator.GetTrayUnknownFlowID() : cstID;
                    }
                    await MCSCIMService.CarrierIDReadReport(Agv.AgvIDStr, OrderData.soucePortID, newInstallID, Agv.AgvIDStr, cstIdReadState);
                    await Task.Delay(200);

                    transportCommand.CarrierID = newInstallID;


                    await MCSCIMService.CarrierRemoveCompletedReport(new MCSCIMService.CarrierRemoveBody { CarrierID = OrderData.Carrier_ID, CarrierLoc = Agv.AgvIDStr, CarrierZoneName = "", HandoffType = 1 });
                    await Task.Delay(200);
                    await MCSCIMService.CarrierInstallCompletedReport(new MCSCIMService.CarrierInstallBody { CarrierID = newInstallID, CarrierLoc = Agv.AgvIDStr, CarrierZoneName = "", HandoffType = 1 });
                    await Task.Delay(200);
                }
                await MCSCIMService.TransferCompletedReport(transportCommand);
            }
            catch (Exception ex)
            {
                log(ex);
            }
        }
    }
}
