using AGVSystemCommonNet6;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VMSystem.Dispatch;
using VMSystem.Dispatch.Configurations;
using VMSystem.Dispatch.VehicleAssignmentRules;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.Parameters;
using static VMSystem.TrafficControl.Parameters.clsTrafficControlParameters;

namespace VMSystem.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class DispatchSettingController : ControllerBase
    {
        clsOptimizeAGVDispatcher _optimizeAGVDispatcher;
        public DispatchSettingController(clsOptimizeAGVDispatcher optimizeAGVDispatcher)
        {
            _optimizeAGVDispatcher = optimizeAGVDispatcher;
        }

        [HttpGet("TrafficControlParameters")]
        public async Task<clsTrafficControlParameters> GetTrafficControlParameters()
        {
            return TrafficControlCenter.TrafficControlParameters;
        }

        [HttpPost("TrafficControlParameters")]
        public async Task<clsTrafficControlParameters> UpdateTrafficControlParameters([FromBody] clsTrafficControlParameters parameters)
        {
            TrafficControlCenter.UpdateTrafficControlParameters(parameters);
            return TrafficControlCenter.TrafficControlParameters;
        }

        [HttpGet("VehicleAssignmentPolicy")]
        public async Task<VehicleAssignmentPolicy> GetVehicleAssignmentPolicy()
        {
            return TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy;
        }

        [HttpPost("VehicleAssignmentPolicy")]
        public async Task<VehicleAssignmentPolicy> UpdateVehicleAssignmentPolicy([FromBody] VehicleAssignmentPolicy policy)
        {
            TrafficControlCenter.UpdateVehicleAssignmentPolicy(policy);
            return TrafficControlCenter.TrafficControlParameters.vehicleAssignmentPolicy;
        }

        [HttpGet("GetEQStationDedicatedSetting")]
        public async Task<List<EQStationDedicatedSetting>> GetEQStationDedicatedSetting()
        {
            return _optimizeAGVDispatcher.eqStationDedicatedConfig.EQStationDedicatedSettings;
        }

        [HttpPost("SetEQStationDedicatedSetting")]
        public async Task SeEQStationDedicatedSetting([FromBody] List<EQStationDedicatedSetting> EQStationDedicatedSettings)
        {
            _optimizeAGVDispatcher.SeEQStationDedicatedSetting(EQStationDedicatedSettings);
        }

        [HttpGet("VehicleAssignmentRules")]
        public async Task<List<VehicleAssignmentRuleBase>> GetCurrentVehicleAssignmentRules()
        {
            _optimizeAGVDispatcher.RestoreRulesSettingFromJsonFile();
            return _optimizeAGVDispatcher.vehicleAssignmentRules;
        }

        [HttpPost("SaveVehicleAssignmentRules")]
        public async Task<List<VehicleAssignmentRuleBase>> SaveVehicleAssignmentRules([FromBody] List<Dictionary<string, object>> rules)
        {
            _optimizeAGVDispatcher.UpdateVehicleAssignmentRules(rules);
            return _optimizeAGVDispatcher.vehicleAssignmentRules;
        }

    }
}
