import downloadSvg from '@tabler/icons/outline/download.svg?raw';
import loader2Svg from '@tabler/icons/outline/loader-2.svg?raw';
import moodSadDizzySvg from '@tabler/icons/outline/mood-sad-dizzy.svg?raw';
import refreshSvg from '@tabler/icons/outline/refresh.svg?raw';

export interface TablerIconProps {
  class?: string;
}

interface RawTablerIconProps extends TablerIconProps {
  svg: string;
}

export function TablerIcon(props: RawTablerIconProps) {
  return (
    <span
      class={
        props.class
          ? `inline-flex shrink-0 items-center justify-center [&>svg]:block [&>svg]:size-full ${props.class}`
          : 'inline-flex shrink-0 items-center justify-center [&>svg]:block [&>svg]:size-full'
      }
      innerHTML={props.svg}
      aria-hidden="true"
    />
  );
}

export function IconLoader2(props: TablerIconProps) {
  return <TablerIcon svg={loader2Svg} class={props.class} />;
}

export function IconMoodSadDizzy(props: TablerIconProps) {
  return <TablerIcon svg={moodSadDizzySvg} class={props.class} />;
}

export function IconRefresh(props: TablerIconProps) {
  return <TablerIcon svg={refreshSvg} class={props.class} />;
}

export function IconDownload(props: TablerIconProps) {
  return <TablerIcon svg={downloadSvg} class={props.class} />;
}
