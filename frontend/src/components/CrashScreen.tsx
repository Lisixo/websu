import { Show } from 'solid-js';
import { messages } from '../i18n/index.ts';
import {
  crashScreenState,
  triggerCrashDownloadLogs,
  triggerCrashRestart,
} from '../state/crashScreen.ts';
import {
  IconDownload,
  IconMoodSadDizzy,
  IconRefresh,
} from './TablerIcon.tsx';

export function CrashScreen() {
  const m = () => messages().crash;

  return (
    <Show when={crashScreenState.visible && crashScreenState.report}>
      {(report) => (
        <div
          id="crashOverlay"
          class="fixed inset-0 z-120 flex cursor-auto flex-col justify-between gap-8 overflow-hidden bg-[#c81e1e] p-[clamp(32px,6vw,88px)] text-left text-white"
          role="alertdialog"
          aria-modal="true"
          aria-labelledby="crashTitle"
        >
          <div class="flex max-w-[820px] shrink-0 flex-col items-start gap-4">
            <IconMoodSadDizzy class="size-14 shrink-0 text-white" />

            <h1
              id="crashTitle"
              class="m-0 text-[clamp(2rem,4.4vw,3.25rem)] leading-[1.1] font-bold tracking-[-0.02em] text-white"
            >
              {m().title}
            </h1>
            <p class="m-0 text-[clamp(1rem,1.8vw,1.25rem)] leading-[1.45] font-normal text-white/92">
              {m().subtitle}
            </p>
          </div>

          <div class="flex min-h-0 w-full max-w-[960px] flex-col items-start gap-[14px]">
            <div class="flex shrink-0 flex-wrap items-center gap-[10px]">
              <span class="text-[13px] font-bold tracking-[0.06em] text-white/95 uppercase">
                {m().reasonLabel}
              </span>
              <span class="rounded-full border border-white/35 bg-black/24 px-[10px] py-[3px] text-xs font-semibold text-white">
                {report().source}
              </span>
            </div>

            <pre class="m-0 min-h-0 max-h-[36vh] w-full overflow-y-auto whitespace-pre-wrap break-words rounded-[10px] border border-white/25 bg-black/24 px-[18px] py-4 font-mono text-xs leading-[1.5] text-white">
              {report().details}
            </pre>

            <div class="mt-1 flex shrink-0 flex-wrap items-center gap-3">
              <button
                type="button"
                class="pointer-events-auto inline-flex cursor-pointer items-center gap-2 rounded-full border-[1.5px] border-white bg-white px-5 py-[10px] text-[13.5px] font-bold text-[#b91c1c] transition-[filter,transform,opacity] duration-[120ms] [transition-timing-function:ease] hover:not-disabled:brightness-95 active:not-disabled:translate-y-px disabled:cursor-not-allowed disabled:opacity-70"
                disabled={crashScreenState.restarting}
                onClick={triggerCrashRestart}
              >
                <IconRefresh class="size-4" />
                <span>{crashScreenState.restarting ? m().restarting : m().restart}</span>
              </button>
              <button
                type="button"
                class="pointer-events-auto inline-flex cursor-pointer items-center gap-2 rounded-full border-[1.5px] border-white bg-transparent px-5 py-[10px] text-[13.5px] font-bold text-white transition-[filter,transform,opacity] duration-[120ms] [transition-timing-function:ease] hover:not-disabled:brightness-95 active:not-disabled:translate-y-px disabled:cursor-not-allowed disabled:opacity-70"
                onClick={triggerCrashDownloadLogs}
              >
                <IconDownload class="size-4" />
                <span>{crashScreenState.logsDownloaded ? m().logsDownloaded : m().downloadLogs}</span>
              </button>
            </div>
          </div>
        </div>
      )}
    </Show>
  );
}
