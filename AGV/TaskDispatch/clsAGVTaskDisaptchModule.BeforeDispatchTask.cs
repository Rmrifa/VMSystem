using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Equipment;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.Microservices.AGVS;
using Microsoft.EntityFrameworkCore;
using RosSharp.RosBridgeClient.MessageTypes.Geometry;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using VMSystem.Dispatch;
using VMSystem.Dispatch.Regions;
using VMSystem.Extensions;
using VMSystem.VMS;
using static AGVSystemCommonNet6.MAP.PathFinder;

namespace VMSystem.AGV
{
    public partial class clsAGVTaskDisaptchModule
    {

        private static SemaphoreSlim autoSearchSemaphoreSlim = new SemaphoreSlim(1, 1);

        private bool FindFarestCharge => DispatchCenter.ChargeStationDispatchConfigs.DistanceOrderBy == AGVSystemCommonNet6.Configuration.Charge.ChargeStationOrderConfig.ORDER_BY_DISTANCE.Farest;
        /// <summary>
        /// 
        /// </summary>
        /// <param name="_ExecutingTask"></param>
        /// <param name="alarm_code"></param>
        /// <returns></returns>
        public async Task<(bool confrim, ALARMS alarm_code)> CheckTaskOrderContentAndTryFindBestWorkStation(clsTaskDto _ExecutingTask)
        {
            if (!IsTaskContentCorrectCheck(_ExecutingTask, out int tag, out var _alarm_code))
                return (false, _alarm_code);

            bool _isAutoSearch = tag == -1 && (_ExecutingTask.Action == ACTION_TYPE.Park || _ExecutingTask.Action == ACTION_TYPE.Charge || _ExecutingTask.Action == ACTION_TYPE.DeepCharge || _ExecutingTask.Action == ACTION_TYPE.ExchangeBattery);
            if (!_isAutoSearch)
                return (true, ALARMS.NONE);
            logger.Info($"Auto Search Optimized Workstation to {_ExecutingTask.Action}");

            (bool confirm, MapPoint workstation, ALARMS alarm_code) = await SearchDestineStation(_ExecutingTask.Action);
            if (!confirm)
            {
                return (false, alarm_code);
            }
            logger.Info($"Auto Search Workstation to {_ExecutingTask.Action} Result => {workstation.Name}(Tag:{workstation.TagNumber})");
            _ExecutingTask.To_Station = workstation.TagNumber.ToString();
            return (true, ALARMS.NONE);
        }

