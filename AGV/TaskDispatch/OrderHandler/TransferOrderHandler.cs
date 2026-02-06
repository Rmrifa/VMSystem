using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.ResponseModel;
using AGVSystemCommonNet6.Notify;
using AGVSystemCommonNet6.Vehicle_Control.VCS_ALARM;
using VMSystem.Extensions;
using VMSystem.VMS;
using static AGVSystemCommonNet6.Microservices.MCS.MCSCIMService;

namespace VMSystem.AGV.TaskDispatch.OrderHandler
{
    public class TransferOrderHandler : OrderHandlerBase
    {
        public TransferOrderHandler(SemaphoreSlim taskTbModifyLock) : base(taskTbModifyLock)
        {
        }

        public TransferOrderHandler()
        {
        }

        public override ACTION_TYPE OrderAction => ACTION_TYPE.Carry;


        protected override async Task HandleAGVActionFinishFeedback()
        {
            await base.HandleAGVActionFinishFeedback();
        }
        public override async Task StartOrder(IAGV Agv)
        {
            this.Agv = Agv;

            //必須得先上報 TransferInitiatedReport 後續若有失敗時會上報 TransferCompletedReport，才不會被 SECS 判定為 SECS 報告錯誤
            if (!OrderData.isOrderReStartAtTransferStation)
            {
                SECS_TranferInitiatedReport().ContinueWith(async t =>
                {
                    await MCSCIMService.VehicleAssignedReport(Agv.AgvIDStr, OrderData.TaskName);
                });
            }


            if (!OrderData.isOrderReStartAtTransferStation && Agv.IsAGVHasCargoOrHasCargoID(out string cstID) && this.OrderData.From_Station != Agv.Name)
            {
                _SetOrderAsFaiiureState("AGV車上有貨物或有帳籍資料,且來源非AGV時不可執行搬運任務", ALARMS.CANNOT_DISPATCH_CARRY_TASK_WHEN_AGV_HAS_CARGO);
                return;
            }

            clsAGVSTaskReportResponse result = new clsAGVSTaskReportResponse() { confirm = false, message = "[TransferOrderHandler.StartOrder] error" };
            if (OrderData.bypass_eq_status_check == true)
            {
                result.confirm = true;
                result.message = "bypass_eq_status_check";
            }
            else
            {

                if (OrderData.isOrderReStartAtTransferStation)
                    result = await AGVSSerivces.TRANSFER_TASK.StartLDULDOrderReport(OrderData.TaskName, OrderData.TransferFromTag, 0, OrderData.To_Station_Tag, Convert.ToInt16(OrderData.To_Slot), ACTION_TYPE.Carry, isSourceAGV: OrderData.IsFromAGV);
                else
                {
                    if (OrderData.need_change_agv)
                    {
                        result = await AGVSSerivces.TRANSFER_TASK.StartLDULDOrderReport(OrderData.TaskName, OrderData.From_Station_Tag, Convert.ToInt16(OrderData.From_Slot), OrderData.TransferToTag, 0, ACTION_TYPE.Carry, isSourceAGV: OrderData.IsFromAGV);
                    }
                    else
                    {
                        result = await AGVSSerivces.TRANSFER_TASK.StartLDULDOrderReport(OrderData.TaskName, OrderData.From_Station_Tag, Convert.ToInt16(OrderData.From_Slot), OrderData.To_Station_Tag, Convert.ToInt16(OrderData.To_Slot), ACTION_TYPE.Carry, isSourceAGV: OrderData.IsFromAGV);
                    }
                }
            }
            if (result.confirm)
            {
                if (result.ReturnObj != null)
                {
                    OrderData.To_Slot = result.ReturnObj.ToString();
                }

                if (!OrderData.isOrderReStartAtTransferStation)
                {

                    if (this.OrderData.IsFromAGV)
                    {
                        if (!Agv.IsCargoExistAndCarrierIDExist())
                        {

                            await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.To_Station_Tag, ACTION_TYPE.Load, false, Agv.Name);
                            await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.From_Station_Tag, ACTION_TYPE.Unload, false, Agv.Name);
                            _SetOrderAsFaiiureState("AGV車上有貨物或有帳籍資料,且來源非AGV時不可執行搬運任務", ALARMS.AGV_NO_Carge_Cannot_Transfer_Cargo_From_AGV_To_Desinte, bypassOrderTransferedCheck: true);
                            return;
                        }
                        else
                        {
                            VMSManager.UpdateCarrierIDOfAGVAsync(Agv.Name, OrderData.Carrier_ID);
                        }
                    }
                }


