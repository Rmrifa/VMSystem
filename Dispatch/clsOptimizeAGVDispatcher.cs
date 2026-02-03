using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.MAP;
using AGVSystemCommonNet6.Microservices.AGVS;
using AGVSystemCommonNet6.Microservices.MCS;
using Microsoft.EntityFrameworkCore;
using NLog;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Text.Json;
using System.Xml;
using VMSystem.AGV;
using VMSystem.AGV.TaskDispatch.OrderHandler;
using VMSystem.Dispatch.Configurations;
using VMSystem.Dispatch.Equipment;
using VMSystem.Dispatch.VehicleAssignmentRules;
using VMSystem.Extensions;
using VMSystem.TrafficControl;
using VMSystem.VMS;
using static AGVSystemCommonNet6.clsEnums;

namespace VMSystem.Dispatch
{
    public class clsOptimizeAGVDispatcher : clsAGVTaskDisaptchModule, IHostedService
    {
        public List<string> NoAcceptRandomCarryHotRunAGVNameList { get; set; } = new List<string>();

        private string _baseConfigsFilesFolder = @"C:/AGVS";

        public string ConfigsFileFolder => Path.Combine(_baseConfigsFilesFolder, "DispatchConfigs");
        public string OptimizeVehicleConfigsFile => Path.Combine(ConfigsFileFolder, "OptimizeVehicleConfigs.json");

        string vehicleAssignmentRulesJsonFileFullName => Path.Combine(ConfigsFileFolder, "VehicleAssignmentRules.json");

        public EQStationDedicatedConfiguration eqStationDedicatedConfig { get; private set; }


        Logger logger = LogManager.GetLogger("OptimizeAGVDispatcher");

        SpecificVehicleAssigner specificVehicleAssinger;

        private List<clsTaskDto> orderForGetOptimizedVehicle = new List<clsTaskDto>();

        public List<VehicleAssignmentRuleBase> vehicleAssignmentRules { get; set; } = new List<VehicleAssignmentRuleBase>() {
            new BlockAssignmentOfDedicatedVehicleRule(),
            new BlockAssignmentOfAGVIdleButHasCargo(),
            new BlockAssignmentOfAGVLeavingChargeStation(),
            new BlockAssignmentOfDeepChargingVehicleRule(),
            new BlockAssignmentOfFarFromDestinationRule(),
            new BlockAssignmentOfGoSourceGetCargoVehicles(),
            new BlockAssignmentOfVehicleAssignedInWaitingExecuteOrderQueue(),
            new ForkXLRequireDualTagsForAssignmentRule(),
        };

        public clsOptimizeAGVDispatcher()
        {
        }

        public clsOptimizeAGVDispatcher(string baseConfigsFilesFolder) : this()
        {
            _baseConfigsFilesFolder = baseConfigsFilesFolder;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(ConfigsFileFolder);

            vehicleAssignmentRules = RestoreRulesSettingFromJsonFile();
            eqStationDedicatedConfig = new EQStationDedicatedConfiguration(OptimizeVehicleConfigsFile);
            specificVehicleAssinger = new SpecificVehicleAssigner(eqStationDedicatedConfig);
            TaskAssignWorker();
        }

