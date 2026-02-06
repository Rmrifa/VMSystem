using AGVSystemCommonNet6;
using AGVSystemCommonNet6.AGVDispatch;
using AGVSystemCommonNet6.AGVDispatch.Messages;
using AGVSystemCommonNet6.Alarm;
using AGVSystemCommonNet6.MAP;
using System.Text.Json.Serialization;
using VMSystem.AGV.TaskDispatch.OrderHandler;
using static AGVSystemCommonNet6.clsEnums;
using static VMSystem.AGV.clsAGVTaskDisaptchModule;

namespace VMSystem.AGV.TaskDispatch
{
    public interface IAGVTaskDispather
    {
        public enum WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY
        {
            PLEASE_WAIT,
            PLEASE_YIELD_ME
        }
        Task Run();
        List<clsTaskDto> taskList { get; }
        IReadOnlyList<clsTaskDto> TasksByPriority { get; }
        Task<int> TaskFeedback(FeedbackData feedbackData);
        Task<SimpleRequestResponse> PostTaskRequestToAGVAsync(clsTaskDownloadData request);
        void DispatchTrafficTask(clsTaskDownloadData task_download_data);
        WAITING_FOR_MOVE_AGV_CONFLIC_ACTION_REPLY AGVWaitingYouNotify(IAGV agv);
        void AGVNotWaitingYouNotify(IAGV agv);

        AGV_ORDERABLE_STATUS OrderExecuteState { get; set; }
        public OrderHandlerBase OrderHandler { get; set; }
        string ExecutingTaskName { get; set; }

        Dictionary<int, List<MapPoint>> Dict_PathNearPoint { get; set; }

        public Task<int> TryAppendTasksToQueue(List<clsTaskDto> tasksCollection);
        Task<(bool confrim, ALARMS alarm_code)> CheckTaskOrderContentAndTryFindBestWorkStation(clsTaskDto _ExecutingTask);
        void HandleDestineStartChangeEvent(object? sender, int e);
        CancellationTokenSource autoChargeDelayCts { get; protected set; }

        internal void AbortAutoChargeDelayWait()
        {
            autoChargeDelayCts?.Cancel();
        }
    }

    public class clsWaitingInfo
    {
        public enum WAIT_STATUS
        {
            NO_WAIT, GO_TO_WAIT_PT, WAITING
        }
        [JsonIgnore]
        [NonSerialized]
        internal IAGV Agv;
        public WAIT_STATUS Status { get; set; }
        [JsonIgnore]
        [NonSerialized]
        public static Action<clsWaitingInfo> OnAGVWaitingStatusChanged;
        private bool _IsWaiting = false;
        public bool IsWaiting
        {
            get => _IsWaiting;
            set
            {
                if (_IsWaiting != value)
                {
                    _IsWaiting = value;
                }
            }
        }
        public string Descrption { get; private set; } = "";

        public DateTime StartWaitingTime { get; private set; }
        public clsWaitingInfo()
        {

        }
        public clsWaitingInfo(IAGV Agv)
        {
            this.Agv = Agv;
        }
        public void SetStatusNoWaiting()
        {
            SetStatusNoWaiting(this.Agv);
        }
        public void SetStatusNoWaiting(IAGV Agv)
        {
            Status = WAIT_STATUS.NO_WAIT;
            this.Agv = Agv;
            this.IsWaiting = false;
            //if (OnAGVWaitingStatusChanged != null)
            //    OnAGVWaitingStatusChanged(this);
        }

        internal void SetStatusWaitingConflictPointRelease(List<int> blockedTags)
        {
            SetStatusWaitingConflictPointRelease(blockedTags, $"等待-{string.Join(",", blockedTags)}可通行");
        }

        internal void SetStatusWaitingConflictPointRelease(List<int> blockedTags, string customMessage, bool append = false)
        {
            string msg = append ? Descrption += customMessage : customMessage;
            this.IsWaiting = true;
            Descrption = msg;
            StartWaitingTime = DateTime.Now;
            Status = WAIT_STATUS.WAITING;
        }

        internal void SetDisplayMessage(string message, bool append = false)
        {
            SetStatusWaitingConflictPointRelease(new List<int>(), message);
        }

    }
}
