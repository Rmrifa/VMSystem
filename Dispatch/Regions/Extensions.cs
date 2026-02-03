using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.MAP;
using VMSystem.Extensions;

namespace VMSystem.Dispatch.Regions
{
    public static class RegionExtensions
    {

        public static bool IsAnyVehicleWillGoToRegionOfSpeficTag(this int stationTag)
        {
            //All stations vehicle will go to get cargo (As source of carry order)
            MapPoint chargeStationMpt = StaMap.GetPointByTagNumber(stationTag);
            List<int> tagsOfAllVehicleWillGo = DatabaseCaches.TaskCaches.GetWorkStationTagsVehicleGoToInFeature();
            return tagsOfAllVehicleWillGo.Select(tag => StaMap.GetPointByTagNumber(tag).GetRegion())
                                  .Any(region => region.RegionType != MapRegion.MAP_REGION_TYPE.UNKNOWN && region.Name == chargeStationMpt.GetRegion().Name);
        }
        public static bool IsAnyVehicleWillGoToRegionOfSpeficTag(this MapPoint stationPt)
        {
            return stationPt.TagNumber.IsAnyVehicleWillGoToRegionOfSpeficTag();
        }

        public static bool IsAnyVehicleWillGoThisPoint(this MapPoint stationPt)
        {
            List<int> tagsOfAllVehicleWillGo = DatabaseCaches.TaskCaches.GetWorkStationTagsVehicleGoToInFeature();
            return tagsOfAllVehicleWillGo.Contains(stationPt.TagNumber);
        }
    }
}
