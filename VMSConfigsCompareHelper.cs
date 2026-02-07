using AGVSystemCommonNet6.Configuration;
using AGVSystemCommonNet6.Utilis.Snap;
using System;
using System.Collections.Generic;
using VMSystem.TrafficControl;
using VMSystem.TrafficControl.Parameters;

namespace VMSystem
{
    public class VMSConfigsCompareHelper : AppConfigsCompareHelper
    {

        public override List<CompareResultWrapper> Compare(DateTime date)
        {
            string snapshotOfDate = Path.Combine(SystemConfigsSnapshotFolder, date.ToString("yyyy-MM-dd"));
            List<CompareResultWrapper> resultCollection = new List<CompareResultWrapper>();
            try
            {
                var trafficControlParamsCompareResult = GetCompareResult<clsTrafficControlParameters>(Path.Combine(snapshotOfDate, "TrafficControlParams.json"), Path.Combine(AGVSConfigulator.ConfigsFilesFolder, "TrafficControlParams.json"));
                if (trafficControlParamsCompareResult != null && trafficControlParamsCompareResult.Any())
                    resultCollection.Add(new CompareResultWrapper() { classifyName = "TrafficControlParams.json", diffResultList = trafficControlParamsCompareResult });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
            }
            return resultCollection;
        }
    }
}
