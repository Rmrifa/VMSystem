using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;

namespace VMSystem.Services.Navigation
{
    public class PathPlanResultWrapper
    {
        public IAGV owner;
        public List<MapPoint> path { get; set; } = new List<MapPoint>();
        public List<MapPoint> conflicPoints { get; set; } = new List<MapPoint>();
        public List<IAGV> conflicVehicles { get; set; } = new List<IAGV>();

        public double totalDistance { get; set; } = double.MaxValue;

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
                        int index = path.Skip(1).ToList().FindIndex(p => p.IsTrafficCheckPoint);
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
