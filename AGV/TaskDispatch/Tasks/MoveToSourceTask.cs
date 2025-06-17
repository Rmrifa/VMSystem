using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using AGVSystemCommonNet6.Microservices.ResponseModel;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    public class MoveToSourceTask : MoveTaskDynamicPathPlanV3
    {
        public MoveToSourceTask()
        {
        }

        public MoveToSourceTask(IAGV Agv, clsTaskDto orderData) : base(Agv, orderData)
        {
        }

        public MoveToSourceTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }

        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.Traveling_To_Source;

        internal override async Task<(bool confirmed, ALARMS alarm_code, string message)> DistpatchToAGV()
        {
            if (!OrderData.bypass_eq_status_check)
            {
                if (this.Agv.IsAGVHasCargoOrHasCargoID(out string cstID) == true)
                    OrderData.Actual_Carrier_ID = this.Agv.states.CSTID[0];
                clsAGVSTaskReportResponse response = await VMSystem.Services.AGVSServicesTool.LoadUnloadActionStartReport(OrderData, this, isStartLDULDAction: false);
                if (response.confirm == false)
                    return (response.confirm, response.AlarmCode, response.message);
            }
            (bool confirmed, ALARMS alarm_code, string message) result = await base.DistpatchToAGV();
            return result;
        }
    }

    public class MoveToTrasnsferStationAsSourceTask : MoveToSourceTask
    {
        public override VehicleMovementStage Stage { get; set; } = VehicleMovementStage.Traveling_To_Transfer_Station_Source;

        public MoveToTrasnsferStationAsSourceTask(IAGV Agv, clsTaskDto orderData) : base(Agv, orderData)
        {
        }

        public MoveToTrasnsferStationAsSourceTask(IAGV Agv, clsTaskDto orderData, SemaphoreSlim taskTbModifyLock) : base(Agv, orderData, taskTbModifyLock)
        {
        }


        public override async Task SendTaskToAGV()
        {
            finalMapPoint = StaMap.GetPointByTagNumber(OrderData.TransferFromTag).TargetNormalPoints().First();
            DestineTag = finalMapPoint.TagNumber;
            await StartNavigation(finalMapPoint);
            //await Task.Delay(500);
        }

    }
}
