using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

// The thread state tells the fixture the production method has actually entered Monitor.Wait.
public sealed class RestartJoinWait
{
    private readonly Thread thread;
    public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public RestartJoinWait(MethodInfo wait)
    {
        thread = new Thread(() =>
        {
            try { Finished.SetResult((bool)wait.Invoke(null, new object?[] { "PrisonStart", 2200, null })!); }
            catch (Exception error) { Finished.SetException(error); }
        }) { IsBackground = true };
        thread.Start();
    }
    public bool Waiting => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0;
}
