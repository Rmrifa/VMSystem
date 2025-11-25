using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6;
using VMSystem.Extensions;
using VMSystem.TrafficControl;

namespace VMSystem.Dispatch.Regions
{
    public class VehicleEvacuationService
    {
        public readonly MapPoint goalDestinPoint;
        public readonly MapRegion goalDestinPotinRegion;
        public readonly AGV.IAGV orderOwnerAGV;
        public readonly clsRegionControlState regionStates;

        public VehicleEvacuationService(MapPoint goalDestinPoint, AGV.IAGV orderOwnerAGV)
        {
            this.goalDestinPoint = goalDestinPoint;
            this.orderOwnerAGV = orderOwnerAGV;
            if (goalDestinPoint != null)
            {
                goalDestinPotinRegion = goalDestinPoint.GetRegion();
                regionStates = RegionManager.GetRegionStateByName(goalDestinPotinRegion.Name);
            }

        }

        /// <summary>
        /// 評估是否有任何車輛需要被驅離
        /// </summary>
        /// <returns></returns>
        public bool IsNeedEvacuteVehicles(out IAGV? evacutedVehicle)
        {
            evacutedVehicle = null;
            //若該區域允許停放車輛已達上限
            if (regionStates == null || regionStates.IsEnterable)
                return false;
            evacutedVehicle = regionStates.BookingRegionVehicles.FirstOrDefault(vehicle => vehicle.Name != orderOwnerAGV.Name
                                                                                            && vehicle.online_state == clsEnums.ONLINE_STATE.ONLINE
                                                                                            && (vehicle.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.IDLE || vehicle.main_state == AGVSystemCommonNet6.clsEnums.MAIN_STATUS.Charging)
                                                                                            && vehicle.taskDispatchModule.OrderExecuteState != clsAGVTaskDisaptchModule.AGV_ORDERABLE_STATUS.EXECUTING);
            return evacutedVehicle != null;
        }

        /// <summary>
        /// 將車輛驅離所在區域
        /// </summary>
        /// <param name="evacutedVehicle"></param>
        /// <returns></returns>
        internal async Task EvacuteVehicleAsync(IAGV evacutedVehicle)
        {
            if (GetExitPoint(evacutedVehicle, out MapPoint goalDestineToPark))
            {
                await CreateEvacateOrder(evacutedVehicle, goalDestineToPark);
            }
        }

        private async Task CreateEvacateOrder(IAGV evacutedVehicle, MapPoint goalDestineToPark)
        {
            bool isNormalMove = goalDestineToPark.StationType == MapPoint.STATION_TYPE.Normal;
            clsTaskDto order = new clsTaskDto()
            {
                TaskName = $"Avoid_{evacutedVehicle.Name}_{DateTime.Now.ToString("yyMMddHHmmssffff")}",
                RecieveTime = DateTime.Now,
                Action = isNormalMove ? AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.None : AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Park,
                DesignatedAGVName = evacutedVehicle.Name,
                DispatcherName = "VMS",
                To_Station = goalDestineToPark.TagNumber.ToString(),
                To_Slot = "0",
                IsTrafficControlTask = true
            };
            DBDataService.OperationResult orderAddToDbResult = await AGVSSerivces.DATABASE.AddTaskDto(order);
        }

        private bool GetExitPoint(IAGV evacuteVehicle, out MapPoint exitPoint)
        {
            exitPoint = null;
            List<MapPoint> exitPointsCandicates = goalDestinPotinRegion.ExitsTags.Select(tag => StaMap.GetPointByTagNumber(tag)).ToList();
            IAGV _raiseAvoidVehicle = this.orderOwnerAGV;
            int orderOwnerDestine = _raiseAvoidVehicle.CurrentRunningTask().DestineTag;
            PathFinder pf = new PathFinder();
            var pathFoundInfoOfPredict = pf.FindShortestPath(_raiseAvoidVehicle.currentMapPoint.TagNumber, orderOwnerDestine, new PathFinder.PathFinderOption
            {
                Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                OnlyNormalPoint = true,
                Strategy = PathFinder.PathFinderOption.STRATEGY.SHORST_DISTANCE
            });
            var cannotReachTagsOfEvacutedVehicle = evacuteVehicle.GetCanNotReachTags();
            var predictPathCoverRegions = Tools.GetPathRegionsWithRectangle(pathFoundInfoOfPredict.stations, _raiseAvoidVehicle.NavigationState.widthWithExpand, _raiseAvoidVehicle.NavigationState.lengthWithExpand);
            var rotationRegionOfOrderOwner = predictPathCoverRegions.Last().EndPoint.GetCircleArea(ref _raiseAvoidVehicle);
            if (exitPointsCandicates.Any())
            {
                List<MapPoint> filteredPoints = exitPointsCandicates.Where(pt => !pt.IsAsSourceOrDestineOfInCompletedOrder(out clsTaskDto _))
                                                                    .ToList();
                if (!filteredPoints.Any())
                    return false;
                exitPoint = filterOutBestPoint(filteredPoints);
            }
            else
            {
                exitPoint = filterOutBestPoint(StaMap.Map.Points.Values.ToList());
            }

            MapPoint filterOutBestPoint(List<MapPoint> candicates)
            {
                return candicates.Where(pt => !pathFoundInfoOfPredict.tags.Contains(pt.TagNumber) && !cannotReachTagsOfEvacutedVehicle.Contains(pt.TagNumber))
                                        .Where(pt => !pt.IsVirtualPoint && pt.StationType == MapPoint.STATION_TYPE.Normal)
                                        .Where(pt => HasPath(pt))
                                        .Where(pt => pt.GetRegion()?.Name != goalDestinPotinRegion.Name && !pt.IsAsSourceOrDestineOfInCompletedOrder())
                                        .Where(pt => !rotationRegionOfOrderOwner.IsIntersectionTo(pt.GetCircleArea(ref evacuteVehicle, 1.5)) && predictPathCoverRegions.All(reg => !reg.IsIntersectionTo(pt.GetCircleArea(ref evacuteVehicle))))
                                        .OrderBy(pt => pt.CalculateDistance(evacuteVehicle.currentMapPoint))
                                        .FirstOrDefault();


                bool HasPath(MapPoint pt)
                {
                    try
                    {

                        PathFinder pf_ = new PathFinder();
                        var pfOpt = new PathFinder.PathFinderOption
                        {
                            Algorithm = PathFinder.PathFinderOption.ALGORITHM.Dijsktra,
                            Strategy = PathFinder.PathFinderOption.STRATEGY.SHORST_DISTANCE,
                            OnlyNormalPoint = true
                        };
                        var result = pf_.FindShortestPath(evacuteVehicle.currentMapPoint.TagNumber, pt.TagNumber, pfOpt);
                        if (result == null || !result.stations.Any())
                            return false;
                        return true;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                }
            }

            return exitPoint != null;
        }
    }
}
