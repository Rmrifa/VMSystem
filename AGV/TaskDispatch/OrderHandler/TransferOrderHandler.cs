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
            if (Agv.IsAGVHasCargoOrHasCargoID(out string cstID) && this.OrderData.From_Station != Agv.Name)
            {
                _SetOrderAsFaiiureState("AGV車上有貨物或有帳籍資料,且來源非AGV時不可執行搬運任務", ALARMS.CANNOT_DISPATCH_CARRY_TASK_WHEN_AGV_HAS_CARGO);
                return;
            }
            if (OrderData.need_change_agv)
            {
                // TODO 把可用的轉換站存在這listTransferStation
                var loadAtTransferStationTask = SequenceTaskQueue.Where(x => x.GetType() == typeof(VMSystem.AGV.TaskDispatch.Tasks.LoadAtTransferStationTask)).FirstOrDefault();
                if (loadAtTransferStationTask == null)
                {
                    //TODO error
                }
                else
                {
                    VMSystem.AGV.TaskDispatch.Tasks.LoadAtTransferStationTask task = (VMSystem.AGV.TaskDispatch.Tasks.LoadAtTransferStationTask)loadAtTransferStationTask;
                    bool IsAllTransferStationFail = true;
                    string strFailMsg = "";
                    if (task.dict_Transfer_to_from_tags == null)
                    {
                        _SetOrderAsFaiiureState("LoadOrder Start Fail, Reason: dict_Transfer_to_from_tags not foound", ALARMS.Transfer_Tags_Not_Found);
                        return;
                    }
                    // 檢查可用轉運站狀態
                    foreach (var tag in task.dict_Transfer_to_from_tags)
                    {
                        int intTransferToTag = tag.Key;
                        clsAGVSTaskReportResponse result = new clsAGVSTaskReportResponse() { confirm = false, message = "[TransferOrderHandler.StartOrder] error" };
                        if (OrderData.bypass_eq_status_check == true)
                        {
                            result.confirm = true;
                            result.message = "bypass_eq_status_check";
                        }
                        else
                            result = await AGVSSerivces.TRANSFER_TASK.StartLDULDOrderReport(OrderData.TaskName, OrderData.From_Station_Tag, Convert.ToInt16(OrderData.From_Slot), intTransferToTag, 0, ACTION_TYPE.Carry, isSourceAGV: OrderData.IsFromAGV);
                        if (result.confirm)
                        {
                            OrderData.TransferToTag = intTransferToTag;
                            OrderData.TransferFromTag = tag.Value.FirstOrDefault();
                            await base.StartOrder(Agv);
                            IsAllTransferStationFail = false;
                            break;
                        }
                        else
                        {
                            strFailMsg += $"{result.message},";
                        }
                    }
                    if (IsAllTransferStationFail)
                    {
                        this.Agv = Agv;
                        _SetOrderAsFaiiureState("all transfer station fail:" + strFailMsg, ALARMS.No_Transfer_Station_To_Work);
                    }
                }
            }
            else
            {
                if (OrderData.transfer_task_stage == 2)
                {
                    OrderData.From_Slot = "0";
                    if (OrderData.To_Slot == "-1")
                        OrderData.To_Slot = "-2";
                }
                clsAGVSTaskReportResponse result = new clsAGVSTaskReportResponse() { confirm = false, message = "[TransferOrderHandler.StartOrder] error" };
                if (OrderData.bypass_eq_status_check == true)
                {
                    result.confirm = true;
                    result.message = "bypass_eq_status_check";
                }
                else
                {
                    result = await AGVSSerivces.TRANSFER_TASK.StartLDULDOrderReport(OrderData.TaskName, OrderData.From_Station_Tag, Convert.ToInt16(OrderData.From_Slot), OrderData.To_Station_Tag, Convert.ToInt16(OrderData.To_Slot), ACTION_TYPE.Carry, isSourceAGV: OrderData.IsFromAGV);
                }
                if (result.confirm)
                {
                    if (result.ReturnObj != null)
                    {
                        OrderData.To_Slot = result.ReturnObj.ToString();
                    }

                    SECS_TranferInitiatedReport().ContinueWith(async t =>
                    {
                        await MCSCIMService.VehicleAssignedReport(Agv.AgvIDStr, OrderData.TaskName);
                    });

                    if (this.OrderData.IsFromAGV && !Agv.IsCargoExistAndCarrierIDExist())
                    {

                        await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.To_Station_Tag, ACTION_TYPE.Load, false, Agv.Name);
                        await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.From_Station_Tag, ACTION_TYPE.Unload, false, Agv.Name);
                        _SetOrderAsFaiiureState("AGV車上有貨物或有帳籍資料,且來源非AGV時不可執行搬運任務", ALARMS.AGV_NO_Carge_Cannot_Transfer_Cargo_From_AGV_To_Desinte, bypassOrderTransferedCheck: true);
                        return;
                    }
                    await base.StartOrder(Agv);
                }
                else
                {
                    this.Agv = Agv;
                    await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.To_Station_Tag, ACTION_TYPE.Load, false, Agv.Name);
                    await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.From_Station_Tag, ACTION_TYPE.Unload, false, Agv.Name);
                    _SetOrderAsFaiiureState(result.message, result.AlarmCode, bypassOrderTransferedCheck: true);
                }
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

        protected override void _SetOrderAsFinishState()
        {
            this.transportCommand.ResultCode = 0;
            SECS_TransferCompletedReport(alarm: ALARMS.NONE);
            base._SetOrderAsFinishState();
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
            SECS_TransferCompletedReport(alarmCode);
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
