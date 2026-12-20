using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Marshals JS interop calls (WebGL, Web Audio, OPFS persistence) from background worker threads
/// onto the browser main thread, where DOM/WebGL/Audio APIs live.
/// </summary>
public static class WasmMainThread
{
    private static readonly ConcurrentQueue<Action> pendingActions = new();
    private static int mainThreadId;
    private static volatile bool supportsRealThreads;

    public static bool SupportsRealThreads => supportsRealThreads;

    public static bool IsMainThread
    {
        get
        {
            int id = Volatile.Read(ref mainThreadId);
            return id == 0 || Environment.CurrentManagedThreadId == id;
        }
    }

    public static void Initialize(bool enableRealThreads)
    {
        Volatile.Write(ref mainThreadId, Environment.CurrentManagedThreadId);
        supportsRealThreads = enableRealThreads;
    }

    public static void Post(Action action)
    {
        if (action == null)
            return;

        if (IsMainThread || !supportsRealThreads)
        {
            action();
            return;
        }

        pendingActions.Enqueue(action);
    }

    public static void Invoke(Action action)
    {
        if (action == null)
            return;

        if (IsMainThread || !supportsRealThreads)
        {
            action();
            return;
        }

        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);
        pendingActions.Enqueue(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                done.Set();
            }
        });

        done.Wait();
        if (captured != null)
            ExceptionDispatchInfo.Capture(captured).Throw();
    }

    public static T Invoke<T>(Func<T> func)
    {
        if (IsMainThread || !supportsRealThreads)
            return func();

        T result = default!;
        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);
        pendingActions.Enqueue(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                done.Set();
            }
        });

        done.Wait();
        if (captured != null)
            ExceptionDispatchInfo.Capture(captured).Throw();

        return result;
    }

    public static int DrainPending(int maxActions = 256)
    {
        if (!IsMainThread)
            return 0;

        int executed = 0;
        while (executed < maxActions && pendingActions.TryDequeue(out var action))
        {
            executed++;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[OsuWasm.MainThread] Dispatched action failed: {ex}");
            }
        }

        return executed;
    }
}
