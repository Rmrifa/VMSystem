using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch.Model;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using NLog;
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
        public class PlanerOptions
        {
            public bool SecondaryPathConstrainIncloudePathesOccupied = false;
            public Map speficMap;
        }

        private Map mapUse = null;
        private Logger logger = LogManager.GetCurrentClassLogger();
        public readonly PlanerOptions options;

        public PathPlaner(Map mapUse, PlanerOptions options = null)
        {
            this.options = options ?? new PlanerOptions();
            this.mapUse = mapUse;
        }

        public async Task<(PathPlanResultWrapper? shortestPathWrapper, PathPlanResultWrapper? secondaryPathWrapper)> GetPathPlanResult(IAGV owner, int source, int destine, bool isGetShortPathWithoutConsiderConstrain = false, bool isNoRotationAtDestine = false)
        {
            if (destine <= 0)
            {
                destine = source;
            }
            TryRemovePathJustOpendForSpeficTag(mapUse, destine, out List<MapPath> _removedPathListByJustOpenForSpeficTagCheck);

            PathFinder pathFinder = new PathFinder();
            var algorithm = TrafficControlCenter.TrafficControlParameters.Navigation.PathPlanAlgorithm;
            var pathFindOptionOfShortestPath = new PathFinder.PathFinderOption
            {
                Algorithm = algorithm,
                OnlyNormalPoint = true,
                Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE,
                ConstrainTags = isGetShortPathWithoutConsiderConstrain ? new() : _GetConstrainOfShorestPath(owner),
                MapUse = mapUse
            };

            var pathFindOptionOfSecondayPath = new PathFinder.PathFinderOption
            {
                Algorithm = algorithm,
                OnlyNormalPoint = true,
                Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE,
                ConstrainTags = _GetConstrainOfSecondaryPath(owner).Where(pt => pt != destine && pt != source).ToList(),
                MapUse = mapUse
            };

            PathPlanResultWrapper? shortestPathResultWrapper = null;
            PathPlanResultWrapper? secondaryPathReusltWrapper = null;

            try
            {
                clsPathInfo shorestPathReuslt = pathFinder.FindShortestPath(source, destine, pathFindOptionOfShortestPath);
                shortestPathResultWrapper = GetPathResultWrapper(shorestPathReuslt, owner, destine, isNoRotationAtDestine);
            }
            catch (Exception)
            {

            }

            //復原關閉路徑
            foreach (var _path in _removedPathListByJustOpenForSpeficTagCheck)
            {
                mapUse.AddPathDynamic(_path);
            }

            List<MapPath> _ocuupiedPathByOtherVehicles = new List<MapPath>();

            try
            {
                if (options.SecondaryPathConstrainIncloudePathesOccupied)
                {
                    //其他車輛目前佔據的路線動態關閉
                    _ocuupiedPathByOtherVehicles = GetPathesOcuupiedByOtherVehicles(owner);
                    foreach (var _path in _ocuupiedPathByOtherVehicles)
                        mapUse.TryRemovePathDynamic(_path);

                    // 指向所有在設備內之車輛其進入點的路線動態關閉?

                }

                clsPathInfo secondaryPathReuslt = pathFinder.FindShortestPath(source, destine, pathFindOptionOfSecondayPath);
                secondaryPathReusltWrapper = GetPathResultWrapper(secondaryPathReuslt, owner, destine, isNoRotationAtDestine);

            }
            catch (Exception)
            {
            }
            finally
            {
                //復原關閉路徑
                foreach (var _path in _ocuupiedPathByOtherVehicles)
                {
                    mapUse.AddPathDynamic(_path);
                }
            }
            return (shortestPathResultWrapper, secondaryPathReusltWrapper);
        }

        private void TryRemovePathJustOpendForSpeficTag(Map mapUse, int destine, out List<MapPath> _removedPathList)
        {
            _removedPathList = new List<MapPath>();
            try
            {

                List<MapPath> hasSetJustOpenForPathes = mapUse.Segments.Where(path => path.JustOpenForGoals.Any()).ToList();

                var needClosePathes = hasSetJustOpenForPathes.Where(path => !path.JustOpenForGoals.Contains(destine)).ToList();

                foreach (var item in needClosePathes)
                {
                    bool _removed = mapUse.TryRemovePathDynamic(item);
                    _removedPathList.Add(item);
                }

                var oriPathNum = StaMap.Map.Segments.Count();
            }
            catch (Exception ex)
            {
                logger.Error(ex, "[TryRemovePathJustOpendForSpeficTag] exception message:" + ex.Message);
            }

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

            var hasPtConstrainRegions = mapUse.Regions.Where(reg => reg.PathOnlyUseForTagsWhenVehicleFromOutsideRegion.Any()).ToList();
            int destineTag = owner.CurrentRunningTask().DestineTag;
            var agvCurrnetRegion = owner.currentMapPoint.GetRegion();
            List<MapRegion> canNotPassToRegions = hasPtConstrainRegions.Where(reg => reg.RegionType != MapRegion.MAP_REGION_TYPE.UNKNOWN && reg.Name != agvCurrnetRegion.Name && !reg.PathOnlyUseForTagsWhenVehicleFromOutsideRegion.Contains(destineTag))
                                                                          .ToList();

            neverUnReachablePointTags.AddRange(canNotPassToRegions.SelectMany(reg => reg.GetPointsInRegion().Select(pt => pt.TagNumber)).ToList());

            return neverUnReachablePointTags;
        }

        private PathPlanResultWrapper GetPathResultWrapper(clsPathInfo pathInfo, IAGV owner, int destine, bool isNoRotationAtDestine = false)
        {
            try
            {
                var otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(owner).ToList();
                owner.NavigationState.UpdateNavigationPointsForPathCalculation(pathInfo.stations);
                var pathCoveryRegions = owner.NavigationState.NextPathOccupyRegionsForPathCalculation;
                List<MapRectangle> conflicPathRegion = new List<MapRectangle>();
                List<IAGV> conflicVehicles = new List<IAGV>();

                foreach (MapRectangle pathRegion in pathCoveryRegions)
                {
                    bool _isDestineRegion = (pathRegion.StartPoint.TagNumber == pathRegion.EndPoint.TagNumber) && pathRegion.EndPoint.TagNumber == destine;
                    if (isNoRotationAtDestine && _isDestineRegion && pathRegion.IsForRotation)
                    {
                        continue;
                    }
                    foreach (var _agv in otherVehicles)
                    {
                        var conflicRegion = _agv.NavigationState.NextPathOccupyRegionsWithRealTimeGeogmery.FirstOrDefault(_pathRegion => _pathRegion.IsIntersectionTo(pathRegion));
                        if (conflicRegion != null)
                        {

                            bool isConflicByRotaionWithcClicAgvIsWaitingForLeaveWorkStationButNoBodyOverlapAcutally = (pathRegion.IsForRotation || pathRegion.StartPoint.TagNumber == pathRegion.EndPoint.TagNumber)
                                                                                                                        && _agv.NavigationState.IsWaitingForLeaveWorkStation
                                                                                                                        && !GetRotationGeomtryOfAgvAtSpeficPt(owner, pathRegion.StartPoint).IsIntersectionTo(_agv.AGVRealTimeGeometery);
                            if (isConflicByRotaionWithcClicAgvIsWaitingForLeaveWorkStationButNoBodyOverlapAcutally)
                            {
                                continue;
                            }

                            bool isConflicPtIsAGVCurrentTag = pathRegion.StartPoint.TagNumber == pathRegion.EndPoint.TagNumber && pathRegion.StartPoint.TagNumber == owner.currentMapPoint.TagNumber;
                            bool isSinglePtConflic = pathRegion.StartPoint.TagNumber == pathRegion.EndPoint.TagNumber;//旋轉點

                            if (isSinglePtConflic && _agv.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING
                                && _agv.currentMapPoint.StationType != MapPoint.STATION_TYPE.Normal && !_agv.AGVCurrentPointGeometery.IsIntersectionTo(GetRotationGeomtryOfAgvAtSpeficPt(owner, pathRegion.StartPoint)))
                            {
                                continue;
                            }

                            // 如果衝突的車輛正在等待退出工作站，旋轉若不會與其當前站點的body region干涉，也是做不干涉
                            if (isConflicPtIsAGVCurrentTag && _agv.main_state != clsEnums.MAIN_STATUS.RUN && !isRotationConclifTo(owner, _agv))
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
            catch (Exception ex)
            {
                throw;
            }
        }

        public static MapCircleArea GetRotationGeomtryOfAgvAtSpeficPt(IAGV owner, MapPoint point)
        {
            return Tools.CreateCircleArea(ref owner, point);
            //return Tools.CreateSquare(point, owner.NavigationState.rotationSquareSideLen);
        }

        public static MapRectangle GetRectangleGeomtryWithExpandOfAgvAtSpeficPt(IAGV owner, clsCoordination ptCoordination, bool useExpandSize = true)
        {
            double width = useExpandSize ? owner.NavigationState.widthWithExpand : owner.NavigationState.vehicleWidth;
            double length = useExpandSize ? owner.NavigationState.lengthWithExpand : owner.NavigationState.vehicleLength;
            return Tools.CreateRectangle(ptCoordination.X, ptCoordination.Y, owner.states.Coordination.Theta, width, length);
        }

        public static MapRectangle GetRectangleGeomtryWithExpandOfAgvAtSpeficPt(IAGV owner, MapPoint point, bool useExpandSize = true)
        {
            double width = useExpandSize ? owner.NavigationState.widthWithExpand : owner.NavigationState.vehicleWidth;
            double length = useExpandSize ? owner.NavigationState.lengthWithExpand : owner.NavigationState.vehicleLength;
            return Tools.CreateRectangle(point.X, point.Y, owner.states.Coordination.Theta, width, length);
        }

        private bool isRotationConclifTo(IAGV checkRotationAgv, IAGV refAgv)
        {
            bool isConflic = true;
            double sideLen = refAgv.main_state == clsEnums.MAIN_STATUS.RUN ? checkRotationAgv.NavigationState.lengthWithExpand : checkRotationAgv.NavigationState.vehicleLength;
            var rotationRegion = Tools.CreateSquare(checkRotationAgv.currentMapPoint, sideLen);
            bool agvBodyConflic = refAgv.AGVCurrentPointGeometery.IsIntersectionTo(rotationRegion);

            //bool conflicRemainPathConverRegions = refAgv.NavigationState.NextPathOccupyRegions.Any(reg => reg.IsIntersectionTo(rotationRegion));
            //isConflic = agvBodyConflic || conflicRemainPathConverRegions;
            isConflic = agvBodyConflic;
            return isConflic;
        }

        private List<MapPath> GetPathesOcuupiedByOtherVehicles(IAGV owner)
        {
            var otherVehicles = VMSManager.AllAGV.FilterOutAGVFromCollection(owner).Where(agv => !agv.IsGoFowardToWorkStationDoLDULDNow()).ToList();
            List<MapPath> allPathes = mapUse.Segments;
            List<MapPath> ocuupiedPathes = otherVehicles.SelectMany(vehicle =>
            {
                int currentTag = vehicle.currentMapPoint.TagNumber;

                int currentTagIndex = StaMap.GetIndexOfPoint(vehicle.currentMapPoint);

                List<MapPath> pathOcuupied = allPathes.Where(path => path.StartPtIndex == currentTagIndex || path.EndPtIndex == currentTagIndex).ToList();
                return pathOcuupied;
            }).ToList();

            //車體佔據
            var otherVehicleRealTimesGeo = otherVehicles.Select(v => v.AGVRealTimeGeometery).ToList();
            var pathOcuppiedByAgvGeo = allPathes.ToDictionary(path => path, path =>
            {
                var formPt = StaMap.GetPointByIndex(path.StartPtIndex);
                var toPt = StaMap.GetPointByIndex(path.EndPtIndex);
                return Tools.GetPathRegionsWithRectangle(new List<MapPoint>() { formPt, toPt }, owner.NavigationState.vehicleWidth, owner.NavigationState.vehicleLength);
            }).Where(pair => otherVehicleRealTimesGeo.Any(geo => geo.IsIntersectionTo(pair.Value.First())))
                .Select(pair => pair.Key).ToList();
            ocuupiedPathes.AddRange(pathOcuppiedByAgvGeo);



            ocuupiedPathes = ocuupiedPathes.DistinctBy(p => p.PathID).ToList();
            return ocuupiedPathes;
        }
    }

}
