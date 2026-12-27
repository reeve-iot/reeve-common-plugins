using System.Runtime.ExceptionServices;
using Reeve.Plugins.LgThinQ.Api;

namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQAttempts
{
    private const int FailuresInARowBeforeGivingUp = 3;

    private bool anySucceeded;
    private int inARow;
    private Exception? last;

    public int Failures { get; private set; }

    public bool AnyFailed => Failures > 0;

    public static bool IsTransient(Exception ex) =>
        ex is OperationCanceledException or ThinQApiException { Kind: ThinQErrorKind.Unconfirmed } or ThinQApiException { Code: ThinQErrors.WithoutCode };

    public void Succeeded()
    {
        anySucceeded = true;
        inARow = 0;
    }

    public void Failed(Exception ex)
    {
        Failures++;
        last = ex;
        if (++inARow >= FailuresInARowBeforeGivingUp)
        {
            ExceptionDispatchInfo.Throw(ex);
        }
    }

    public void ThrowIfNothingWorked()
    {
        if (!anySucceeded && last is not null)
        {
            ExceptionDispatchInfo.Throw(last);
        }
    }
}
