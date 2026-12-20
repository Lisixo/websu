import { Show } from 'solid-js';
import { messages } from '../i18n/index.ts';
import { dropOverlayState } from '../state/dropOverlay.ts';

export function DropOverlay() {
  const m = () => messages().dropOverlay;

  return (
    <Show when={dropOverlayState.visible}>
      <div
        id="dropOverlay"
        class="pointer-events-none fixed inset-0 z-50 flex items-center justify-center bg-[#0a0d14]/78 backdrop-blur-[6px]"
      >
        <div class="rounded-2xl border-2 border-dashed border-[#ff4fa3] bg-[#161c2c]/94 px-10 py-7 text-center text-base text-[#f4f7ff] shadow-[0_12px_40px_rgba(0,0,0,0.55)]">
          {m().prefix} <strong>{m().extensions}</strong> {m().suffix}
        </div>
      </div>
    </Show>
  );
}