        internal List<VehicleAssignmentRuleBase> RestoreRulesSettingFromJsonFile()
        {

            if (!File.Exists(vehicleAssignmentRulesJsonFileFullName))
            {
                File.WriteAllText(vehicleAssignmentRulesJsonFileFullName, JsonSerializer.Serialize(vehicleAssignmentRules, new JsonSerializerOptions { WriteIndented = true }));
                return vehicleAssignmentRules;
            }
            try
            {
                string jsonContent = File.ReadAllText(vehicleAssignmentRulesJsonFileFullName);
                var rules = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(jsonContent);
                UpdateVehicleAssignmentRules(rules);
                return vehicleAssignmentRules;

            }
            catch (Exception ex)
            {
                logger.Error(ex, "Failed to restore vehicle assignment rules from JSON file.");
            }
            return vehicleAssignmentRules;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }
        protected override async Task TaskAssignWorker()
        {
            while (true)
            {
                try
                {
                    await Task.Delay(500);

                    List<clsTaskDto> _taskList_waiting_and_no_DesignatedAGV = DatabaseCaches.TaskCaches.WaitExecuteTasks.Where(f => f.DesignatedAGVName == "")
                                                                                                                        .OrderByDescending(t => t.Priority)
                                                                                                                        .ThenBy(t => t.RecieveTime)
                                                                                                                        .ToList();

                    _taskList_waiting_and_no_DesignatedAGV.AddRange(orderForGetOptimizedVehicle);

                    if (_taskList_waiting_and_no_DesignatedAGV.Count > 0)
                    {

                        //將任務依照優先度排序            
                        List<clsTaskDto> taskOrderedByPriority = _taskList_waiting_and_no_DesignatedAGV.OrderByDescending(task => task.Priority)
                                                                                                       .ThenBy(t => t.RecieveTime.Ticks)
                                                                                                       .ToList();
                        for (int i = 0; i < taskOrderedByPriority.Count(); i++)
                        {
                            List<string> CannotAssignOrderAGVNames = new List<string>();

                            var _taskDto = taskOrderedByPriority[i];
                            if (_taskDto.DesignatedAGVName != "")
                                continue;

                            if (TryAssignDedicateVehicle(_taskDto, out IAGV assignedAGV, out bool isNeedUseDedicateVehicleButNoAGVReady))
                            {
                                if (isNeedUseDedicateVehicleButNoAGVReady)
                                    continue;

                                _taskDto.DesignatedAGVName = assignedAGV.Name;
                                _taskDto.isSpeficVehicleAssigned = true;
                            }
                            else
                            {

                                TryGetNotAssignToVehiclesByRules(_taskDto, out List<string> noAssignToCandidateAGVNameList);

                                CannotAssignOrderAGVNames.AddRange(noAssignToCandidateAGVNameList);

                                if (_taskDto.TaskName.ToUpper().Contains("HR_CARRY"))
                                {
                                    CannotAssignOrderAGVNames.AddRange(NoAcceptRandomCarryHotRunAGVNameList);
                                }

                                (IAGV AGV, bool isSpeficVehicleAssigned) = await GetOptimizeAGVToExecuteTaskAsync(_taskDto, CannotAssignOrderAGVNames);
                                if (AGV == null)
                                    continue;

                                agv = AGV;
                                _taskDto.DesignatedAGVName = AGV.Name;
                                _taskDto.isSpeficVehicleAssigned = isSpeficVehicleAssigned;

                            }

                            using (AGVSDatabase db = new AGVSDatabase())
                            {
                                var model = db.tables.Tasks.AsNoTracking().First(tk => tk.TaskName == _taskDto.TaskName);
                                model.DesignatedAGVName = _taskDto.DesignatedAGVName;
                                model.isSpeficVehicleAssigned = _taskDto.isSpeficVehicleAssigned;
                                await AGVSSerivces.DATABASE.ModifyTaskDto(model);
                            }
                        }
                    }
                }


                catch (Exception ex)
                {
                    logger.Error(ex);
                    continue;
                }
            }

        }

        private bool TryAssignDedicateVehicle(clsTaskDto taskDto, out IAGV assignedAGV, out bool isNeedUseDedicateVehicleButNoAGVReady)
        {
            assignedAGV = null;
            isNeedUseDedicateVehicleButNoAGVReady = false;

            var dedicateVehicles = VMSManager.AllAGV.Where(agv => agv.options.IsDedicateVehicle)
                                                    .Where(agv => agv.options.DedicateServiceStations.Contains(taskDto.From_Station_Tag) || agv.options.DedicateServiceStations.Contains(taskDto.To_Station_Tag))
                                                    .OrderByDescending(agv => agv.online_state == ONLINE_STATE.ONLINE ? 1 : 0).ToList();

            if (dedicateVehicles.Any())
            {
                var _usableVehicles = dedicateVehicles.Where(agv => agv.CheckOutOrderExecutableByBatteryStatusAndChargingStatus(ACTION_TYPE.Carry, out string msg))
                                                      .ToList();

                isNeedUseDedicateVehicleButNoAGVReady = !_usableVehicles.Any();

                if (_usableVehicles.Any())
                    assignedAGV = _usableVehicles.First();

                return true;
            }

            return false;
        }

        private void TryGetNotAssignToVehiclesByRules(clsTaskDto taskDto, out List<string> noAssignToCandidateAGVNameList)
        {
            noAssignToCandidateAGVNameList = new List<string>();

            noAssignToCandidateAGVNameList = vehicleAssignmentRules.SelectMany(rule => rule.GetNotAssignedVehicles(taskDto).Select(agv => agv.Name))
                                                                   .ToList();
        }

