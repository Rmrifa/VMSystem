using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using System.Drawing;
using VMSystem.AGV;
using VMSystem.Extensions;
using static AGVSystemCommonNet6.MAP.MapTools;

namespace VMSystem.TrafficControl.ConflicDetection
{
    /// <summary>
    /// 進出工作站衝突檢測 (Enter Work Station Detection)
    /// </summary>
    public class EnterWorkStationDetection : ConflicDetectionBase
    {
        public EnterWorkStationDetection(MapPoint DetectPoint, double ThetaOfPridiction, IAGV AGVToDetect) : base(DetectPoint, ThetaOfPridiction, AGVToDetect)
        {
        }

        protected override IReadOnlyList<IAGV> GetOtherVehicles()
        {
            return base.GetOtherVehicles().Where(agv => agv.currentMapPoint.StationType == MapPoint.STATION_TYPE.Normal)
                                          .Where(agv => agv.CurrentRunningTask().ActionType == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.None)
                                          .ToList();
        }
        public override clsConflicDetectResultWrapper Detect()
        {
            //偵測是否有其他車輛會通過二次定位=>工作站之間即可


            PointF start = new PointF((float)this.AGVToDetect.states.Coordination.X, (float)this.AGVToDetect.states.Coordination.Y);
            PointF end = new PointF((float)this.DetectPoint.X, (float)this.DetectPoint.Y);

            MapPoint agvCurrentPT = AGVToDetect.currentMapPoint;
            MapPoint workStationPT = this.DetectPoint;

            //先過濾出 AGV目前位置->工作站這條路是否有其他車輛當前路徑任一路段會經過十字交叉或 T 字交叉 或
            var crossVehicle = OtherAGV.Where(agv =>
            {
                var _pathPts = agv.NavigationState.NextNavigtionPoints;
                for (int i = 0; i < _pathPts.Count - 1; i++)
                {
                    var startPt = _pathPts[i];
                    var endPt = _pathPts[i + 1];
                    SegmentRelation[] crossRelations = new SegmentRelation[]
                    {
                                                               SegmentRelation.Cross,
                                                               SegmentRelation.T_Intersection,
                                                               SegmentRelation.Touch_Endpoint,
                                                               SegmentRelation.Collinear_Overlap
                    };
                    SegmentRelation relationOfThisPath = MapTools.GetSegmentRelation(agvCurrentPT, workStationPT, startPt, endPt);
                    if (crossRelations.Contains(relationOfThisPath))
                        return true;
                }
                return false;
            }).ToList();

            if (!crossVehicle.Any())
                return new clsConflicDetectResultWrapper(DETECTION_RESULT.OK, "");

            MapRectangle pathRectangle = Tools.CreatePathRectangle(start, end, (float)(AGVToDetect.options.VehicleWidth / 100.0), (float)(AGVToDetect.options.VehicleLength / 100.0));

            List<IAGV> conflicVehicles = crossVehicle.Where(agv => agv.NavigationState.NextPathOccupyRegions.Any(rect => rect.IsIntersectionTo(pathRectangle))).ToList();
            if (conflicVehicles.Any())
            {
                string agvNames = conflicVehicles.GetNames();
                return new clsConflicDetectResultWrapper(DETECTION_RESULT.NG, $"等待{agvNames}通過..")
                {
                    ConflicToAGVList = conflicVehicles
                };
            }
            else
            {
                return new clsConflicDetectResultWrapper(DETECTION_RESULT.OK, "");
            }
        }
    }
}
