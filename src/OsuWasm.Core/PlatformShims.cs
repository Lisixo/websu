using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using osu.Framework.Threading;
using OsuWasm.Core.Platform;

namespace OsuWasm.Core;

/// <summary>
/// Static replacement methods injected by OsuWasm.Patcher for browser-wasm compatibility.
/// </summary>
public static class PlatformShims
{
    public static bool IsAndroidOrBrowser()
    {
        return OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser();
    }

    public static bool IsUnixSleepAvailable() => false;

    private static readonly Action<GameThread>? prepareForWorkDelegate = typeof(GameThread)
        .GetMethod("PrepareForWork", BindingFlags.Instance | BindingFlags.NonPublic)
        ?.CreateDelegate<Action<GameThread>>();

    private static readonly Action<GameThread, bool>? initializeGameThreadDelegate = typeof(GameThread)
        .GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(bool)], null)
        ?.CreateDelegate<Action<GameThread, bool>>();

    public static void PrepareGameThreadForWork(GameThread thread)
    {
        if (OperatingSystem.IsBrowser() && thread is DrawThread && initializeGameThreadDelegate != null)
        {
            // Keep DrawThread on the browser main thread driven by requestAnimationFrame
            // instead of spawning an unpaced Web Worker.
            initializeGameThreadDelegate(thread, false);
            return;
        }

        prepareForWorkDelegate?.Invoke(thread);
    }

    public static void StartThreadSafe(Thread thread)
    {
        if (OperatingSystem.IsBrowser() && !WasmMainThread.SupportsRealThreads)
        {
            // Browser main thread cannot spawn OS threads without SharedArrayBuffer/wasm-threads.
            return;
        }

        thread.Start();
    }

    public static void SleepSafe(int millisecondsTimeout)
    {
        if (OperatingSystem.IsBrowser() && (!WasmMainThread.SupportsRealThreads || WasmMainThread.IsMainThread))
            return;

        Thread.Sleep(millisecondsTimeout);
    }

    public static void SleepSafe(TimeSpan timeout)
    {
        if (OperatingSystem.IsBrowser() && (!WasmMainThread.SupportsRealThreads || WasmMainThread.IsMainThread))
            return;

        Thread.Sleep(timeout);
    }

    public static long GetElapsedMillisecondsWithSafepoint(Stopwatch stopwatch)
    {
        long elapsed = stopwatch.ElapsedMilliseconds;

        if (OperatingSystem.IsBrowser() && WasmMainThread.SupportsRealThreads && !WasmMainThread.IsMainThread)
        {
            // On Mono browser-wasm AOT+threads, tight spin-wait loops without allocations or
            // GC-safe transitions never hit a cooperative STW GC safepoint (causing 5s STW timeout).
            // Thread.Sleep transitions into a Mono GC-safe region so SGen STW can suspend DrawThread
            // immediately, and avoids 100% CPU burn while waiting for UpdateThread to produce a frame.
            Thread.Sleep(elapsed >= 1 ? 1 : 0);
        }

        return elapsed;
    }

    public static void AddBlockingTaskSafe(object collection, Task task)
    {
        if (OperatingSystem.IsBrowser() && !WasmMainThread.SupportsRealThreads)
        {
            // Trigger ThreadedTaskScheduler.QueueTask's catch-and-run-inline fallback.
            throw new InvalidOperationException("Browser-wasm executes ThreadedTaskScheduler tasks inline.");
        }

        ((BlockingCollection<Task>)collection).Add(task);
    }

    public static Task StartNewInlineOnBrowser(TaskFactory factory, Action action, TaskCreationOptions creationOptions)
    {
        if (OperatingSystem.IsBrowser() && !WasmMainThread.SupportsRealThreads)
        {
            try
            {
                action();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        return factory.StartNew(action, creationOptions);
    }

    public static Task RunInlineOnBrowser(Func<Task> function)
    {
        if (OperatingSystem.IsBrowser() && !WasmMainThread.SupportsRealThreads)
        {
            try
            {
                return function();
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        return Task.Run(function);
    }

    public static Task StartNewAsyncBufferInline(
        TaskFactory factory,
        Action action,
        CancellationToken cancellationToken,
        TaskCreationOptions creationOptions,
        TaskScheduler scheduler)
    {
        if (OperatingSystem.IsBrowser() && !WasmMainThread.SupportsRealThreads)
        {
            // AsyncBufferStream uses a tight Thread.Sleep(1) background loop; on single-threaded browser-wasm
            // load the full stream synchronously up front so preview/quick tracks never deadlock.
            object? target = action.Target;
            if (target != null)
            {
                var field = target.GetType().GetField("blocksToReadAhead", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field != null && field.GetValue(target) is int ahead && ahead > -1)
                    field.SetValue(target, -1);
            }

            try
            {
                action();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        return factory.StartNew(action, cancellationToken, creationOptions, scheduler);
    }

    public static void SetAutomaticDecompressionSafe(SocketsHttpHandler handler, DecompressionMethods value)
    {
        if (OperatingSystem.IsBrowser())
            return;

        handler.AutomaticDecompression = value;
    }

    public static void SetDefaultProxyCredentialsSafe(SocketsHttpHandler handler, ICredentials? value)
    {
        if (OperatingSystem.IsBrowser())
            return;

        handler.DefaultProxyCredentials = value;
    }

    public static void SetConnectCallbackSafe(
        SocketsHttpHandler handler,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? value)
    {
        if (OperatingSystem.IsBrowser())
            return;

        handler.ConnectCallback = value;
    }

    public static HttpClient CreateHttpClientSafe(HttpMessageHandler handler)
    {
        if (OperatingSystem.IsBrowser())
            return new HttpClient(new WasmProxyHttpHandler());

        return new HttpClient(handler);
    }

    public static bool IsOSSupportsIPv6Safe()
    {
        if (OperatingSystem.IsBrowser())
            return false;

        return Socket.OSSupportsIPv6;
    }

    public static Task SkipTaskOnBrowser(object instance)
    {
        return Task.CompletedTask;
    }

    public static WebException CreateWebExceptionSafe(string? message)
    {
        if (!OperatingSystem.IsBrowser())
            return new WebException(message);

        return CreateUninitializedWebException(message, WebExceptionStatus.UnknownError);
    }

    public static WebException CreateWebExceptionSafe(string? message, WebExceptionStatus status)
    {
        if (!OperatingSystem.IsBrowser())
            return new WebException(message, status);

        return CreateUninitializedWebException(message, status);
    }

    private static WebException CreateUninitializedWebException(string? message, WebExceptionStatus status)
    {
        var ex = (WebException)RuntimeHelpers.GetUninitializedObject(typeof(WebException));
        try
        {
            typeof(Exception)
                .GetField("_message", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(ex, message);
            typeof(WebException)
                .GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(ex, status);
        }
        catch
        {
        }
        return ex;
    }

    public static void WaitEventSafe(ManualResetEventSlim evt, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsBrowser() && (!WasmMainThread.SupportsRealThreads || WasmMainThread.IsMainThread))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        evt.Wait(cancellationToken);
    }

    public static bool WaitEventTimeoutSafe(ManualResetEventSlim evt, int millisecondsTimeout)
    {
        if (OperatingSystem.IsBrowser() && (!WasmMainThread.SupportsRealThreads || WasmMainThread.IsMainThread))
            return evt.IsSet;

        return evt.Wait(millisecondsTimeout);
    }

    public static void NoOpVoid()
    {
    }

    public static int ReturnZeroOnBrowser(int arg) => 0;

    public static bool ReturnFalseOnBrowser(object instance, int arg) => false;
}