        /// <summary>
        /// 尋找最佳的AGV
        /// 策略: 如果是取放貨、 找離目的地最近的車
        /// 如果是搬運任務，找離起點最近的車
        /// </summary>
        /// <param name="taskDto"></param>
        /// <returns></returns>
        private async Task<(IAGV agv, bool isSpeficVehilceAssinged)> GetOptimizeAGVToExecuteTaskAsync(clsTaskDto taskDto, List<string> List_ExceptAGV)
        {
            MapPoint goalStation = null;
            MapPoint FromStation = null;
            MapPoint ToStation = null;
            List<AGV_TYPE> EQAcceptEQTypes = new List<AGV_TYPE>() { AGV_TYPE.Any };
            int goalSlotHeight = 0;
            if (taskDto.Action == ACTION_TYPE.Unload)
            {
                goalSlotHeight = int.Parse(taskDto.To_Slot);
                StaMap.TryGetPointByTagNumber(int.Parse(taskDto.To_Station), out goalStation);
                EQAcceptEQTypes = Tools.GetStationAcceptAGVType(goalStation, goalSlotHeight);
            }
            else if (taskDto.Action == ACTION_TYPE.Carry)
            {

                int fromSlotHeight = int.Parse(taskDto.From_Slot);
                int toSlotHeight = int.Parse(taskDto.To_Slot);

                if (taskDto.isOrderReStartAtTransferStation)
                {
                    StaMap.TryGetPointByTagNumber(taskDto.TransferFromTag, out FromStation);
                    fromSlotHeight = 0;
                }
                else
                    StaMap.TryGetPointByTagNumber(int.Parse(taskDto.From_Station), out FromStation);

                StaMap.TryGetPointByTagNumber(int.Parse(taskDto.To_Station), out ToStation);


                List<AGV_TYPE> fromstation_agvtype = Tools.GetStationAcceptAGVType(FromStation, fromSlotHeight, isFindTransferStation: true);
                goalStation = FromStation;


                EQAcceptEQTypes = fromstation_agvtype;
            }


            bool hasVehicle = specificVehicleAssinger.TryGetSpeficVehicle(taskDto, out IAGV speficVehicle);
            if (hasVehicle)
            {
                return (speficVehicle, true);
            }
            List<IAGV> agvSortedByDistance = new List<IAGV>();
            try
            {
                List<object> temp = new List<object>();

                IReadOnlyList<IAGV> agvCandicators = VMSManager.AllAGV.Where(agv => (EQAcceptEQTypes.Contains(AGV_TYPE.Any) || EQAcceptEQTypes.Contains(agv.model)) && agv.online_state == ONLINE_STATE.ONLINE && !agv.IsSolvingTrafficInterLock)
                                                                      .ToList();

                ConcurrentDictionary<IAGV, double> agvDistance = new ConcurrentDictionary<IAGV, double>();

                VehicleExecuteOrderCostCalculator costCalculator = new();

                Dictionary<IAGV, double> costMap = agvCandicators.ToDictionary(agv => agv, agv => costCalculator.GetCostWhenOrderAdd(agv, taskDto))
                                                                 .OrderBy(p => p.Value)
                                                                 .ToDictionary(p => p.Key, p => p.Value);
                agvSortedByDistance = costMap.Keys.ToList();
                //foreach (IAGV agv in agvCandicators)
                //{
                //    try
                //    {
                //        double distance = Tools.ElevateDistanceToGoalStation(goalStation, goalSlotHeight, agv);
                //        if (distance != double.MaxValue)
                //            agvDistance.TryAdd(agv, distance);
                //    }
                //    catch
                //    {
                //    }
                //}

                //agvSortedByDistance = agvDistance.OrderByDescending(agv => agv.Key.online_state)
                //                                 .ThenBy(agv => agv.Value)
                //                                 .Select(kp => kp.Key)
                //                                 .ToList();
            }
            catch (Exception ex)
            {
                throw;
            }

            var AGVListRemoveTaskAGV = agvSortedByDistance.Where(item => !List_ExceptAGV.Contains(item.Name));
            AGVListRemoveTaskAGV = AGVListRemoveTaskAGV.Where(item => item.states.AGV_Status != MAIN_STATUS.Charging || item.states.AGV_Status == MAIN_STATUS.Charging);

            if ((taskDto.Action == ACTION_TYPE.Unload || taskDto.Action == ACTION_TYPE.Load || taskDto.Action == ACTION_TYPE.Carry) && taskDto.To_Station_AGV_Type != AGV_TYPE.Any)
            {
                AGVListRemoveTaskAGV = AGVListRemoveTaskAGV.Where(agv => agv.model == taskDto.To_Station_AGV_Type);
            }
            AGVListRemoveTaskAGV = AGVListRemoveTaskAGV.Where(agv => agv.CheckOutOrderExecutableByBatteryStatusAndChargingStatus(taskDto.Action, out string _));

            if (AGVListRemoveTaskAGV.Count() == 0)
                return (null, false);
            if (AGVListRemoveTaskAGV.Count() > 1)
            {
                if (AGVListRemoveTaskAGV.All(agv => agv.main_state == MAIN_STATUS.RUN))
                    return (AGVListRemoveTaskAGV.FirstOrDefault(), false);
            }
            return (AGVListRemoveTaskAGV.First(), false);
        }

        internal void SeEQStationDedicatedSetting(List<EQStationDedicatedSetting> eQStationDedicatedSettings)
        {
            eqStationDedicatedConfig.EQStationDedicatedSettings = eQStationDedicatedSettings;
            eqStationDedicatedConfig.Save();
        }

        internal void UpdateVehicleAssignmentRules(List<Dictionary<string, object>> rules)
        {

            foreach (var item in rules)
            {
                if (!item.TryGetValue("Enabled", out object _enableBool))
                    continue;

                if (!item.TryGetValue("Name", out object _ruleNameStr))
                    continue;

                bool ruleEnabled = bool.Parse(_enableBool.ToString());
                string ruleName = _ruleNameStr.ToString();

                var rule = vehicleAssignmentRules.FirstOrDefault(rule => rule.Name == ruleName);
                if (rule == null)
                    continue;

                rule.Enabled = ruleEnabled;
            }
            File.WriteAllText(vehicleAssignmentRulesJsonFileFullName, JsonSerializer.Serialize(vehicleAssignmentRules, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
