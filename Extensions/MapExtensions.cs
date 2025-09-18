using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using AGVSystemCommonNet6.Notify;
using Microsoft.Data.SqlClient.Server;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using static AGVSystemCommonNet6.DATABASE.DatabaseCaches;

namespace VMSystem.Extensions
{
    public static class MapExtensions
    {

        public static List<MapPoint> GetEntryPointsOfWorkStation(this MapPoint workStation)
        {
            int workStationIndex = StaMap.GetIndexOfPoint(workStation);

            List<MapPoint> entryPoints = StaMap.Map.Segments.Where(path => path.EndPtIndex == workStationIndex)
                                                            .Select(path => StaMap.GetPointByIndex(path.StartPtIndex))
                                                            .ToList();

            return entryPoints;
        }

        public static bool TryRemovePathDynamic(this Map refMap, MapPath path)
        {
            var startPt = StaMap.GetPointByIndex(path.StartPtIndex);
            var endPt = StaMap.GetPointByIndex(path.EndPtIndex);
            (bool confirmed, MapPath? rmPath) = refMap.TryRemovePathDynamic(startPt, endPt);
            return confirmed;
        }


        public static (bool removed, MapPath? path) TryRemovePathDynamic(this Map refMap, MapPoint fromPt, MapPoint toPt)
        {
            try
            {
                string pathID = $"{fromPt.GetIndexOfPoint(ref refMap)}_{toPt.GetIndexOfPoint(ref refMap)}";
                var path = refMap.Segments.FirstOrDefault(_path => _path.PathID == pathID);
                if (path == null)
                    return (false, null);
                bool removed = refMap.Segments.Remove(path);
                return (removed, path);
            }
            catch (Exception ex)
            {
                return (false, null);
            }
            finally
            {
            }
        }
        internal static bool AddPathDynamic(this Map refMap, MapPath path)
        {
            try
            {
                var existPath = refMap.Segments.FirstOrDefault(_path => _path.PathID == path.PathID);
                if (existPath != null)
                    refMap.Segments.Remove(existPath);
                refMap.Segments.Add(path);
                return true;
            }
            catch (Exception ex)
            {
                return false;
            }
            finally
            {
            }
        }
        public static int GetIndexOfPoint(this MapPoint mapPoint, ref Map map)
        {
            try
            {
                int index = map.Points.FirstOrDefault(k => k.Value.TagNumber == mapPoint.TagNumber).Key;
                return index;
            }
            catch (Exception ex)
            {
                return -1;
            }
        }

        /// <summary>
        /// 取得站點設置的所有註冊點
        /// </summary>
        /// <param name="parentPoint"></param>
        /// <returns></returns>
        public static List<MapPoint> GetRegistPoints(this MapPoint parentPoint)
        {
            return parentPoint.RegistsPointIndexs.Select(index => StaMap.GetPointByIndex(index))
                                                 .ToList();
        }

        public static MapCircleArea GetCircleArea(this MapPoint point, ref IAGV refAGv, double sizeRatio = 1)
        {
            float length = (float)(refAGv.NavigationState.lengthWithExpand * sizeRatio);
            float width = (float)(refAGv.NavigationState.widthWithExpand * sizeRatio);
            return new MapCircleArea(length, width, new System.Drawing.PointF((float)point.X, (float)point.Y));
        }

        /// <summary>
        /// 取得點位所在的區域
        /// </summary>
        /// <param name="pt"></param>
        /// <returns></returns>
        public static MapRegion GetRegion(this MapPoint pt)
        {
            return pt.GetRegion(StaMap.Map);
        }


        /// <summary>
        /// 是否與XY軸線平行
        /// </summary>
        /// <returns></returns>
        public static double closestAxisAngle(this double angle)
        {
            List<double> axisAngles = new List<double>() { 0, 90, 180, -180, -90 };
            var ThetaDiffofAxis = axisAngles.ToDictionary(axisAngle => axisAngle, axisAngle => Tools.CalculateTheateDiff(axisAngle, angle));
            ThetaDiffofAxis = ThetaDiffofAxis.OrderBy(pair => pair.Value).ToDictionary(p => p.Key, p => p.Value);
            return ThetaDiffofAxis.First().Key;
        }

        public static bool IsParaellToAnyAxis(this double angle)
        {
            List<double> axisAngles = new List<double>() { 0, 90, 180, -180, -90 };
            return axisAngles.Any(axisAngle => Tools.CalculateTheateDiff(axisAngle, angle) < 10);
        }

        /// <summary>
        /// 嘗試解除註冊那些不應該被註冊的點位
        /// </summary>
        /// <param name="vehicle"></param>
        /// <param name="unregistedPoints"></param>
        /// <returns></returns>
        public static bool TryUnRegistNoNeedToRegistPointsOfVehicle(this IAGV vehicle, out List<MapPoint> unregistedPoints)
        {
            lock (vehicle.NavigationState.NextNavigtionPoints)
            {

                unregistedPoints = new();
                var allRegistedPointsOfVehicle = vehicle.GetRegistedPoints();

                unregistedPoints = allRegistedPointsOfVehicle.Where(pt => pt.TagNumber != 0 && pt.IsShouldBeUnregistedBySpeficVehicleCheck(vehicle)).ToList();

                bool anyPtsNeedToUnregised = unregistedPoints.Any();

                if (!anyPtsNeedToUnregised)
                    return false;

                StaMap.UnRegistPoints(vehicle.Name, unregistedPoints.ToList());
                vehicle.NavigationState.RemoveMissTagPtOfNextNavigationPoints(unregistedPoints.GetTagCollection().ToList());

                string logMessage = $"更新導航路徑-已將 [{vehicle.Name}] 殘留不應該註冊的點位解除註冊!({string.Join(",", unregistedPoints.Select(pt => pt.TagNumber))})";
                vehicle.CurrentRunningTask()?.LogInfoAsync(logMessage, false);
                //NotifyServiceHelper.WARNING(logMessage);

                return true;
            }
        }

        /// <summary>
        /// 該點位是否應該是被解除註冊(miss tag)
        /// </summary>
        /// <param name="point"></param>
        /// <param name="vehicle"></param>
        /// <returns></returns>
        public static bool IsShouldBeUnregistedBySpeficVehicleCheck(this MapPoint point, IAGV vehicle)
        {
            if (point == null)
                return true;
            if (vehicle == null)
                return false;

            List<MapPoint> allNavigatingPt = vehicle.NavigationState.NextNavigtionPoints.ToList();
            List<MapPoint> allSubRegistPointOfNavigatingPt = allNavigatingPt.SelectMany(pt => pt.GetRegistPoints()).ToList();
            //combine 
            List<int> allNeedToRegistingPointsTags = allNavigatingPt.Union(allSubRegistPointOfNavigatingPt).Select(pt => pt.TagNumber).ToList();
            allNeedToRegistingPointsTags.Add(vehicle.currentMapPoint.TagNumber);
            allNeedToRegistingPointsTags = allNeedToRegistingPointsTags.Union(vehicle.currentMapPoint.GetRegistPoints().Select(pt => pt.TagNumber).ToList()).ToList();

            return !allNeedToRegistingPointsTags.Contains(point.TagNumber);
        }
    }
}
