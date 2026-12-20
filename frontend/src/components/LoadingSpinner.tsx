import { IconLoader2 } from './TablerIcon.tsx';

export interface LoadingSpinnerProps {
  error?: boolean;
}

export function LoadingSpinner(props: LoadingSpinnerProps) {
  return (
    <div
      class="inline-flex size-[60px] shrink-0 items-center justify-center"
      aria-hidden="true"
    >
      <div
        class={
          props.error
            ? 'relative flex size-[60px] items-center justify-center overflow-hidden rounded-[15px] border border-[#ff5b6e]/50 bg-black/70 shadow-[0_8px_28px_rgba(0,0,0,0.55)]'
            : 'relative flex size-[60px] items-center justify-center overflow-hidden rounded-[15px] border border-white/12 bg-black/70 shadow-[0_8px_28px_rgba(0,0,0,0.55)] animate-osu-beat'
        }
      >
        <div
          class={
            props.error
              ? 'pointer-events-none absolute inset-0 opacity-16'
              : 'pointer-events-none absolute inset-0 opacity-16 animate-osu-beat-counter'
          }
        >
          <span class="absolute left-[10px] h-0 w-0 scale-[0.85] border-x-[7px] border-x-transparent border-b-[12px] border-b-white animate-osu-triangle-rise [animation-delay:0s]" />
          <span class="absolute left-[28px] h-0 w-0 scale-[1.1] border-x-[7px] border-x-transparent border-b-[12px] border-b-white animate-osu-triangle-rise [animation-delay:-0.9s]" />
          <span class="absolute left-[42px] h-0 w-0 scale-[0.75] border-x-[7px] border-x-transparent border-b-[12px] border-b-white animate-osu-triangle-rise [animation-delay:-1.7s]" />
          <span class="absolute left-[18px] h-0 w-0 scale-[0.95] border-x-[7px] border-x-transparent border-b-[12px] border-b-white animate-osu-triangle-rise [animation-delay:-2.1s]" />
        </div>
        <IconLoader2
          class={
            props.error
              ? 'relative z-[1] size-9 text-[#ff5b6e]'
              : 'relative z-[1] size-9 text-white animate-osu-spin'
          }
        />
      </div>
    </div>
  );
}
