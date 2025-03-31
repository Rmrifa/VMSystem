using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.TrafficControl;

namespace VMSystem.Extensions
{
    public static class MapExtensions
    {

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
    }
}
