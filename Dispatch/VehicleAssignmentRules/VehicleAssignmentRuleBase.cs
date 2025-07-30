using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.MAP;
using System;
using System.Collections.Generic;
using VMSystem.AGV;

namespace VMSystem.Dispatch.VehicleAssignmentRules
{
    public class VehicleAssignmentRuleBase
    {
        public bool Enabled { get; set; } = true;

        public string Name => this.GetType().Name;

        protected clsTaskDto _taskDto;
        protected bool isCarryOrder => _taskDto.Action == AGVSystemCommonNet6.AGVDispatch.Messages.ACTION_TYPE.Carry;

        protected MapPoint sourceMapPoint => StaMap.GetPointByTagNumber(_taskDto.From_Station_Tag);
        protected MapPoint destineMapPoint => StaMap.GetPointByTagNumber(_taskDto.To_Station_Tag);

        public HashSet<IAGV> GetNotAssignedVehicles(clsTaskDto taskDto)
        {
            if (!Enabled || taskDto == null)
                return new HashSet<IAGV>();

            _taskDto = taskDto;
            return _GetNotAssignedVehiclesImp();
        }

        /// <summary>
        /// 實作 取得不可成為候選車輛的方法
        /// </summary>
        /// <returns></returns>
        protected virtual HashSet<IAGV> _GetNotAssignedVehiclesImp()
        {
            return new HashSet<IAGV>();
        }
    }
}
