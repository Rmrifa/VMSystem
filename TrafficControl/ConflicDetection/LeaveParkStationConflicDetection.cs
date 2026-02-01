using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Dispatch.Regions;
using VMSystem.Extensions;
using WebSocketSharp;
using static VMSystem.AGV.TaskDispatch.Tasks.MoveTaskDynamicPathPlanV2;

namespace VMSystem.TrafficControl.ConflicDetection
{
    public class LeaveParkStationConflicDetection : LeaveWorkstationConflicDetection
    {
        MapRegion entryPtRegion => DetectPoint.GetRegion();
        public LeaveParkStationConflicDetection(MapPoint DetectPoint, double ThetaOfPridiction, IAGV AGVToDetect) : base(DetectPoint, ThetaOfPridiction, AGVToDetect)
        {
        }


        public override clsConflicDetectResultWrapper Detect()
        {

            if (AGVToDetect.currentMapPoint.IsCharge && AGVToDetect.CurrentRunningTask().ActionType == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Discharge)
                return new clsConflicDetectResultWrapper(DETECTION_RESULT.OK, "AGV Leave CHarge Station NO Need LeaveParkStation Detection");

            //若區域內數量達上限，將預估路徑沒有跟其他車輛衝突
            if (AGVToDetect.NavigationState.NextPathOccupyOfEstimatedPath.Any())
            {

            }
            if (!RegionManager.IsRegionEnterable(this.AGVToDetect, entryPtRegion))
            {
                var _region = RegionManager.GetRegionStateByName(entryPtRegion.Name);
                //在該區域內的車子(位置在該區域內)
                var inRegionRunVehicle = OtherAGV.Where(_agv => _agv.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.RUN && _agv.currentMapPoint.GetRegion().Name == _region.Region.Name).ToList();
                var boolingRegionVehicles = _region.BookingRegionVehicles.Where(agv => OtherAGV.Any(a => a.Name == agv.Name)).ToList();
                //那些尚未實體未進入但booking的車
                var bookingRegionButNotEnterVehicles = boolingRegionVehicles.Where(agv => inRegionRunVehicle.All(_a => _a.Name != agv.Name)).ToList();
                var circleRegionOfEnteryPoint = GetRotationRectangeOfDetectPoint();
                var rectangleRegionOfEnteryPoint = GetRectangleOfDetectPoint();

                //表示有一些車子準備進入該區域
                var otherVehicles = inRegionRunVehicle.Concat(bookingRegionButNotEnterVehicles).ToList();
                var conflicVehicle = otherVehicles.Where(agv => agv.NavigationState.NextPathOccupyOfEstimatedPath.Any(r => r.IsIntersectionTo(circleRegionOfEnteryPoint) || r.IsIntersectionTo(rectangleRegionOfEnteryPoint)));
                if (conflicVehicle == null || !conflicVehicle.Any())
                {
                    logger.Info($"偵測區域內車輛達上限值但是預估路線皆不會與準備從工作站退出的 {this.AGVToDetect.Name} 發生衝突");
                    return new clsConflicDetectResultWrapper(DETECTION_RESULT.OK, "");
                }

                return new clsConflicDetectResultWrapper(DETECTION_RESULT.NG, "")
                {
                    ConflicStatusCode = CONFLIC_STATUS_CODE.CONFLIC_TO_OTHER_NAVIGATING_PATH,
                    Message = $"等待其他車輛通過 {entryPtRegion.Name} 區域"
                };
            }

            return base.Detect();
        }

        // create a new method here
        public bool IsAnyVehiclePassRegionPassible(out List<IAGV> conflicAGVList)
        {
            conflicAGVList = new();

            if (entryPtRegion.RegionType == MapRegion.MAP_REGION_TYPE.UNKNOWN || entryPtRegion.Name.IsNullOrEmpty())
                return false;

            //conflicAGVList = OtherAGV.Where(_agv => _agv.AGVRotaionGeometry.IsIntersectionTo(RectangleOfDetectPoint))
            var _OtherRunningAGV = OtherAGV.Where(agv => agv.taskDispatchModule.OrderExecuteState == clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING)
                                            .ToList();

            // search PassRegionPassible
            conflicAGVList = _OtherRunningAGV.Where(agv => _PassRegionPassible(agv))
                                             .ToList();


            bool _PassRegionPassible(IAGV agv)
            {
                try
                {
                    AGV.clsRegionControlState regionControlState = agv.NavigationState.RegionControlState;
                    if (regionControlState.IsWaitingForEntryRegion && regionControlState.NextToGoRegion.Name == entryPtRegion.Name)
                    {
                        return true;
                    }

                    if (agv.currentMapPoint.StationType != MapPoint.STATION_TYPE.Normal)
                        return false;


                    if (agv.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.RUN && agv.NavigationState.IsWaitingConflicSolve)
                        return false;

                    TaskBase currentTask = agv.CurrentRunningTask();
                    MapPoint nextDestinePt = StaMap.GetPointByTagNumber(agv.CurrentRunningTask().DestineTag);

                    bool isAgvLDULDRunning = agv.CurrentRunningTask().ActionType != AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.None && agv.NavigationState.WorkStationMoveState == VehicleNavigationState.WORKSTATION_MOVE_STATE.BACKWARDING;
                    List<MapPoint> _optimizedPath = new List<MapPoint>();
                    if (isAgvLDULDRunning)
                    {
                        _optimizedPath = agv.CurrentRunningTask().TaskDonwloadToAGV.Homing_Trajectory
                                                                                   .Reverse()
                                                                                   .Select(pt => StaMap.GetPointByTagNumber(pt.Point_ID))
                                                                                   .ToList();
                    }
                    else
                        _optimizedPath = LowLevelSearch.GetOptimizedMapPoints(agv.currentMapPoint, nextDestinePt, null);
                    var regions = _optimizedPath.GetRegions().ToList();
                    if (!regions.Any(rg => rg.Name == entryPtRegion.Name))
                        return false;

                    if (regions.Last().Name == entryPtRegion.Name)
                        return false;
                    else
                    {
                        if (agv.NavigationState.NextNavigtionPoints.Last().GetRegion().Name != entryPtRegion.Name)
                            return false;
                    }


                    return true;
                }
                catch (Exception ex)
                {
                    return true;
                }
            }

            return conflicAGVList.Any() && conflicAGVList.Count() + 1 >= entryPtRegion.MaxVehicleCapacity;
        }

    }
}
