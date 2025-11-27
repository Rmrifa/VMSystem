using AGVSystemCommonNet6;
using AGVSystemCommonNet6.MAP;
using static AGVSystemCommonNet6.MAP.MapPoint;

namespace VMSystem.Dispatch.Equipment
{
    public class EquipmentStore
    {
        public static Dictionary<string, clsEqInformation> EquipmentInfo = new Dictionary<string, clsEqInformation>();

        internal static List<clsEnums.AGV_TYPE> GetEQAcceptAGVType(int tagNumber, int slotHeight = 0, bool isFindTransferStation = false)
        {
            clsEqInformation eqInfo = null;

            if (isFindTransferStation)
                eqInfo = EquipmentInfo.Values.FirstOrDefault(eq => (eq.Tag == tagNumber) && eq.Height == 0);
            else
                eqInfo = EquipmentInfo.Values.FirstOrDefault(eq => (eq.Tag == tagNumber || eq.SecondaryTag == tagNumber) && eq.Height == slotHeight);

            if (eqInfo != null)
            {
                return new List<clsEnums.AGV_TYPE> { eqInfo.Accept_AGV_Type };
            }

            STATION_TYPE stationTpye = StaMap.GetPointByTagNumber(tagNumber).StationType;

            if (slotHeight > 0 || stationTpye == STATION_TYPE.Buffer || stationTpye == STATION_TYPE.Charge_Buffer)
            {
                return new List<clsEnums.AGV_TYPE> { clsEnums.AGV_TYPE.FORK, clsEnums.AGV_TYPE.FORK_XL };
            }
            return new();
        }

        internal static List<int> GetTransferTags(int stationTag)
        {
            clsEqInformation eqInfo = EquipmentInfo.Values.FirstOrDefault(eq => eq.Tag == stationTag || eq.SecondaryTag == stationTag);
            if (eqInfo == null)
            {
                return new();
            }

            return eqInfo.AllowTransferToTags;

        }
    }
}
