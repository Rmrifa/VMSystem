using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.ResponseModel;
using static SQLite.SQLite3;
using AGVSystemCommonNet6.Microservices.ResponseModel;
using RosSharp.RosBridgeClient.MessageTypes.Geometry;
using AGVSystemCommonNet6;
using AGVSystemCommonNet6.DATABASE;

namespace VMSystem.AGV.TaskDispatch.OrderHandler
{
    public class LoadOrderHandler : OrderHandlerBase
    {
        public LoadOrderHandler() : base() { }
        public LoadOrderHandler(SemaphoreSlim taskTbModifyLock) : base(taskTbModifyLock)
        {
        }

        public override ACTION_TYPE OrderAction => ACTION_TYPE.Load;
        protected override async Task HandleAGVActionFinishFeedback()
        {
            await base.HandleAGVActionFinishFeedback();
        }
        public override async Task StartOrder(IAGV Agv)
        {
            if (!Agv.IsAGVHasCargoOrHasCargoID(out string cstID))
            {
                _SetOrderAsFaiiureState("AGV車上沒有貨物或有帳籍資料時不可執行放貨任務", ALARMS.CANNOT_DISPATCH_UNLOAD_TASK_WHEN_AGV_HAS_CARGO);
                return;
            }
            else
                OrderData.Carrier_ID = Agv.states.CSTID[0];


            clsAGVSTaskReportResponse result = new clsAGVSTaskReportResponse() { confirm = false, message = "[LoadOrderHandler.StartOrder] error" };
            if (OrderData.bypass_eq_status_check == true)
            {
                result.confirm = true;
                result.message = "bypass_eq_status_check";
            }
            else
            {
                if (OrderData.need_change_agv)
                    result = await AGVSSerivces.TRANSFER_TASK.StartLDULDOrderReport(OrderData.TaskName, OrderData.From_Station_Tag, Convert.ToInt16(OrderData.From_Slot), OrderData.TransferToTag, 0, ACTION_TYPE.Load);
                else
                    result = await AGVSSerivces.TRANSFER_TASK.StartLDULDOrderReport(OrderData.TaskName, OrderData.From_Station_Tag, Convert.ToInt16(OrderData.From_Slot), OrderData.To_Station_Tag, Convert.ToInt16(OrderData.To_Slot), ACTION_TYPE.Load);
            }
            if (result.confirm)
            {
                await base.StartOrder(Agv);
            }
            else
            {
                _SetOrderAsFaiiureState("LoadOrder Start Fail, Reason:" + result.message, result.AlarmCode);
            }
        }


        protected override void _SetOrderAsFinishState(bool isLoadAtTransferStation = false)
        {
            base._SetOrderAsFinishState(isLoadAtTransferStation);

            if (isLoadAtTransferStation)
            {
                Task.Delay(1000).ContinueWith(t =>
                {
                    OrderData.Action = ACTION_TYPE.Carry;
                    OrderData.From_Station = OrderData.TransferFromTag.ToString();
                    OrderData.From_Slot = "0";
                    OrderData.need_change_agv = false;
                    OrderData.isVehicleAssignedChanged = false;
                    OrderData.isOrderReStartAtTransferStation = false;
                    OrderData.DesignatedAGVName = string.Empty;
                    OrderData.State = TASK_RUN_STATUS.WAIT;
                    AGVSSerivces.DATABASE.ModifyTaskDto(OrderData);
                });
            }
        }

        protected override async Task ActionsWhenOrderCancle()
        {
            Task.Run(async () =>
            {
                try
                {
                    var response = await AGVSSerivces.TRANSFER_TASK.LoadUnloadActionFinishReport(OrderData.TaskName, OrderData.To_Station_Tag, ACTION_TYPE.Load, false, Agv.Name);
                    log("LoadOrderHandler-ActionsWhenOrderCancle :" + response.ToJson());
                }
                catch (Exception ex)
                {
                    log(ex);
                    throw ex;

                }
            });

        }

    }
}
