namespace SwitchUpdater.Models;

/// <summary>How the firmware step runs (only matters when "Upgrade" is on).</summary>
public enum UpgradeMode
{
    /// <summary>Download, install and reboot in one go.</summary>
    Full,
    /// <summary>Download and install without rebooting (types with stage commands); other types are left alone.</summary>
    StageOnly,
    /// <summary>Reboot into the staged image; switches with nothing staged get a full update.</summary>
    ActivateStaged,
}

/// <summary>Overall result/state of a switch (drives the colour in the UI).</summary>
public enum SwitchStatus
{
    Pending,
    Queued,
    Running,
    Success,
    Warning,
    Failed,
    Cancelled,
}

/// <summary>Where in the workflow a switch is (or was when it stopped).</summary>
public enum Stage
{
    None,
    Starting,
    FetchingSwitchInformation,
    BackingUpConfiguration,
    CollectingTables,
    RunningPreCommands,
    DownloadingFile,
    ValidatingFile,
    RebootingForUpdate,
    VerifyingVersion,
    RunningPostCommands,
    RunningScript,
    WaitingForReboot,
    Done,
}

public static class EnumText
{
    public static string Text(this Stage s) => s switch
    {
        Stage.None => "",
        Stage.Starting => "Starting",
        Stage.FetchingSwitchInformation => "Fetching Switch Information",
        Stage.BackingUpConfiguration => "Backing Up Configuration",
        Stage.CollectingTables => "Collecting Tables",
        Stage.RunningPreCommands => "Running PreCommands",
        Stage.DownloadingFile => "Downloading File",
        Stage.ValidatingFile => "Validating File",
        Stage.RebootingForUpdate => "Rebooting for update",
        Stage.VerifyingVersion => "Verifying Version",
        Stage.RunningPostCommands => "Running Post Commands",
        Stage.RunningScript => "Running Script",
        Stage.WaitingForReboot => "Waiting for Reboot",
        Stage.Done => "Done",
        _ => s.ToString(),
    };
}
