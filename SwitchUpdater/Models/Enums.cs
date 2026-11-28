namespace SwitchUpdater.Models;

public enum SwitchType
{
    FortiSwitch,
    CiscoCbs,
}

public enum SwitchStatus
{
    Pending,
    Queued,
    Running,
    Rebooting,
    Success,
    Warning,
    Failed,
    Cancelled,
}
