using System.Diagnostics;
using AGVSystemCommonNet6;
using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.Tasks;
using VMSystem.Extensions;
using VMSystem.Services.Navigation;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.VehiclePrioritySolver;
using VMSystem.TrafficControl.VehiclePrioritySolver.Rules;
using VMSystem.VMS;
using WebSocketSharp;

namespace VMSystem.Dispatch.YieldActions
{
    public class clsLowPriorityVehicleMove
    {

        public IAGV _LowProrityVehicle { get; private set; }

        public IAGV _HightPriorityVehicle { get; private set; }

        public readonly IPriorityRule priorityRult;

        public clsLowPriorityVehicleMove(IAGV _Vehicle, IAGV HightPriorityVehicle, IPriorityRule priorityRule = null)
        {
            _LowProrityVehicle = _Vehicle;
            _HightPriorityVehicle = HightPriorityVehicle;
            this.priorityRult = priorityRult;
        }

        public virtual async Task<IAGV> StartSolve()
        {
            MapPoint StopMapPoint = await DetermineStopMapPoint();

            if (StopMapPoint == null)
            {
                return null;
            }

            _LowProrityVehicle.NavigationState.IsConflicSolving = false;
            _LowProrityVehicle.NavigationState.IsWaitingConflicSolve = false;
            _LowProrityVehicle.NavigationState.AvoidActionState.AvoidAction = AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.None;
            _LowProrityVehicle.NavigationState.AvoidActionState.AvoidPt = StopMapPoint;
            _LowProrityVehicle.NavigationState.AvoidActionState.IsAvoidRaising = true;
            _LowProrityVehicle.NavigationState.AvoidActionState.AvoidToVehicle = _HightPriorityVehicle;
            return _LowProrityVehicle;
        }

        private void NavigationState_OnAvoidPointCannotReach(object? sender, MapPoint e)
        {
            throw new NotImplementedException();
        }

        internal async Task<MapPoint> DetermineStopMapPoint()
        {
            Stopwatch sw = Stopwatch.StartNew();
            IAGV toAvoidVehicle = _LowProrityVehicle;
            //最後不可停留的點位 : 優先車輛的最短路徑, 當前已被註冊的點位 虛擬點 禁制點 禁止避讓點
            List<MapPoint> cannotAvoidPartToPoints = new List<MapPoint>();
            PathPlaner planer = new PathPlaner();
            int destineOfHighPVehicle = _HightPriorityVehicle.CurrentRunningTask().DestineTag;
            (var shorestPathInfoOfHighPVehicle, var secondaryPathInfoOfHighPVehicle) = await planer.GetPathPlanResult(_HightPriorityVehicle, _HightPriorityVehicle.currentMapPoint.TagNumber, destineOfHighPVehicle);

            var predicPathRegionOfHPV = Tools.GetPathRegionsWithRectangle(shorestPathInfoOfHighPVehicle.path, _HightPriorityVehicle.NavigationState.widthWithExpand, _HightPriorityVehicle.NavigationState.lengthWithExpand);
            cannotAvoidPartToPoints.AddRange(shorestPathInfoOfHighPVehicle.path);
            //已被註冊
            var registedPts = StaMap.RegistDictionary.Where(pair => pair.Value.RegisterAGVName != _LowProrityVehicle.Name).Select(pair => StaMap.GetPointByTagNumber(pair.Key)).ToList();
            cannotAvoidPartToPoints.AddRange(registedPts);

            List<MapPoint> usablePoints = StaMap.Map.Points.Values.Where(pt => !pt.IsVirtualPoint && pt.Enable && !pt.IsNotUseForAvoiding && !cannotAvoidPartToPoints.GetTagCollection().Contains(pt.TagNumber))
                                                                   .Where(pt=>pt.CalculateDistance(toAvoidVehicle.currentMapPoint)<=10).ToList();

            List<Task<PathPlanResultWrapper>> getPathTasks = usablePoints.Select(ptCandidate =>
            {
                return Task.Run(async () =>
                {
                    try
                    {
                        (var shorest, var seconadry) = await planer.GetPathPlanResult(_LowProrityVehicle, _LowProrityVehicle.currentMapPoint.TagNumber, ptCandidate.TagNumber);
                        return seconadry;
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                });
            }).ToList();

           var results = await Task.WhenAll(getPathTasks.ToArray());


            List<List<MapPoint>>? pathesCandidates = results.Where(pathWrapper => pathWrapper != null && !pathWrapper.conflicPoints.Any() && pathWrapper.path.Any())
                                                            .OrderBy(p => p.totalDistance)
                                                            .Select(pathwr => pathwr?.movablePath)
                                                            .Where(path => path.Any())
                                                            .Where(pathwr => predicPathRegionOfHPV.All(reg => !reg.IsIntersectionTo(pathwr.Last().GetCircleArea(ref toAvoidVehicle))))
                                                            .ToList();
            sw.Stop();
            Console.WriteLine($"計算避讓點花費 :{sw.Elapsed.TotalSeconds}秒");
            if (pathesCandidates.Any())
                return pathesCandidates.First().Last();
            else
                return null;

        }

    }

}
