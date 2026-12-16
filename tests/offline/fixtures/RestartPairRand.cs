using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

// Substitute only the native RNG store. The compiled mod still chooses, claims and
// consumes the pair through its production TCP/Steam ingress and loader methods.
public static class RestartPairRand
{
    public static double Seed;

    public static bool BeforeSet(double __0)
    {
        Seed = __0;
        return false;
    }

    public static Task<bool> WaitForPair(MethodInfo loader, object rng, int seedTimeoutMs, int graphTimeoutMs)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                object[] arguments = loader.GetParameters().Length == 4
                    ? new[] { "PrisonStart", rng, seedTimeoutMs, graphTimeoutMs }
                    : new[] { "PrisonStart", rng, seedTimeoutMs };
                result.SetResult((bool)loader.Invoke(null, arguments)!);
            }
            catch (System.Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        thread.Start();
        if (!SpinWait.SpinUntil(() => result.Task.IsCompleted || (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, 3000))
            throw new System.TimeoutException("Loader did not enter the seed/graph wait");
        return result.Task;
    }
}
