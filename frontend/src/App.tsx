import { BootLoader } from './components/BootLoader.tsx';
import { CrashScreen } from './components/CrashScreen.tsx';
import { DropOverlay } from './components/DropOverlay.tsx';
import { connectGameLoader } from './runtime/boot.ts';
import {
  bootLoader,
  bootLoaderController,
  bootLoaderState,
  setBootLoaderActions,
} from './state/bootLoader.ts';
import { crashScreenController } from './state/crashScreen.ts';
import { dropOverlayController } from './state/dropOverlay.ts';

export function App() {
  const handleCanvasRef = (el: HTMLCanvasElement) => {
    queueMicrotask(() => {
      connectGameLoader({
        canvas: el,
        loader: bootLoaderController,
        crashScreen: crashScreenController,
        dropOverlay: dropOverlayController,
        setLoaderActions: setBootLoaderActions,
      });
    });
  };

  return (
    <div class="relative h-screen w-screen">
      <canvas id="gameCanvas" class="block h-full w-full cursor-none" ref={handleCanvasRef} />
      <BootLoader
        state={bootLoaderState}
        onReload={bootLoader.triggerReload}
        onDownloadLogs={bootLoader.triggerDownloadLogs}
      />
      <DropOverlay />
      <CrashScreen />
    </div>
  );
}

export default App;
