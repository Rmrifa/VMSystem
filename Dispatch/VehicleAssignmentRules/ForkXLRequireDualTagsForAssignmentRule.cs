using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.MAP;
using System.Collections.Generic;
using System.Diagnostics;
using VMSystem.AGV;
using VMSystem.VMS;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    /// <summary>
    /// 此規則為僅允許配置雙
    /// </summary>
    public class ForkXLRequireDualTagsForAssignmentRule : VehicleAssignmentRuleBase
    {
        protected override HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {

            if (!isCarryOrder)
                return new HashSet<IAGV>();
            //檢查起點與終點都有配置雙 TAG

            bool isSourceHasTwoTagSetup = StaMap.Map.GetOtherPointInSameWorkStation(sourceMapPoint.TagNumber) != null;
            bool isDestineHasTwoTagSetup = StaMap.Map.GetOtherPointInSameWorkStation(destineMapPoint.TagNumber) != null;

            if (!isSourceHasTwoTagSetup || !isDestineHasTwoTagSetup)
            {
                return VMSManager.AllAGV.Where(v => v.model == AGVSystemCommonNet6.clsEnums.AGV_TYPE.FORK_XL).ToHashSet();
            }

            return base._GetNotAssignedVehiclesImp();
        }
    }
}
