using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using VMSystem.AGV;
using VMSystem.VMS;

namespace VMSystem.TrafficControl.ConflicDetection
{
    public class LeaveChargeStationConflicDetection : ConflicDetectionBase
    {
        public LeaveChargeStationConflicDetection(MapPoint DetectPoint, double ThetaOfPridiction, IAGV AGVToDetect) : base(DetectPoint, ThetaOfPridiction, AGVToDetect)
        {
        }

        public override clsConflicDetectResultWrapper Detect()
        {
            clsConflicDetectResultWrapper baseDetectResult = base.Detect();

            return baseDetectResult;
        }

        protected override IReadOnlyList<IAGV> GetOtherVehicles()
        {
            IEnumerable<IAGV> baseFiltered = base.GetOtherVehicles();
            var chargeDetetionAGVList = baseFiltered.Where(agv => agv.currentMapPoint.StationType != MapPoint.STATION_TYPE.Charge && agv.currentMapPoint.StationType != MapPoint.STATION_TYPE.Charge_Buffer).ToList();
            Console.WriteLine($"chargeDetetionAGVList count:{chargeDetetionAGVList.Count}");
            return chargeDetetionAGVList;
            //return baseFiltered.SkipWhile(agv => agv.currentMapPoint.IsCharge && agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING);
        }

    }
}
