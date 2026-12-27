namespace Reeve.Plugins.Broadlink;

internal static class BroadlinkHolderFailure
{
    private const string InvalidArgument = "invalid-argument";
    private const string NotSupported = "not-supported";
    private const string Error = "error";
    private const string SeeLog = "If this repeats, the log of the replica that holds the remote has the reason.";

    public static string? Explain(BroadlinkRawOperation operation, string reasonCode) => (operation, reasonCode) switch
    {
        (BroadlinkRawOperation.Send, InvalidArgument) =>
            "No learned code has this name. Learn it first with the 'Learn a code' action.",
        (BroadlinkRawOperation.Send, NotSupported) =>
            "This device does not send this code: it is no universal remote, or the code is a radio code and the remote has no radio.",
        (BroadlinkRawOperation.LearnStart, InvalidArgument) =>
            "A code with this name exists already. Delete it first or choose another name.",
        (BroadlinkRawOperation.LearnStart, NotSupported) =>
            "This device does not learn this kind of code: only a universal remote learns codes, and radio codes need an RM pro or RM4 pro.",
        (BroadlinkRawOperation.LearnStart, Error) =>
            $"The remote did not start listening. It may be unreachable or hold the most codes it can keep, or the 'storage' permission is missing. {SeeLog}",
        (BroadlinkRawOperation.LearnSweepCheck, Error) =>
            $"No radio signal was found yet. Keep holding the button and continue. {SeeLog}",
        (BroadlinkRawOperation.LearnCapture, Error) =>
            $"No code was received yet. Press the button on your remote and continue. {SeeLog}",
        (BroadlinkRawOperation.DeleteCode, InvalidArgument) => "No learned code has this name.",
        _ => null,
    };
}
