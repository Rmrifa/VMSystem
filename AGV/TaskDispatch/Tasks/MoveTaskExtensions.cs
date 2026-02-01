using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.AGVDispatch.Model;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.MAP.Geometry;
using System.Drawing;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;

namespace VMSystem.AGV.TaskDispatch.Tasks
{
    public static class MoveTaskExtensions
    {

        /// <summary>
        /// 取得最終要抵達的點
        /// </summary>
        /// <param name="orderInfo"></param>
        /// <returns></returns>
        public static MapPoint GetFinalMapPoint(this clsTaskDto orderInfo, IAGV executeAGV, VehicleMovementStage stage)
        {

            int tagOfFinalGoal = 0;
            ACTION_TYPE _OrderAction = orderInfo.Action;

            if (_OrderAction == ACTION_TYPE.None) //移動訂單
                tagOfFinalGoal = orderInfo.To_Station_Tag;
            else //工作站訂單
            {
                int _workStationTag = 0;
                if (_OrderAction == ACTION_TYPE.Load || _OrderAction == ACTION_TYPE.Carry) //搬運訂單，要考慮當前是要作取或或是放貨
                {
                    if (stage == VehicleMovementStage.Traveling_To_Destine)
                    {
                        if (orderInfo.need_change_agv)
                            _workStationTag = orderInfo.TransferToTag;
                        else
                            _workStationTag = orderInfo.To_Station_Tag;
                    }
                    else
                        _workStationTag = orderInfo.From_Station_Tag;
                }
                else //僅取貨或是放貨
                {
                    _workStationTag = orderInfo.To_Station_Tag;
                }

                MapPoint _workStationPoint = StaMap.GetPointByTagNumber(_workStationTag);


                int workStationIndex = StaMap.GetIndexOfPoint(_workStationPoint);

                List<MapPoint> entryPoints = _workStationPoint.GetEntryPointsOfWorkStation();

                IReadOnlyList<int> forbidTags = executeAGV.GetForbidPassTagByAGVModel();
                List<MapPoint> validPoints = entryPoints.Where(points => !forbidTags.Contains(points.TagNumber)).ToList();
                MapPoint pt = validPoints.FirstOrDefault();
                if (pt == null)
                {

                }
                return pt;

            }
            return StaMap.GetPointByTagNumber(tagOfFinalGoal);
        }


        public static double FinalForwardAngle(this IEnumerable<MapPoint> path)
        {
            var _path = path.Where(pt => pt != null).ToList();
            if (!_path.Any() || _path.Count() < 2)
            {
                return !_path.Any() ? 0 : _path.Last().Direction;
            }
            var lastPt = _path.Last();
            var lastSecondPt = _path.First();
            clsCoordination lastCoord = new clsCoordination(lastPt.X, lastPt.Y, 0);
            clsCoordination lastSecondCoord = new clsCoordination(lastSecondPt.X, lastSecondPt.Y, 0);
            return Tools.CalculationForwardAngle(lastSecondCoord, lastCoord);
        }

        /// <summary>
        /// 其相鄰的一般點位(包含虛擬點)
        /// </summary>
        /// <param name="mapPoint"></param>
        /// <returns></returns>
        public static IReadOnlyList<MapPoint> TargetNormalPoints(this MapPoint mapPoint)
        {
            if (mapPoint == null || mapPoint.Target == null || !mapPoint.Target.Any())
                return Array.Empty<MapPoint>();

            return mapPoint.Target.Keys.Select(index => StaMap.GetPointByIndex(index))
                                       .Where(pt => pt != null)
                                       .Where(pt => StaMap.Map.Points.Values.Any(_pt => _pt.TagNumber == pt.TagNumber))
                                       .Where(pt => !pt.IsVirtualPoint && pt.StationType == MapPoint.STATION_TYPE.Normal)
                                       .ToList();
        }

        /// <summary>
        /// 其相鄰的工作點位(Eq,charger,buffer...)
        /// </summary>
        /// <param name="mapPoint"></param>
        /// <returns></returns>
        public static IReadOnlyList<MapPoint> TargetWorkSTationsPoints(this MapPoint mapPoint)
        {
            if (mapPoint == null || mapPoint.Target == null || !mapPoint.Target.Any())
                return Array.Empty<MapPoint>();
            return mapPoint.Target.Keys.Select(index => StaMap.GetPointByIndex(index))
                                       .Where(pt => pt != null)
                                       .Where(pt => StaMap.Map.Points.Values.Any(_p => _p.TagNumber == pt.TagNumber))
                                       .Where(pt => pt.StationType != MapPoint.STATION_TYPE.Normal)
                                       .ToList();
        }

        /// <summary>
        /// 相鄰的可停車點(判斷 IsParking = true)
        /// </summary>
        /// <param name="mapPoint"></param>
        /// <returns></returns>
        public static IReadOnlyList<MapPoint> TargetParkableStationPoints(this MapPoint mapPoint)
        {
            if (mapPoint == null || mapPoint.Target == null || !mapPoint.Target.Any())
                return Array.Empty<MapPoint>();
            IReadOnlyList<MapPoint> stations = mapPoint.TargetWorkSTationsPoints();
            return stations.Where(pt => pt.IsParking).ToList();
        }

