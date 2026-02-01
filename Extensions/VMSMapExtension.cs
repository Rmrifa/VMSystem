using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;

namespace VMSystem.Extensions
{
    public static class VMSMapExtension
    {
        public static string GetDisplayAtCurrentMap(this int tagNumber)
        {
            return tagNumber.GetMapPoint()?.Graph.Display ?? string.Empty;
        }
        public static MapPoint GetMapPoint(this int tagNumber)
        {
            return StaMap.GetPointByTagNumber(tagNumber);
        }

        public static bool IsRackPortStation(this int tagNumber)
        {
            var statationtype = tagNumber.GetMapPoint()?.StationType;
            return statationtype == MapPoint.STATION_TYPE.Buffer || statationtype == MapPoint.STATION_TYPE.Charge_Buffer;
        }
        public static bool IsMainEQStation(this int tagNumber)
        {
            var statationtype = tagNumber.GetMapPoint()?.StationType;
            return statationtype == MapPoint.STATION_TYPE.EQ;
        }
        public static bool IsEntryPointOfWorkStation(this int tagNumber, out IReadOnlyList<MapPoint> workStations)
        {
            workStations = new List<MapPoint>();
            if (!StaMap.TryGetPointByTagNumber(tagNumber, out MapPoint pt))
                return false;
            workStations = pt.TargetWorkSTationsPoints();
            return workStations.Any();
        }

        /// <summary>
        /// 取得該位置鄰近的工作站
        /// </summary>
        /// <param name="mapPt"></param>
        /// <returns></returns>
        public static List<MapPoint> GetNearByWorkStationAndEntryPoint(this MapPoint mapPt)
        {
            bool isNormalPt = mapPt.StationType == MapPoint.STATION_TYPE.Normal;
            if (isNormalPt)
                return mapPt.TargetNormalPoints().SelectMany(pt => pt.TargetWorkSTationsPoints()).ToList();
            else
                return mapPt.TargetNormalPoints().SelectMany(pt => pt.TargetNormalPoints().SelectMany(pt => pt.TargetWorkSTationsPoints())).ToList();
        }

        public static double GetMoveToDistance(this MapPoint fromMapPoint, int destineTag)
        {
            return fromMapPoint.TagNumber.GetMoveToDistance(destineTag);
        }

        public static double GetMoveToDistance(this int fromTag, int destineTag)
        {
            PathFinder pf = new PathFinder();
            var result = pf.FindShortestPath(fromTag, destineTag, new PathFinder.PathFinderOption
            {
                Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                OnlyNormalPoint = false,

            });
            return result == null ? double.MaxValue : result.total_travel_distance;
        }

        public static IReadOnlyList<MapPoint> ToMapPoints(this IEnumerable<clsMapPoint> trajWithTaskModel)
        {
            if (trajWithTaskModel == null || !trajWithTaskModel.Any())
                return new List<MapPoint>();
            return trajWithTaskModel.Select(mpt =>
            {
                MapPoint pt = StaMap.GetPointByTagNumber(mpt.Point_ID).Clone();
                pt.Direction = mpt.Theta;
                return pt;
            }).ToList();
        }
    }
}
