using AGVSystemCommonNet6;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using System.Drawing;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.PathFinder;

namespace VMSystem.Services.Navigation
{
    public class PathPlaner
    {

        public async Task<(PathPlanResultWrapper? shortestPathWrapper, PathPlanResultWrapper? secondaryPathWrapper)> GetPathPlanResult(IAGV owner, int source, int destine)
        {
            PathFinder pathFinder = new PathFinder();
            var algorithm = TrafficControlCenter.TrafficControlParameters.Navigation.PathPlanAlgorithm;
            var pathFindOptionOfShortestPath = new PathFinder.PathFinderOption
            {
                Algorithm = algorithm,
                OnlyNormalPoint = true,
                Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE,
                ConstrainTags = _GetConstrainOfShorestPath(owner)
            };

            var pathFindOptionOfSecondayPath = new PathFinder.PathFinderOption
            {
                Algorithm = algorithm,
                OnlyNormalPoint = true,
                Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE,
                ConstrainTags = _GetConstrainOfSecondaryPath(owner).Where(pt => pt != destine && pt != source).ToList()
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
                secondaryPathReusltWrapper = GetPathResultWrapper(secondaryPathReuslt, owner);
            }
            catch (Exception)
            {
            }
            return (shortestPathResultWrapper, secondaryPathReusltWrapper);
        }

        private List<int> _GetConstrainOfShorestPath(IAGV owner)
        {
            return _GetNeverUsableConstrains(owner);
        }
        private List<int> _GetConstrainOfSecondaryPath(IAGV owner)
        {
            List<int> constrains = new List<int>();
            var neverUnReachablePointTags = _GetNeverUsableConstrains(owner);
            constrains.AddRange(neverUnReachablePointTags);

            List<int> otherVehicleCurrentTags = VMSManager.AllAGV.FilterOutAGVFromCollection(owner).Select(agv => agv.currentMapPoint.TagNumber).ToList();
            constrains.AddRange(otherVehicleCurrentTags);

            List<int> registedTags = StaMap.RegistDictionary.Where(pair => pair.Value.RegisterAGVName != owner.Name).Select(p => p.Key).ToList();
            constrains.AddRange(registedTags);
            return constrains;
        }


        private List<int> _GetNeverUsableConstrains(IAGV owner)
        {
            var neverUnReachablePointTags = owner.GetForbidPassTagByAGVModel().ToList();

            var hasPtConstrainRegions = StaMap.Map.Regions.Where(reg => reg.PathOnlyUseForTagsWhenVehicleFromOutsideRegion.Any());
            int destineTag = owner.CurrentRunningTask().DestineTag;
            var agvCurrnetRegion = owner.currentMapPoint.GetRegion();
            var canNotPassToRegions = hasPtConstrainRegions.Where(reg => reg.Name != agvCurrnetRegion.Name && !reg.PathOnlyUseForTagsWhenVehicleFromOutsideRegion.Contains(destineTag));

            neverUnReachablePointTags.AddRange(canNotPassToRegions.SelectMany(reg => reg.GetPointsInRegion().Select(pt => pt.TagNumber)));

            return neverUnReachablePointTags;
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
                        bool isConflicPtIsAGVCurrentTag = pathRegion.StartPoint.TagNumber == pathRegion.EndPoint.TagNumber && pathRegion.StartPoint.TagNumber == owner.currentMapPoint.TagNumber;
                        // 如果衝突的車輛正在等待退出工作站，旋轉若不會與其當前站點的body region干涉，也是做不干涉
                        if (isConflicPtIsAGVCurrentTag && !isRotationConclifTo(owner, _agv))
                        {
                            continue;
                        }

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

        private bool isRotationConclifTo(IAGV checkRotationAgv, IAGV refAgv)
        {
            double sideLen = checkRotationAgv.NavigationState.lengthWithExpand;
            var rotationRegion = Tools.CreateSquare(new PointF(), sideLen);

            bool isConflic = refAgv.AGVCurrentPointGeometery.IsIntersectionTo(rotationRegion);

            return isConflic;
        }
    }

}
