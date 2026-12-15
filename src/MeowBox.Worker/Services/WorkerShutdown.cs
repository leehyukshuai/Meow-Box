using MeowBox.Core.Contracts;

namespace MeowBox.Worker.Services;

internal sealed class WorkerShutdown
{
    private readonly CancellationTokenSource _running = new();
    private int _stopping;

    public CancellationToken Running => _running.Token;

    public bool TryAccept(string command) => command == WorkerCommandType.StopWorker
        ? BeginStop()
        : Volatile.Read(ref _stopping) == 0;

    public bool BeginStop()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0)
        {
            return false;
        }

        _running.Cancel();
        return true;
    }
}
