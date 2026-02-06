using AGVSystemCommonNet6.AGVDispatch.RunMode;
using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.Sys.ProgramUpdates;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using System;
using System.Text;
using VMSystem.VMS;

namespace VMSystem.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class SystemController : ControllerBase
    {
        SECSConfigsService sECSConfigsService;
        public SystemController(SECSConfigsService sECSConfigsService)
        {
            this.sECSConfigsService = sECSConfigsService;
        }

        [HttpGet("VMSAliveCheck")]
        public async Task<IActionResult> AliveCheckHttp()
        {
            return Ok(true);
        }


        /// <summary>
        /// 院運模式
        /// </summary>
        /// <param name="mode"></param>
        /// <returns></returns>
        [HttpPost("RunMode")]
        public async Task<IActionResult> RunMode(RUN_MODE mode, bool? forecing_change = false)
        {
            bool confirm = SystemModes.RunModeSwitch(mode, out string message);
            return Ok(new { confirm = confirm, message });
        }

        /// <summary>
        /// 院運模式
        /// </summary>
        /// <param name="mode"></param>
        /// <returns></returns>
        [HttpPost("ProcessSimulationMode")]
        public async Task ProcessSimulationMode(bool enable = false)
        {
            SystemModes.ProcessSimulationMode(enable);
        }


        [HttpGet("T1Timeout_Simulation_OnlineModeQuery")]
        public async Task Simulation(bool enable)
        {
            VMSManager.Tests.AGVOnlineModeQueryT1TimeoutSimulationFlag = enable;
        }

        [HttpGet("T1Timeout_Simulation_RunningStatusReport")]
        public async Task T1Timeout_Simulation_RunningStatusReport(bool enable)
        {
            VMSManager.Tests.AGVRunningStatusReportT1TimeoutSimulationFlag = enable;
        }

        [HttpGet("T1Timeout_Simulation_TaskFeedback")]
        public async Task T1Timeout_Simulation_TaskFeedback(bool enable)
        {
            VMSManager.Tests.AGVTaskFeedfackReportT1TimeoutSimulationFlag = enable;
        }

        [HttpGet("GetVMSAppInfo")]
        public async Task<IActionResult> GetVMSAppInfo()
        {
            var appVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString();
            var _info = new
            {
                AppVersion = appVersion,
            };
            return Ok(_info);
        }

        [HttpGet("AliveCheck")]
        public async Task<IActionResult> AliveCheck()
        {
            return Ok();
        }


        [HttpPost("Update")]
        [DisableRequestSizeLimit]
        public async Task<IActionResult> Update()
        {
            ProgramUpdateService updateService = new ProgramUpdateService();
            ProgramUpdateResult result = await updateService.HandleUpdateFileUploaded(Request.Form.Files);
            return Ok(result);
        }

        [HttpGet("GetUnknownFlowID")]
        public async Task<string> GetUnknownFlowID(bool isRackUnknown)
        {
            if (isRackUnknown)
                return await AGVSConfigulator.GetRackUnknownFlowID();

            return await AGVSConfigulator.GetTrayUnknownFlowID();
        }


        [HttpGet("GetConfigsCompareToSnapStatus")]
        public async Task<List<AGVSystemCommonNet6.Utilis.Snap.AppConfigsCompareHelper.CompareResultWrapper>> GetConfigsCompareToSnapStatus(DateTime compareToDate)
        {
            VMSConfigsCompareHelper helper = new VMSConfigsCompareHelper();
            return helper.Compare(compareToDate);
        }

        [HttpPost("SECSConfigReloadInvoke")]
        public async Task SECSConfigReloadInvoke()
        {
            _ = sECSConfigsService.InitializeAsync(readOnly: true);
        }
    }
}
