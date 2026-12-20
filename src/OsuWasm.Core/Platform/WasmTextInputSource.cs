using System.Collections.Concurrent;
using osu.Framework.Input;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Browser TextInputSource receiving character and paste text from JS events
/// and flushing them onto the framework update thread.
/// </summary>
public sealed class WasmTextInputSource : TextInputSource
{
    private readonly ConcurrentQueue<string> pendingText = new();
    private volatile bool isActive;

    public bool IsActive => isActive;

    protected override void ActivateTextInput(TextInputProperties properties)
    {
        isActive = true;
    }

    protected override void DeactivateTextInput()
    {
        isActive = false;
        while (pendingText.TryDequeue(out _))
        {
        }
    }

    public void EnqueueTextInput(string? text)
    {
        if (!isActive || string.IsNullOrEmpty(text))
            return;

        pendingText.Enqueue(text);
    }

    public void FlushPending()
    {
        while (pendingText.TryDequeue(out string? text))
        {
            if (isActive)
                TriggerTextInput(text);
        }
    }
}
