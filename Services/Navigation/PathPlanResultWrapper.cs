using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;

namespace VMSystem.Services.Navigation
{
    public class PathPlanResultWrapper
    {
        public IAGV owner;
        public List<MapPoint> path { get; set; } = new List<MapPoint>();
        public List<MapPoint> conflicPoints { get; set; } = new List<MapPoint>();
        public List<IAGV> conflicVehicles { get; set; } = new List<IAGV>();

        public double totalDistance { get; set; } = double.MaxValue;
        public bool isRotateToForwardNextPtAllow(out double forwardAngle)
        {
            forwardAngle = 0;

            if (path == null || !path.Any() || path.Count() < 2)
                return false;


            int agvCurrentTag = owner.currentMapPoint.TagNumber;
            int indexOfAgvCurrentTag = path.FindIndex(pt => pt.TagNumber == agvCurrentTag);
            var pathToNext = path.Skip(indexOfAgvCurrentTag).Take(2).ToList();
            if (pathToNext.Count != 2)
                return false;

            forwardAngle = Tools.CalculationForwardAngle(pathToNext[0], pathToNext[1]);
            double agvRotateAngle = Tools.CalculateTheateDiff(forwardAngle, owner.states.Coordination.Theta);

            if (agvRotateAngle < 15)
                return false;

            var otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(owner).ToList();

            var agvRotationArea = owner.currentMapPoint.GetCircleArea(ref owner);

            bool conflicWhenRoation = otherVehicles.Any(vehicle => vehicle.NavigationState.NextPathOccupyRegionsWithRealTimeGeogmery.Any(reg => reg.IsIntersectionTo(agvRotationArea)));

            return !conflicWhenRoation;
        }
        public List<MapPoint> movablePath
        {
            get
            {
                try
                {

                    if (path == null || !path.Any())
                        return null;

                    if (!conflicPoints.Any())
                        return GetPathToGoFirstTrafficControlPt(path);

                    MapPoint? firstConsflicPt = path.FirstOrDefault(pt => conflicPoints.Select(p => p.TagNumber).ToList().Contains(pt.TagNumber));
                    int index = path.IndexOf(firstConsflicPt);
                    if (index == 0)
                        return null;

                    try
                    {

                        var lastNonVirtualPt = path.ToList().Last(pt => !pt.IsVirtualPoint && pt.SpinMode != 1 && path.IndexOf(pt) < index);
                        int indexOfLastNonVirtualPT = path.IndexOf(lastNonVirtualPt);
                        return GetPathToGoFirstTrafficControlPt(path.Take(indexOfLastNonVirtualPT + 1).ToList());

                    }
                    catch (InvalidOperationException ex)
                    {
                        return path.Take(1).ToList();
                    }
                    List<MapPoint> GetPathToGoFirstTrafficControlPt(List<MapPoint> path)
                    {
                        int index = path.Skip(1).ToList().FindIndex(p => !p.IsVirtualPoint && p.IsTrafficCheckPoint);
                        if (index < 0)
                            return path;
                        var ret = path.Take(index + 2).ToList();
                        return ret;
                    }
                }

                catch (Exception ex)
                {
                    return null;
                }
            }
        }

    }
}
