import type { BootLoaderActions, BootLoaderController } from '../state/bootLoader.ts';
import type { CrashScreenController } from '../state/crashScreen.ts';
import type { DropOverlayController } from '../state/dropOverlay.ts';
import { bootOsuWasmApp } from './dotnet-host.ts';

export interface GameBootContext {
  canvas: HTMLCanvasElement;
  loader: BootLoaderController;
  crashScreen: CrashScreenController;
  dropOverlay: DropOverlayController;
  setLoaderActions: (actions: BootLoaderActions) => void;
}

let bootStarted = false;

export function connectGameLoader(context: GameBootContext): void {
  if (bootStarted) return;
  bootStarted = true;

  bootOsuWasmApp(context).catch((err) => {
    console.error('[OsuWasm.Host] Fatal boot error:', err);
  });
}
