namespace Reeve.Plugins.Broadlink;

internal static class BroadlinkHolderFailure
{
    private const string InvalidArgument = "invalid-argument";
    private const string NotSupported = "not-supported";
    private const string Error = "error";
    private const string Timeout = "timeout";
    private const string SeeLog = "The log of the replica that holds the device has the reason.";
    private const string NotReached =
        "The remote could not be asked: it is not connected or did not answer, another device answers at its address, or the radio "
        + "frequency found for this code is no longer known. Check the plugin's health; if the remote is connected, cancel and start the action again.";

    public static string? ExplainSwitch(string reasonCode) => reasonCode == Error
        ? $"The device was not switched, or only partly: it is not connected, another device answers at its address, or it refused the command. {SeeLog}"
        : null;

    public static string? Explain(BroadlinkRawOperation operation, string reasonCode) => (operation, reasonCode) switch
    {
        (BroadlinkRawOperation.Send, InvalidArgument) =>
            "No learned code has this name. Learn it first with the 'Learn a code' action.",
        (BroadlinkRawOperation.Send, NotSupported) =>
            "This device does not send this code: it is no universal remote, or the code is a radio code and the remote has no radio.",
        (BroadlinkRawOperation.Send, Error) =>
            $"The code was not sent: the remote is not connected, another device answers at its address, or it refused the code. {SeeLog}",
        (BroadlinkRawOperation.LearnStart, InvalidArgument) =>
            "A code with this name exists already. Delete it first or choose another name.",
        (BroadlinkRawOperation.LearnStart, NotSupported) =>
            "This device does not learn this kind of code: only a universal remote learns codes, and radio codes need an RM pro or RM4 pro.",
        (BroadlinkRawOperation.LearnStart, Error) =>
            $"The remote did not start listening. It may be unreachable or hold the most codes it can keep, or the 'storage' permission is missing. {SeeLog}",
        (BroadlinkRawOperation.LearnSweepCheck, Timeout) => BroadlinkPlugin.NoSignalYet,
        (BroadlinkRawOperation.LearnCapture, Timeout) => BroadlinkPlugin.NoCodeYet,
        (BroadlinkRawOperation.LearnSweepCheck or BroadlinkRawOperation.LearnCapture, Error) => NotReached,
        (BroadlinkRawOperation.DeleteCode, InvalidArgument) => "No learned code has this name.",
        _ => null,
    };
}
