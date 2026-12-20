#include <stdio.h>

/*
 * Workaround for deadlock during fatal crash reporting on multithreaded browser-wasm:
 * mono_wasm_trace_logger synchronously invokes mono_wasm_print_thread_dump() ->
 * mono_print_thread_dump() BEFORE scheduling _emscripten_force_exit(1) or calling abort().
 * Walking managed stacks via mini-exceptions.c -> class-init.c acquires mono_loader_lock,
 * which deadlocks permanently when another STW-suspended thread already holds that lock
 * (e.g. during an SGen STW suspension timeout).
 *
 * Skipping the native stack walk and logging to stderr unblocks Mono's abort/exit path so
 * Module.printErr, Module.onAbort/onExit, and PThread.terminateAllThreads() execute normally.
 */
void __wrap_mono_print_thread_dump(void *sigctx)
{
    (void)sigctx;
    fprintf(stderr, "[MONO] Skipping native mono_print_thread_dump on browser-wasm to prevent loader-lock deadlock during crash.\n");
    fflush(stderr);
}
