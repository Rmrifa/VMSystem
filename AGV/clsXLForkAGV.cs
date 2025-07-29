using AGVSystemCommonNet6;
using AGVSystemCommonNet6.DATABASE;
using AGVSystemCommonNet6.Microservices.VMS;
using static AGVSystemCommonNet6.clsEnums;

namespace VMSystem.AGV
{
    public class clsXLForkAGV:clsAGV
    {
        public override clsEnums.VMS_GROUP VMSGroup { get; set; } = clsEnums.VMS_GROUP.GPM_FORK;
        public override AGV_TYPE model { get; set; } = AGV_TYPE.FORK_XL;

        public clsXLForkAGV(string name, clsAGVOptions options, AGVSDbContext dbContext) : base(name, options, dbContext)
        {
            // Constructor logic specific to XLForkAGV can be added here
        }
    }
}