        protected virtual async Task<(bool confirm, MapPoint? optimized_workstation, ALARMS alarm_code)> SearchDestineStation(ACTION_TYPE action)
        {
            try
            {
                await autoSearchSemaphoreSlim.WaitAsync();
                Stopwatch stopwatch = Stopwatch.StartNew();
                MapPoint optimized_workstation = null;

                var alarm_code_if_occur = action == ACTION_TYPE.Charge || action == ACTION_TYPE.DeepCharge ? ALARMS.NO_AVAILABLE_CHARGE_PILE : ALARMS.NO_AVAILABLE_PARK_STATION;

                if (action != ACTION_TYPE.Park && action != ACTION_TYPE.Charge && action != ACTION_TYPE.DeepCharge)
                    return (false, null, ALARMS.STATION_TYPE_CANNOT_USE_AUTO_SEARCH);
                var map_points = StaMap.Map.Points.Values.ToList();
                List<MapPoint> workstations = new List<MapPoint>();

                ChargeStationInfoRecord[] chargeStationInfo = await AGVSSerivces.CHARGE_STATION.GetChargeStationInfoRecords();

                if (action == ACTION_TYPE.Park)
                    workstations = StaMap.GetParkableStations();
                if (action == ACTION_TYPE.Charge || action == ACTION_TYPE.DeepCharge)
                {
                    List<MapPoint> dedicateChargeStationsCandicate = new List<MapPoint>();
                    if (!string.IsNullOrEmpty(agv.options.DedicateChargeStationUID))
                    {
                        ChargeStationInfoRecord dedicateChargeStationInfo = chargeStationInfo.FirstOrDefault(item => item.UID == agv.options.DedicateChargeStationUID);

                        if (dedicateChargeStationInfo != null)
                        {
                            dedicateChargeStationsCandicate = dedicateChargeStationInfo.Tags.Select(tag => StaMap.GetPointByTagNumber(tag)).ToList();
                        }
                    }

                    workstations = await StaMap.GetChargeableStations(this.agv);

                    workstations = workstations.Where(pt => !pt.workStationSecondaryPtInfo.IsSecondaryPointOfWorkStation).ToList();

                    var response = await AGVSSerivces.TRAFFICS.GetUseableChargeStationTags(this.agv.Name);
                    Console.WriteLine(stopwatch.Elapsed.TotalMilliseconds);
                    stopwatch.Restart();
                    if (!response.confirm)
                        return (false, null, ALARMS.INVALID_CHARGE_STATION);
                    workstations = workstations.Where(station => response.usableChargeStationTags.Contains(station.TagNumber)).ToList();


                    //其他車輛的專用充電站不可用

                    List<MapPoint> otherDedicateChargeStationPoints = VMSManager.AllAGV.FilterOutAGVFromCollection(agv).Where(agv => !string.IsNullOrEmpty(agv.options.DedicateChargeStationUID))
                                                                      .Select(agv => chargeStationInfo.FirstOrDefault(item => item.UID == agv.options.DedicateChargeStationUID))
                                                                      .SelectMany(info => info.Tags.Select(tag => StaMap.GetPointByTagNumber(tag)))
                                                                      .ToList();
                    if (otherDedicateChargeStationPoints.Any())
                    {
                        workstations = workstations.Where(station => otherDedicateChargeStationPoints.All(pt => pt.TagNumber != station.TagNumber)).ToList();
                    }
                    if (dedicateChargeStationsCandicate.Any())
                    {
                        workstations = workstations.Where(station => dedicateChargeStationsCandicate.Select(op => op.TagNumber).Contains(station.TagNumber)).ToList();
                    }
                }


                var othersAGV = VMSManager.AllAGV.FilterOutAGVFromCollection(this.agv);

                List<clsTaskDto> charge_task_assign_to_others_agv = othersAGV.SelectMany(agv => agv.taskDispatchModule.taskList)
                                                                             .Where(tk => (tk.Action == ACTION_TYPE.Charge || tk.Action == ACTION_TYPE.DeepCharge) && (tk.State == TASK_RUN_STATUS.NAVIGATING || tk.State == TASK_RUN_STATUS.WAIT)).ToList();

                var charge_station_tag_assign_to_others_agv = charge_task_assign_to_others_agv.Select(tk => tk.To_Station_Tag).ToList();

                charge_station_tag_assign_to_others_agv.AddRange(charge_task_assign_to_others_agv.Select(tk => _getAnotherSameWorkStationTag(tk.To_Station_Tag)).ToList()); //考慮充電站雙TAG

                var charge_stations_tag_occupied = othersAGV.Where(agv => agv.currentMapPoint.IsCharge)
                                                            .Where(agv => !agv.IsExecutingOrder(out _))//移除那些準備去接任務的充電站Tag
                                                            .Select(agv => agv.currentMapPoint.TagNumber).ToList();

                charge_stations_tag_occupied.AddRange(charge_stations_tag_occupied.Select(tag => _getAnotherSameWorkStationTag(tag)).Where(tag => tag > 0).ToList()); //考慮充電站雙TAG

                var all_using_charge_station_tags = new List<int>();
                all_using_charge_station_tags = all_using_charge_station_tags.Union(charge_station_tag_assign_to_others_agv).ToList();
                all_using_charge_station_tags = all_using_charge_station_tags.Union(charge_stations_tag_occupied).ToList();

                workstations = workstations.FindAll(point => !all_using_charge_station_tags.Contains(point.TagNumber));// List<MapPoint> 

                //filter out not assign to order stations

                workstations = workstations.OrderByDescending(station => StationTagNotAssignToOrderYet(station.TagNumber) ? 1 : 0).ToList();

                if (action == ACTION_TYPE.Charge || action == ACTION_TYPE.DeepCharge && previousNoUsableChargerTag != -1)
                {
                    workstations = workstations.Where(station => station.TagNumber != previousNoUsableChargerTag).ToList();
                }

                if (workstations.Count == 0)
                    return (false, null, alarm_code_if_occur);
                if (workstations.Count == 1)
                {
                    return (true, workstations.First(), ALARMS.NONE);
                }


                List<Task<(MapPoint, double)>> _tasks = new();
                foreach (var station in workstations)
                {
                    _tasks.Add(Task.Run(async () =>
                    {
                        try
                        {

                            await Task.Delay(10);
                            PathFinder _pathFinder = new PathFinder();
                            double distance = _pathFinder.FindShortestPath(StaMap.Map, agv.currentMapPoint, station, new PathFinderOption
                            {
                                Algorithm = PathFinderOption.ALGORITHM.Dijsktra,
                            }).total_travel_distance;

                            //若目標位於某區域內且有其他車輛搬運任務可能會到該區 距離加成

                            double weightingByRegionCheck = station.IsAnyVehicleWillGoThisPoint() || station.IsAnyVehicleWillGoToRegionOfSpeficTag() ? 4000000 : 1.0;

                            distance *= weightingByRegionCheck;

                            return (station, distance);
                        }
                        catch (Exception ex)
                        {
                            return (station, double.MaxValue);
                        }
                    }));
                }
                var distanceCalculateReuslts = await Task.WhenAll(_tasks);

                Dictionary<MapPoint, double> distance_of_destine = distanceCalculateReuslts.ToDictionary(obj => obj.Item1, obj => obj.Item2);

                var ordered = FindFarestCharge ? distance_of_destine.OrderByDescending(kp => kp.Value)
                                                : distance_of_destine.OrderBy(kp => kp.Value);
                try
                {
                    List<Task<(MapPoint, clsPathInfo)>> _findPathTasks = new();

                    foreach (var station in ordered)
                    {
                        MapPoint ptCandicate = station.Key;
                        _findPathTasks.Add(Task.Run(() =>
                        {
                            PathFinder _pathFinder = new PathFinder();
                            var pathInfo = _pathFinder.FindShortestPath(StaMap.Map, agv.currentMapPoint, ptCandicate, new PathFinder.PathFinderOption
                            {
                                Algorithm = PathFinderOption.ALGORITHM.Dijsktra,
                                Strategy = PathFinder.PathFinderOption.STRATEGY.MINIMAL_ROTATION_ANGLE
                            });
                            return (ptCandicate, pathInfo);
                        }));
                    }
                    (MapPoint, clsPathInfo)[] pathFindResults = await Task.WhenAll(_findPathTasks);
                    if (pathFindResults.All(par => par.Item2 == null))
                        return (false, null, ALARMS.NO_AVAILABLE_CHARGE_PILE);
                    else
                    {
                        optimized_workstation = pathFindResults.First(k => k.Item2 != null).Item1;
                        return (true, optimized_workstation, ALARMS.NONE);
                    }
                }
                catch (Exception ex)
                {
                    logger.Error(ex.Message, ex);
                    return (false, null, ALARMS.NO_AVAILABLE_CHARGE_PILE);
                }


                int _getAnotherSameWorkStationTag(int _tag)
                {
                    var anotherWorkStation = StaMap.Map.GetOtherPointInSameWorkStation(_tag);
                    if (anotherWorkStation == null)
                        return -1;
                    return anotherWorkStation.TagNumber;
                }
            }
            catch (Exception ex)
            {
                throw ex;
            }
            finally
            {
                autoSearchSemaphoreSlim.Release();
            }

        }

