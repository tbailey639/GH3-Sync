using System.Diagnostics;

namespace GH3_Sync;

// Requests and continuations run on the dispatcher. Only the supplied scan uses a worker.
internal sealed class LibraryRefresh<T>
{
    private TaskCompletionSource? active;
    private bool repeat;
    private int generation;
    public bool Busy => active != null;
    public TimeSpan? LastScan { get; private set; }
    public TimeSpan? LastApply { get; private set; }

    public void Supersede()
    {
        generation++;
        repeat = false;
    }

    public Task Request(bool force, Func<Task<T>> scan, Action<T> apply)
    {
        if (active != null)
        {
            if (force)
            {
                generation++;
                repeat = true;
            }
            return active.Task;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        active = completion;
        _ = Drain(completion, scan, apply);
        return completion.Task;
    }

    private async Task Drain(TaskCompletionSource completion, Func<Task<T>> scan, Action<T> apply)
    {
        try
        {
            do
            {
                repeat = false;
                var started = generation;
                var timer = Stopwatch.StartNew();
                T result;
                try { result = await scan(); }
                catch when (started != generation) { continue; }
                if (started != generation) continue;
                LastScan = timer.Elapsed;
                timer.Restart();
                apply(result);
                LastApply = timer.Elapsed;
            } while (repeat);
            active = null;
            completion.SetResult();
        }
        catch (Exception ex)
        {
            active = null;
            completion.SetException(ex);
        }
    }
}