                await base.StartOrder(Agv);
            }
            else
            {
                await Task.Delay(300);
                this.Agv = Agv;
                //在這地方任務中止，表示 AGVS 檢查到設備有狀況所以不可執行
                MCSCIMService.VehicleUnassignedReport(Agv.AgvIDStr, OrderData.TaskName);
                await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.To_Station_Tag, ACTION_TYPE.Load, false, Agv.Name);
                await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.From_Station_Tag, ACTION_TYPE.Unload, false, Agv.Name);
                _SetOrderAsFaiiureState(result.message, result.AlarmCode, bypassOrderTransferedCheck: true);
            }
        }


        protected override async Task ActionsWhenOrderCancle()
        {
            try
            {

                if (OrderData.isVehicleAssignedChanged)
                {
                    RunningTask.LogInfoAsync($"[{Agv.Name}] 因任務訂單已被要求換車，原先要於訂單取消時上報'LoadUnloadAction Finish Report To AGVS動作 Bypass.'", true);
                    return;
                }

                clsAGVSTaskReportResponse response1 = await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.To_Station_Tag, ACTION_TYPE.Load, false, Agv.Name);
                log(response1.ToJson());
                clsAGVSTaskReportResponse response2 = await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.From_Station_Tag, ACTION_TYPE.Unload, false, Agv.Name);
                log(response2.ToJson());

            }
            catch (Exception ex)
            {
                throw ex;
            }
        }

        protected override void _SetOrderAsFinishState(bool isLoadAtTransferStation)
        {
            if (!isLoadAtTransferStation)
            {
                this.transportCommand.ResultCode = 0;
                Task.Delay(300).ContinueWith(async t =>
                {
                    await SECS_TransferCompletedReport(alarm: ALARMS.NONE);
                });
            }

            base._SetOrderAsFinishState(isLoadAtTransferStation);

            if (isLoadAtTransferStation)
            {
                //等到 8秒以上或是本來那台AGV已開始做任務
                bool _isOrderInfoUpdated = false;
                Task _wait8SecTask = Task.Delay(TimeSpan.FromSeconds(8));
                Task _waitAgvStartExecuteNextOrder = Task.Run(async () =>
                {
                    //等待 AGV 執行新任務
                    while (!_isAgvExecuingNewOrder())
                    {
                        if (_wait8SecTask.IsCompleted)
                        {
                            logger.Info($"[換車修改任務訂單流程] After 8 sec {Agv.Name} 仍未執行新任務捏 不等了");
                            return;
                        }
                        await Task.Delay(1000);
                    }

                    bool _isAgvExecuingNewOrder()
                    {
                        return Agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING
                               && Agv.CurrentRunningTask()?.TaskName != this.OrderData.TaskName;
                    }
                });

                Task.WhenAny(new Task[] { _wait8SecTask, _waitAgvStartExecuteNextOrder }).ContinueWith(t =>
                {
                    OrderData.need_change_agv = false;
                    OrderData.isVehicleAssignedChanged = true;
                    OrderData.isOrderReStartAtTransferStation = true;
                    OrderData.DesignatedAGVName = string.Empty;
                    OrderData.State = TASK_RUN_STATUS.WAIT;
                    AGVSSerivces.DATABASE.ModifyTaskDto(OrderData);
                    _isOrderInfoUpdated = true;
                });
            }

        }

        protected override void _SetOrderAsFaiiureState(string FailReason, ALARMS alarm, bool bypassOrderTransferedCheck = false)
        {
            ALARMS _alarmReport = alarm;
            if (alarm == ALARMS.AGV_STATUS_DOWN)
            {
                bool hasIDMismatchAlarm = Agv.states.Alarm_Code.Any(al => al.Alarm_ID == (int)AlarmCodes.Cst_ID_Not_Match);

                if (hasIDMismatchAlarm)
                    _alarmReport = ALARMS.UNLOAD_BUT_CARGO_ID_NOT_MATCHED;
                bool hasIDReadFailAlarm = Agv.states.Alarm_Code.Any(al => al.Alarm_ID == (int)AlarmCodes.Read_Cst_ID_Fail);
                if (hasIDReadFailAlarm)
                    _alarmReport = ALARMS.UNLOAD_BUT_CARGO_ID_READ_FAIL;

            }

            SECS_TransferCompletedReport(_alarmReport, bypassOrderTransferedCheck);
            base._SetOrderAsFaiiureState(FailReason, _alarmReport);
        }

        protected override async Task _SetOrderAsCancelState(string taskCancelReason, ALARMS alarmCode)
        {

            TransportCommandDto _transportCommand = _GetTransportCommandDtoByCariierLocatin(this.transportCommand);

            if (isTransferCanceledByHost)
            {
                MCSCIMService.TransferCancelCompletedReport(_transportCommand);
            }
            if (isTransferAbortedByHost)
            {
                MCSCIMService.TransferAbortCompletedReport(_transportCommand);
            }
            //SECS_TransferCompletedReport(alarmCode);
            await base._SetOrderAsCancelState(taskCancelReason, alarmCode);
        }

        private TransportCommandDto _GetTransportCommandDtoByCariierLocatin(TransportCommandDto transportCommand)
        {
            TransportCommandDto newTransportCommandDto = transportCommand.Clone();

            bool isCarrierStallAtSource = RunningTask.Stage == VehicleMovementStage.Traveling_To_Source;
            bool isCarrierAtAGV = Agv.IsAGVHasCargoOrHasCargoID(out string cstID) && RunningTask.Stage == VehicleMovementStage.Traveling_To_Destine;
            if (isCarrierStallAtSource)
            {
                return transportCommand;
            }
            if (isCarrierAtAGV) //
            {
                newTransportCommandDto.CarrierLoc = Agv.AgvIDStr;
                newTransportCommandDto.CarrierZoneName = "";
            }

            return newTransportCommandDto;
        }
    }


}
