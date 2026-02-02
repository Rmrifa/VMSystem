using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch.Model;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.MAP;
using VMSystem.AGV;
using VMSystem.VMS;

namespace VMSystem.Services
{

    public abstract class VehicleOnlineOfflineBase
    {
        protected ILogger<VehicleOnlineOfflineBase> logger;
        public VehicleOnlineOfflineBase(ILogger<VehicleOnlineOfflineBase> logger)
        {
            this.logger = logger;
        }

        public (ALARMS alarmCode, string message) StatusCheckWhenOnlineRequest(string VehicleName, out IAGV _vehicle)
        {
            _vehicle = GetVehicle(VehicleName);
            if (_vehicle == null)
            {
                logger.LogError($"車輛-{VehicleName} 未被系統註冊");
                return (ALARMS.GET_ONLINE_REQ_BUT_AGV_IS_NOT_REGISTED, $"車輛-{VehicleName} 未被系統註冊");
            }
            var MainStatusCheckResult = CheckMainStatus(_vehicle);

            if (MainStatusCheckResult.alarmCode != ALARMS.NONE)
            {
                logger.LogWarning($"車輛-{VehicleName} 無法上線 :{MainStatusCheckResult.message}");
                return MainStatusCheckResult;
            }

            var LocationCheckResult = CheckLocation(_vehicle);
            if (LocationCheckResult.alarmCode != ALARMS.NONE)
            {
                logger.LogWarning($"車輛-{VehicleName} 無法上線 :{LocationCheckResult.message}");
                return LocationCheckResult;
            }

            return (ALARMS.NONE, "");
        }

        public virtual (ALARMS alarmCode, string message) OnlineRequest(string VehicleName, out IAGV _vehicle)
        {
            throw new NotImplementedException();
        }
        public virtual (ALARMS alarmCode, string message) OfflineRequest(string VehicleName, out IAGV _vehicle)
        {
            _vehicle = GetVehicle(VehicleName);
            bool success = _vehicle.AGVOfflineFromAGVS(out string message);
            return (success ? ALARMS.NONE : ALARMS.SYSTEM_ERROR, message);

        }

        private IAGV GetVehicle(string VehicleName)
        {
            return VMSManager.GetAGVByName(VehicleName);
        }
        private (ALARMS alarmCode, string message) CheckLocation(IAGV _vehicle)
        {
            int _currentTagReport = _vehicle.states.Last_Visited_Node;

            if (!StaMap.TryGetPointByTagNumber(_currentTagReport, out MapPoint point))
            {
                return (ALARMS.GET_ONLINE_REQ_BUT_AGV_LOCATION_IS_NOT_EXIST_ON_MAP, $"車輛上報點位不存在於當前地圖");
            }
            else
            {
                clsCoordination currentCoord = _vehicle.states.Coordination;

                if (point.IsVirtualPoint)
                    return (ALARMS.CannotOnlineVehicleBecauseAtVirtualPoint, "車輛位於虛擬點時不可上線,請將車輛移動至Tag上 (Vehicle cannot online at a virtual point. Move to a Tag.)");

                if (point.CalculateDistance(currentCoord.X, currentCoord.Y) > 1.5)
                    return (ALARMS.GET_ONLINE_REQ_BUT_AGV_LOCATION_IS_TOO_FAR_FROM_POINT, "車輛當前位置距離上報點位過遠");
                return (ALARMS.NONE, "");
            }
        }

        private (ALARMS alarmCode, string message) CheckMainStatus(IAGV _vehicle)
        {
            bool _isVehicleDown = _vehicle.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.IDLE && _vehicle.main_state != AGVSystemCommonNet6.clsEnums.MAIN_STATUS.Charging;
            if (_isVehicleDown)
            {

                return (ALARMS.GET_ONLINE_REQ_BUT_AGV_STATE_ERROR, $"車輛-{_vehicle.Name} 當前狀態不可上線({_vehicle.main_state})");
            }
            return (ALARMS.NONE, "");

        }

    }

    public class VehicleOnlineOfflineControlService : VehicleOnlineOfflineBase
    {
        public VehicleOnlineOfflineControlService(ILogger<VehicleOnlineOfflineBase> logger) : base(logger)
        {
        }

        public override (ALARMS alarmCode, string message) OnlineRequest(string VehicleName, out IAGV Vehicle)
        {
            logger.LogWarning($"User 要求 {VehicleName} 上線");

            (ALARMS alarmCode, string message) checkStatus = base.StatusCheckWhenOnlineRequest(VehicleName, out Vehicle);
            if (checkStatus.alarmCode == ALARMS.NONE)
            {
                (bool success, int resultCode) = Vehicle.AGVOnlineFromAGVS(out string msg);
                return (success ? ALARMS.NONE : ALARMS.AGV_STATUS_DOWN, success ? "" : "AGV狀態錯誤無法上線");
            }
            return checkStatus;
        }
    }

    public class VehicleOnlineRequestByAGVService : VehicleOnlineOfflineBase
    {
        public VehicleOnlineRequestByAGVService(ILogger<VehicleOnlineOfflineBase> logger) : base(logger)
        {
        }

        public override (ALARMS alarmCode, string message) OnlineRequest(string VehicleName, out IAGV Vehicle)
        {
            logger.LogWarning($"車輛-{VehicleName} 請求上線");
            return base.OnlineRequest(VehicleName, out Vehicle);
        }
    }
}