        /// <summary>
        /// 考慮AGV車款,找到相鄰的可停車點(判斷 IsParking = true)
        /// </summary>
        /// <param name="mapPoint"></param>
        /// <returns></returns>
        public static IReadOnlyList<MapPoint> TargetParkableStationPoints(this MapPoint mapPoint, ref IAGV AgvToPark)
        {
            if (mapPoint == null || mapPoint.Target == null || !mapPoint.Target.Any())
                return Array.Empty<MapPoint>();
            IReadOnlyList<MapPoint> stations = mapPoint.TargetParkableStationPoints();
            //所有被註冊的Tag
            var registedTags = StaMap.RegistDictionary.Keys.ToList();
            List<int> _forbiddenTags = AgvToPark.GetCanNotReachTags().Clone().ToList();
            _forbiddenTags.AddRange(registedTags);
            return stations.Where(pt => pt.IsParking && !_forbiddenTags.Contains(pt.TagNumber)).ToList();
        }
        /// <summary>
        /// 
        /// </summary>
        /// <param name="path"></param>
        /// <param name="refOrderInfo"></param>
        /// <param name="stage"></param>
        /// <returns></returns>
        public static double GetStopDirectionAngle(this IEnumerable<MapPoint> path, clsTaskDto refOrderInfo, IAGV executeAGV, VehicleMovementStage stage, MapPoint nextStopPoint)
        {
            var finalStopPoint = refOrderInfo.GetFinalMapPoint(executeAGV, stage);
            var _path = path.Where(pt => pt != null).ToList();
            //先將各情境角度算好來
            //1. 朝向最後行駛方向
            double _finalForwardAngle = _path.FinalForwardAngle();

            double _narrowPathDirection(MapPoint stopPoint)
            {
                var settingIdleAngle = stopPoint.GetRegion().ThetaLimitWhenAGVIdling;
                double stopAngle = settingIdleAngle;
                if (settingIdleAngle == 90)
                {
                    if (executeAGV.states.Coordination.Theta >= 0 && executeAGV.states.Coordination.Theta <= 180)
                    {
                        stopAngle = settingIdleAngle;
                    }
                    else
                    {

                        stopAngle = settingIdleAngle - 180;
                    }

                }
                else if (settingIdleAngle == 0)
                {
                    if (executeAGV.states.Coordination.Theta >= -90 && executeAGV.states.Coordination.Theta <= 90)
                    {
                        stopAngle = settingIdleAngle;
                    }
                    else
                    {

                        stopAngle = settingIdleAngle - 180;
                    }
                }
                return stopAngle;

            }


            bool isPathEndPtIsDestine = _path.Last().TagNumber == finalStopPoint?.TagNumber;

            if (isPathEndPtIsDestine)
            {

                if (stage == VehicleMovementStage.AvoidPath)
                {
                    return path.Last().Direction_Avoid;
                }

                if (refOrderInfo.Action == ACTION_TYPE.None && stage != VehicleMovementStage.AvoidPath_Park)
                {
                    var fintailStopPt = StaMap.GetPointByTagNumber(finalStopPoint.TagNumber).Clone();
                    if (!nextStopPoint.IsNarrowPath || stage == VehicleMovementStage.AvoidPath || stage == VehicleMovementStage.Traveling_To_Region_Wait_Point)
                    {
                        if (stage == VehicleMovementStage.AvoidPath || stage == VehicleMovementStage.Traveling_To_Region_Wait_Point)
                        {
                            return fintailStopPt.Direction_Avoid;
                        }
                        else
                            return fintailStopPt.Direction;
                    }
                    return _narrowPathDirection(nextStopPoint);
                }
                else
                {
                    MapPoint WorkStation = StaMap.GetPointByTagNumber(refOrderInfo.From_Station_Tag);
                    if (stage == VehicleMovementStage.Traveling_To_Destine)
                    {
                        if (refOrderInfo.need_change_agv)
                            WorkStation = StaMap.GetPointByTagNumber(refOrderInfo.TransferToTag);
                        else
                            WorkStation = StaMap.GetPointByTagNumber(refOrderInfo.To_Station_Tag);
                    }
                    if (stage == VehicleMovementStage.AvoidPath_Park)
                    {
                        WorkStation = executeAGV.NavigationState.AvoidActionState.AvoidPt;
                    }
                    return (new MapPoint[2] { finalStopPoint, WorkStation }).FinalForwardAngle();
                }
            }
            else
            {
                if (nextStopPoint.IsNarrowPath)
                    return _narrowPathDirection(nextStopPoint);
                else
                    return _finalForwardAngle;
            }
        }

        public static IReadOnlyList<int> GetForbidPassTagByAGVModel(this IAGV agv)
        {
            return StaMap.GetNoStopTagsByAGVModel(agv.model);
        }

        /// <summary>
        /// 取得區域內的所有點位
        /// </summary>
        /// <param name="region"></param>
        /// <returns></returns>
        public static List<MapPoint> GetPointsInRegion(this MapRegion region)
        {
            return StaMap.Map.Points.Values.Where(pt => pt.GetRegion().Name == region.Name)
                                            .ToList();
        }

        public static MapPoint GetNearestPointOfRegion(this MapRegion region, IAGV agvToGo)
        {
            var pointsOfRegion = region.GetPointsInRegion();
            return pointsOfRegion.Where(pt => !pt.IsVirtualPoint && pt.StationType == MapPoint.STATION_TYPE.Normal)
                                 .OrderBy(pt => pt.CalculateDistance(agvToGo.states.Coordination)).First();
        }

        public static IReadOnlyList<MapPoint> GetParkablePointOfRegion(this MapRegion region, IAGV agvToGo)
        {
            var pointsOfRegion = region.GetPointsInRegion();
            return region.GetPointsInRegion().SelectMany(pt => pt.TargetParkableStationPoints(ref agvToGo)).ToList();
        }

    }

}
