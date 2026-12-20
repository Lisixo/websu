using System.Reflection;
using osu.Framework.Development;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Threading;

namespace OsuWasm.Core.Platform;

/// <summary>
/// ThreadRunner that decouples <see cref="InputThread"/> onto a dedicated 1000Hz worker thread
/// when browser-wasm multithreading is active, leaving Update/Draw/Audio driven by rAF.
/// </summary>
public sealed class WasmThreadRunner : ThreadRunner
{
    private const double target_input_hz = 1000.0;

    private static readonly Action<ThreadRunner>? ensureCorrectExecutionModeDelegate;
    private static readonly FieldInfo? activeExecutionModeField;
    private static readonly FieldInfo? executionModeBackingField;
    private static readonly Func<ThreadRunner, ExecutionMode>? getExecutionModeDelegate;
    private static readonly Action<GameThread>? runSingleFrameDelegate;
    private static readonly Action? resetThreadSafetyDelegate;
    private static readonly bool reflectionAvailable;

    static WasmThreadRunner()
    {
        try
        {
            var ensureMethod = typeof(ThreadRunner).GetMethod(
                "ensureCorrectExecutionMode",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (ensureMethod != null)
                ensureCorrectExecutionModeDelegate = ensureMethod.CreateDelegate<Action<ThreadRunner>>();

            activeExecutionModeField = typeof(ThreadRunner).GetField(
                "activeExecutionMode",
                BindingFlags.Instance | BindingFlags.NonPublic);

            executionModeBackingField = typeof(ThreadRunner).GetField(
                "<ExecutionMode>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic);

            if (executionModeBackingField == null)
            {
                var execPropGet = typeof(ThreadRunner).GetProperty(
                    nameof(ExecutionMode),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
                if (execPropGet != null)
                    getExecutionModeDelegate = execPropGet.CreateDelegate<Func<ThreadRunner, ExecutionMode>>();
            }

            var runFrameMethod = typeof(GameThread).GetMethod(
                "RunSingleFrame",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (runFrameMethod != null)
                runSingleFrameDelegate = runFrameMethod.CreateDelegate<Action<GameThread>>();

            var resetSafetyMethod = typeof(ThreadSafety).GetMethod(
                "ResetAllForCurrentThread",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (resetSafetyMethod != null)
                resetThreadSafetyDelegate = resetSafetyMethod.CreateDelegate<Action>();

            reflectionAvailable = ensureCorrectExecutionModeDelegate != null
                && activeExecutionModeField != null
                && (executionModeBackingField != null || getExecutionModeDelegate != null)
                && runSingleFrameDelegate != null
                && resetThreadSafetyDelegate != null;
        }
        catch (Exception ex)
        {
            Logger.Log($"WasmThreadRunner reflection initialization failed; falling back to standard loop: {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
            reflectionAvailable = false;
        }
    }

    private readonly InputThread inputThread;
    private readonly object inputSyncLock = new();
    private volatile bool dedicatedInputActive;
    private volatile bool stopRequested;
    private Thread? inputWorkerThread;

    public WasmThreadRunner(InputThread mainThread)
        : base(mainThread)
    {
        inputThread = mainThread;
    }

    public void StartDedicatedInputLoop(Action triggerWindowUpdate)
    {
        if (!WasmMainThread.SupportsRealThreads || inputWorkerThread != null)
            return;

        if (!reflectionAvailable)
        {
            Logger.Log("WasmThreadRunner reflection accessors unavailable; keeping single-loop input.", LoggingTarget.Runtime, LogLevel.Important);
            return;
        }

        stopRequested = false;
        dedicatedInputActive = true;

        inputWorkerThread = new Thread(() => runDedicatedInputLoop(triggerWindowUpdate))
        {
            Name = "WasmInputLoop",
            IsBackground = true,
        };
        inputWorkerThread.Start();
    }

    public void StopDedicatedInputLoop()
    {
        stopRequested = true;
        dedicatedInputActive = false;
    }

    public override void RunMainLoop()
    {
        if (!dedicatedInputActive)
        {
            base.RunMainLoop();
            return;
        }

        runSingleFrameDelegate!(inputThread);
        resetThreadSafetyDelegate!();
    }

    public bool RunUpdateAndDrawFromBrowser()
    {
        if (!dedicatedInputActive)
            return false;

        ExecutionMode desired = readDesiredExecutionMode();
        ExecutionMode? active = readActiveExecutionMode();

        if (active != desired)
        {
            lock (inputSyncLock)
            {
                ensureCorrectExecutionModeDelegate!(this);
            }

            active = readActiveExecutionMode();
        }

        if (active == ExecutionMode.SingleThread || active == ExecutionMode.MultiThreaded)
        {
            foreach (var t in Threads)
            {
                if (!ReferenceEquals(t, inputThread) && t.Thread == null)
                    runSingleFrameDelegate!(t);
            }

            resetThreadSafetyDelegate!();
        }

        return true;
    }

    private void runDedicatedInputLoop(Action triggerWindowUpdate)
    {
        while (!stopRequested)
        {
            try
            {
                if (Math.Abs(inputThread.ActiveHz - target_input_hz) > 0.1)
                    inputThread.ActiveHz = target_input_hz;

                lock (inputSyncLock)
                {
                    triggerWindowUpdate();
                }

                // Ensure Mono browser-wasm AOT+threads cooperative STW GC safepoints are never starved.
                if (inputThread.Clock.TimeSlept <= 0)
                    Thread.Sleep(0);
            }
            catch (Exception ex)
            {
                if (stopRequested)
                    break;

                Console.Error.WriteLine($"[OsuWasm.InputLoop] Unhandled exception in dedicated input loop: {ex}");
                Thread.Sleep(10);
            }
        }
    }

    private ExecutionMode readDesiredExecutionMode()
    {
        if (executionModeBackingField != null)
            return (ExecutionMode)executionModeBackingField.GetValue(this)!;

        return getExecutionModeDelegate!(this);
    }

    private ExecutionMode? readActiveExecutionMode()
        => (ExecutionMode?)activeExecutionModeField!.GetValue(this);
}