        private bool StationTagNotAssignToOrderYet(int tagNumber)
        {

            List<int> tagsOfCurrentOrders = new List<int>();

            tagsOfCurrentOrders.AddRange(DatabaseCaches.TaskCaches.InCompletedTasks.Where(order => order.currentProgress == VehicleMovementStage.Not_Start_Yet || order.currentProgress == VehicleMovementStage.LeaveFrom_ChargeStation || order.currentProgress == VehicleMovementStage.Traveling_To_Source)
                                                                                    .SelectMany(order => new int[2] { order.From_Station_Tag, order.To_Station_Tag }));

            tagsOfCurrentOrders = tagsOfCurrentOrders.Where(tag => tag != -1).ToList();
            return !tagsOfCurrentOrders.Contains(tagNumber);
        }

        /// <summary>
        /// 
        /// </summary>
        private bool IsTaskContentCorrectCheck(clsTaskDto _ExecutingTask, out int tag_, out ALARMS alarm_code)
        {
            alarm_code = ALARMS.NONE;
            var _action = _ExecutingTask.Action;
            string to_station = _ExecutingTask.To_Station.Trim();
            int.TryParse(to_station, out tag_);

            //有異常的狀況
            if (tag_ < 0)
            {
                if (_action != ACTION_TYPE.Charge && _action != ACTION_TYPE.DeepCharge && _action != ACTION_TYPE.Park)
                {
                    alarm_code = ALARMS.DESTIN_TAG_IS_INVLID_FORMAT;
                }
            }
            return true;
        }
    }
}
