#include <stddef.h>

/*
 * Workaround for dotnet/runtime#138322 on multithreaded browser-wasm + AOT:
 * interp_set_resume_state (interp.c:8299) asserts jit_tls->interp_context != NULL,
 * which aborts the runtime when a thread spawned after another thread has exited
 * catches its first exception before ever entering the Mono interpreter.
 *
 * We wrap mini_install_interp_callbacks to intercept the set_resume_state slot
 * (index 8 / byte offset 32 in MiniInterpreterCallbacks on wasm32, verified
 * against Microsoft.NETCore.App.Runtime.Mono.browser-wasm 10.0.11) and call
 * mono_jiterp_get_context() to lazily initialize the thread's InterpContext
 * before forwarding to the original interp_set_resume_state.
 */

typedef void (*mono_interp_set_resume_state_fn)(void *jit_tls, void *ex, void *eh_clause, void *frame, void *ip);

extern void *mono_jiterp_get_context(void);
extern void __real_mini_install_interp_callbacks(void *cbs);

static mono_interp_set_resume_state_fn orig_set_resume_state = NULL;

static void wrapped_interp_set_resume_state(void *jit_tls, void *ex, void *eh_clause, void *frame, void *ip)
{
    if (jit_tls != NULL)
        (void)mono_jiterp_get_context();

    orig_set_resume_state(jit_tls, ex, eh_clause, frame, ip);
}

void __wrap_mini_install_interp_callbacks(void *cbs)
{
    if (cbs != NULL)
    {
        void **slots = (void **)cbs;
        if (slots[8] != NULL && slots[8] != (void *)wrapped_interp_set_resume_state)
        {
            orig_set_resume_state = (mono_interp_set_resume_state_fn)slots[8];
            slots[8] = (void *)wrapped_interp_set_resume_state;
        }
    }

    __real_mini_install_interp_callbacks(cbs);
}
