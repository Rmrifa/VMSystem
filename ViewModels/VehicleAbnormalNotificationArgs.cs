namespace VMSystem.ViewModels
{
    public class VehicleAbnormalNotificationArgs
    {
        public string vehicleName { get; set; } = string.Empty;
        public string title { get; set; } = string.Empty;
        public string message { get; set; } = string.Empty;
        public string type { get; set; } = string.Empty;

        public string key => $"{vehicleName}-{title}-{message}-{type}";
    }
}
