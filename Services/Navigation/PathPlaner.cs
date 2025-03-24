using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Extensions;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.PathFinder;

namespace VMSystem.Services.Navigation
{
    public class PathPlaner
    {

        public async Task<(PathPlanResultWrapper? shortestPathWrapper, PathPlanResultWrapper? secondaryPathWrapper)> GetPathPlanResult(IAGV owner, int source, int destine)
        {
            PathFinder pathFinder = new PathFinder();

            var pathFindOptionOfShortestPath = new PathFinder.PathFinderOption
            {
                Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                OnlyNormalPoint = true,
                Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE,
                ConstrainTags = _GetConstrainOfShorestPath(owner)
            };

            var pathFindOptionOfSecondayPath = new PathFinder.PathFinderOption
            {
                Algorithm = PathFinder.PathFinderOption.ALGORITHM.DFS,
                OnlyNormalPoint = true,
                Strategy = PathFinder.PathFinderOption.STRATEGY.SHORST_DISTANCE,
                ConstrainTags = _GetConstrainOfSecondaryPath(owner)
            };
            PathPlanResultWrapper? shortestPathResultWrapper = null;
            PathPlanResultWrapper? secondaryPathReusltWrapper = null;

            try
            {
                clsPathInfo shorestPathReuslt = pathFinder.FindShortestPath(source, destine, pathFindOptionOfShortestPath);
                shortestPathResultWrapper = GetPathResultWrapper(shorestPathReuslt, owner);
            }
            catch (Exception)
            {

            }
            try
            {
                clsPathInfo secondaryPathReuslt = pathFinder.FindShortestPath(source, destine, pathFindOptionOfSecondayPath);

                var pathes = pathFinder.FindPathes(source, destine, pathFindOptionOfSecondayPath);

                List<PathPlanResultWrapper> warppers=pathes.Select(p => GetPathResultWrapper(p, owner)).Where(p=>p.conflicPoints.Count<2 && p.path.Count>1).OrderBy(p=>p.totalDistance).ToList();

                secondaryPathReusltWrapper = warppers.FirstOrDefault();
                //secondaryPathReusltWrapper = GetPathResultWrapper(secondaryPathReuslt, owner);
            }
            catch (Exception)
            {
            }
            return (shortestPathResultWrapper, secondaryPathReusltWrapper);
        }

        private List<int> _GetConstrainOfShorestPath(IAGV owner)
        {
            return owner.GetForbidPassTagByAGVModel().ToList();
        }
        private List<int> _GetConstrainOfSecondaryPath(IAGV owner)
        {
            List<int> constrains = new List<int>();
            var neverUnReachablePointTags = owner.GetForbidPassTagByAGVModel().ToList();
            constrains.AddRange(neverUnReachablePointTags);

            List<int> otherVehicleCurrentTags = VMSManager.AllAGV.FilterOutAGVFromCollection(owner).Select(agv => agv.currentMapPoint.TagNumber).ToList();
            constrains.AddRange(otherVehicleCurrentTags);
            return constrains;
        }


        private PathPlanResultWrapper GetPathResultWrapper(clsPathInfo pathInfo, IAGV owner)
        {
            var otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(owner).ToList();
            owner.NavigationState.UpdateNavigationPointsForPathCalculation(pathInfo.stations);
            var pathCoveryRegions = owner.NavigationState.NextPathOccupyRegionsForPathCalculation;
            List<MapRectangle> conflicPathRegion = new List<MapRectangle>();
            List<IAGV> conflicVehicles = new List<IAGV>();
            foreach (MapRectangle pathRegion in pathCoveryRegions)
            {
                foreach (var _agv in otherVehicles)
                {
                    var conflicRegion = _agv.NavigationState.NextPathOccupyRegionsWithRealTimeGeogmery.FirstOrDefault(_pathRegion => _pathRegion.IsIntersectionTo(pathRegion));
                    if (conflicRegion != null)
                    {
                        conflicVehicles.Add(_agv);
                        conflicPathRegion.Add(pathRegion);
                    }
                }
            }
            PathPlanResultWrapper resultWrapper = new PathPlanResultWrapper();

            resultWrapper.path = pathInfo.stations;
            resultWrapper.totalDistance = pathInfo.total_travel_distance;
            resultWrapper.owner = owner;
            resultWrapper.conflicPoints = conflicPathRegion.SelectMany(rec => new MapPoint[2] { rec.StartPoint, rec.EndPoint }).DistinctBy(p => p.TagNumber).ToList();
            resultWrapper.conflicVehicles = conflicVehicles.DistinctBy(v => v.Name).ToList();
            return resultWrapper;
        }
    }

}
