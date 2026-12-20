import { Show } from 'solid-js';
import { messages } from '../i18n/index.ts';
import type { BootLoaderState } from '../state/bootLoader.ts';
import { LoadingSpinner } from './LoadingSpinner.tsx';
import { IconDownload, IconRefresh } from './TablerIcon.tsx';

export interface BootLoaderProps {
  state: BootLoaderState;
  onReload?: () => void;
  onDownloadLogs?: () => void;
}

export function BootLoader(props: BootLoaderProps) {
  const m = () => messages().loader;
  const hasError = () => Boolean(props.state.errorMessage);
  const titleText = () => (hasError() ? m().startupFailedTitle : m().title);
  const subtitleText = () =>
    hasError()
      ? m().startupFailedSubtitle
      : `[${props.state.step}/${props.state.totalSteps}] ${props.state.phaseLabel}`;

  return (
    <Show when={props.state.visible}>
      <div
        id="bootLoader"
        class={[
          'fixed inset-0 z-80 flex cursor-auto flex-col items-center justify-center bg-black p-6 text-white transition-opacity duration-[260ms] [transition-timing-function:ease]',
          props.state.hiding ? 'pointer-events-none opacity-0' : 'opacity-100',
        ].join(' ')}
        role="status"
        aria-live="polite"
      >
        <div class="flex w-[min(760px,92vw)] flex-col items-center gap-[14px] text-center">
          <h1 class="m-0 text-[clamp(1.75rem,3.2vw,2.5rem)] leading-[1.15] font-medium tracking-[-0.01em] text-white">
            {titleText()}
          </h1>
          <p
            class={
              hasError()
                ? 'm-0 text-[clamp(1.1rem,2.1vw,1.75rem)] leading-[1.3] font-normal text-[#ffb4be]'
                : 'm-0 text-[clamp(1.1rem,2.1vw,1.75rem)] leading-[1.3] font-normal text-white/90'
            }
          >
            {subtitleText()}
          </p>

          <div class="mt-[10px] mb-[6px] flex items-center justify-center">
            <LoadingSpinner error={hasError()} />
          </div>

          <Show when={!hasError()}>
            <p class="m-0 max-w-[620px] text-[clamp(0.95rem,1.6vw,1.35rem)] leading-[1.35] font-normal text-white/72">
              {props.state.detail}
            </p>

            <div class="mt-[6px] flex w-[min(360px,80vw)] items-center gap-[10px]">
              <div class="h-[3px] flex-1 overflow-hidden rounded-full bg-white/14">
                <div
                  class="h-full rounded-full bg-[linear-gradient(90deg,#ff66aa,#ffffff)] transition-[width] duration-[180ms] ease-out"
                  style={{ width: `${props.state.percent.toFixed(1)}%` }}
                />
              </div>
              <span class="min-w-[38px] text-right font-mono text-xs text-white/60">
                {Math.round(props.state.percent)}%
              </span>
            </div>
          </Show>

          <Show when={props.state.errorMessage}>
            {(errorMsg) => (
              <div class="mt-2 flex w-[min(600px,100%)] flex-col gap-3 rounded-xl border border-[#ff5b6e]/45 bg-[#ff4560]/12 p-[14px] text-left">
                <pre class="m-0 max-h-[180px] overflow-y-auto whitespace-pre-wrap break-words font-mono text-[11.5px] leading-[1.45] text-[#ffd3d9]">
                  {errorMsg()}
                </pre>
                <div class="flex flex-wrap items-center gap-2">
                  <button
                    type="button"
                    class="pointer-events-auto inline-flex cursor-pointer items-center gap-[6px] rounded-full border-0 bg-[#ff66aa] px-4 py-[7px] text-[12.5px] font-bold text-black transition-[filter,transform] duration-[120ms] [transition-timing-function:ease] hover:brightness-108 active:translate-y-px"
                    onClick={() => props.onReload?.()}
                  >
                    <IconRefresh class="size-[15px]" />
                    <span>{m().reload}</span>
                  </button>
                  <Show when={props.onDownloadLogs}>
                    <button
                      type="button"
                      class="pointer-events-auto inline-flex cursor-pointer items-center gap-[6px] rounded-full border border-white/22 bg-white/8 px-4 py-[7px] text-[12.5px] font-bold text-white transition-[filter,transform] duration-[120ms] [transition-timing-function:ease] hover:brightness-108 active:translate-y-px"
                      onClick={() => props.onDownloadLogs?.()}
                    >
                      <IconDownload class="size-[15px]" />
                      <span>{props.state.logsDownloaded ? m().logsDownloaded : m().downloadLogs}</span>
                    </button>
                  </Show>
                </div>
              </div>
            )}
          </Show>
        </div>

        <footer class="absolute inset-x-6 bottom-5 flex flex-wrap items-center justify-center gap-2 text-[11.5px] text-white/45">
          <span class="text-[#ff85c0]/85">websu</span>
          <span class="text-white/25" aria-hidden="true">·</span>
          <span>{props.state.rendererBadge}</span>
          <span class="text-white/25" aria-hidden="true">·</span>
          <span class={props.state.multithreaded ? 'text-[#ff85c0]/85' : undefined}>
            {props.state.threadBadge}
          </span>
        </footer>
      </div>
    </Show>
  );
}
