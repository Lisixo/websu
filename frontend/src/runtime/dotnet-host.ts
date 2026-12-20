import { suspendAudio } from '../bridge/audio.ts';
import { attachDotnetRuntime } from '../bridge/features.ts';
import { initPersistence, persistGetHydratedCount } from '../bridge/filesystem.ts';
import { registerWasmModules } from '../bridge/register.ts';
import { attachCanvas, getRendererName as getWebGLRendererName } from '../bridge/render/webgl.ts';
import {
  getRendererName as getWebGPURendererName,
  initWebGPU,
  isWebGPUSupported,
} from '../bridge/render/webgpu.ts';
import type { DotnetRuntime, RendererBackend } from '../bridge/types.ts';
import { formatMessage, messages } from '../i18n/index.ts';
import type { BootLoaderActions, BootLoaderController } from '../state/bootLoader.ts';
import type { CrashScreenController } from '../state/crashScreen.ts';
import type { DropOverlayController } from '../state/dropOverlay.ts';
import { createCrashMonitor } from './crash-monitor.ts';
import { attachImportDropOverlay } from './drop-import.ts';
import { attachInputController, getCanvasMetrics } from './input-controller.ts';
import {
  downloadCollectedLogs,
  getRecentLogs,
  setLogRuntimeMetadata,
} from './log-collector.ts';

interface DotnetBuilderLike {
  withDiagnosticTracing(enabled: boolean): DotnetBuilderLike;
  withConfig?(cfg: Record<string, unknown>): DotnetBuilderLike;
  withModuleConfig?(cfg: Record<string, unknown>): DotnetBuilderLike;
  onDownloadResourceProgress?: (loaded: number, total: number) => void;
  create(): Promise<DotnetRuntime>;
}

export interface BootOsuWasmOptions {
  canvas: HTMLCanvasElement;
  loader: BootLoaderController;
  crashScreen: CrashScreenController;
  dropOverlay: DropOverlayController;
  setLoaderActions: (actions: BootLoaderActions) => void;
}

function parseRendererPreference(raw: string | null): 'auto' | RendererBackend {
  const normalized = (raw || 'auto').toLowerCase();
  if (normalized === 'webgpu' || normalized === 'webgl2') {
    return normalized;
  }
  return 'auto';
}

export async function bootOsuWasmApp(options: BootOsuWasmOptions): Promise<void> {
  const { canvas, loader, crashScreen, dropOverlay, setLoaderActions } = options;

  setLoaderActions({
    onReload: () => window.location.reload(),
    onDownloadLogs: () => downloadCollectedLogs('game-startup-error'),
  });

  const params = new URLSearchParams(window.location.search);
  const rendererPref = parseRendererPreference(params.get('renderer'));

  let rafId: number | null = null;
  let activeRuntime: DotnetRuntime | null = null;
  let workersTerminated = false;

  const crashMonitor = createCrashMonitor({
    onCrash: (report) => {
      if (rafId !== null) {
        cancelAnimationFrame(rafId);
        rafId = null;
      }
      suspendAudio();
      dropOverlay.hide();
      try {
        if (document.pointerLockElement && typeof document.exitPointerLock === 'function') {
          document.exitPointerLock();
        }
      } catch {
        // Ignore pointer lock exit errors during crash cleanup.
      }
      crashScreen.show(report);

      // Delay briefly so any in-flight postMessage diagnostics reach log-collector before killing workers.
      window.setTimeout(() => {
        if (workersTerminated) return;
        workersTerminated = true;
        try {
          activeRuntime?.Module?.PThread?.terminateAllThreads?.();
        } catch {
          // Ignore worker termination errors during crash cleanup.
        }
      }, 350);
    },
    onCrashDetailUpdate: (report) => {
      crashScreen.updateDetails(report);
    },
  });

  const initialRendererLabel =
    rendererPref === 'auto'
      ? messages().loader.rendererAuto
      : rendererPref === 'webgpu'
        ? 'WebGPU'
        : 'WebGL2';
  loader.setGpuBadge(initialRendererLabel);
  setLogRuntimeMetadata({ renderer: initialRendererLabel, status: 'BOOTING' });

  const setBootPhase = (step: number, text: string, detail?: string) => {
    loader.setPhase(step, 5, text, detail);
    console.log(`[OsuWasm.Host] [${step}/5] ${text}`);
  };

  try {
    setBootPhase(1, messages().loader.phaseDownload);

    const frameworkUrl = '/_framework/dotnet.js';
    const dotnetMod = (await import(/* @vite-ignore */ frameworkUrl)) as {
      dotnet: DotnetBuilderLike;
    };
    let builder: DotnetBuilderLike = dotnetMod.dotnet.withDiagnosticTracing(false);

    if (typeof builder.withConfig === 'function') {
      builder = builder.withConfig({
        // .NET 10 browser-wasm reads onDownloadResourceProgress via builder/config when supported.
      });
    }
    if (typeof builder.withModuleConfig === 'function') {
      builder = builder.withModuleConfig({
        ...crashMonitor.getModuleConfigHooks(),
      });
    }
    if (
      'onDownloadResourceProgress' in builder ||
      typeof builder.onDownloadResourceProgress === 'undefined'
    ) {
      try {
        (
          builder as unknown as {
            onDownloadResourceProgress?: (loaded: number, total: number) => void;
          }
        ).onDownloadResourceProgress = (loaded: number, total: number) => {
          loader.setDownloadProgress(loaded, total);
        };
      } catch {
        // Ignore if builder is frozen.
      }
    }

    const runtime = await builder.create();
    activeRuntime = runtime;
    crashMonitor.markRuntimeStarted();
    attachDotnetRuntime(runtime);

    const { runMain, getAssemblyExports, getConfig, runtimeBuildInfo } = runtime;
    const wasmThreadsEnabled = Boolean(
      runtimeBuildInfo?.wasmEnableThreads && globalThis.crossOriginIsolated,
    );
    loader.setThreadBadge(wasmThreadsEnabled);
    setLogRuntimeMetadata({ multithreaded: wasmThreadsEnabled });
    console.log(
      `[OsuWasm.Host] crossOriginIsolated=${Boolean(globalThis.crossOriginIsolated)}, wasmEnableThreads=${Boolean(runtimeBuildInfo?.wasmEnableThreads)}, multithreaded=${wasmThreadsEnabled}`,
    );

    registerWasmModules(runtime);

    setBootPhase(2, messages().loader.phaseStorage);
    const storageBackend = await initPersistence('/wasm-storage', runtime.Module?.FS ?? null);
    console.log(
      `[OsuWasm.Host] Persistence backend ready: ${storageBackend} (hydrated ${persistGetHydratedCount()} files)`,
    );

    setBootPhase(3, messages().loader.phaseRuntime);
    const config = getConfig();
    await runMain(config.mainAssemblyName, []);

    setBootPhase(4, messages().loader.phaseBridge);
    const exports = await getAssemblyExports(config.mainAssemblyName);
    const host = exports.OsuWasm.Host.HostBridge;

    const { physW, physH, dpr } = getCanvasMetrics(canvas);
    setBootPhase(
      5,
      formatMessage(messages().loader.phaseStartGame, {
        width: physW,
        height: physH,
      }),
    );
    await new Promise<void>((resolve) =>
      requestAnimationFrame(() => setTimeout(resolve, 0)),
    );

    const webGpuSupported = isWebGPUSupported();
    const desiredRenderer = await host.ResolveStartupRendererAsync(
      rendererPref === 'auto' ? null : rendererPref,
      webGpuSupported,
    );
    const desiredLabel = desiredRenderer === 'webgpu' ? 'WebGPU' : 'WebGL2';
    loader.setGpuBadge(desiredLabel);
    setLogRuntimeMetadata({ renderer: desiredLabel });

    let activeRenderer: RendererBackend = 'webgl2';
    if (desiredRenderer === 'webgpu' && webGpuSupported) {
      const ok = await initWebGPU(canvas, physW, physH);
      if (ok) {
        activeRenderer = 'webgpu';
      } else {
        console.warn(
          '[OsuWasm.Host] WebGPU unavailable or initialization failed, falling back to WebGL2.',
        );
      }
    }
    if (activeRenderer === 'webgl2') {
      attachCanvas(canvas);
    }

    const startRes = await host.StartGameAsync(
      physW,
      physH,
      dpr,
      wasmThreadsEnabled,
      activeRenderer,
    );
    let textInputActive = false;

    if (startRes === 'ok') {
      console.log(
        `[OsuWasm.Host] Game started cleanly (${activeRenderer.toUpperCase()}, HiDPI=${dpr}x, ${physW}x${physH}, threads=${wasmThreadsEnabled}).`,
      );
      setLogRuntimeMetadata({ status: 'RUNNING' });
      loader.hide();
      attachImportDropOverlay(host, dropOverlay, {
        isDisabled: () => crashMonitor.hasCrashed(),
      });
    } else {
      setLogRuntimeMetadata({ status: 'STARTUP_FAILED' });
      loader.showError(startRes);
      console.error('[OsuWasm.Host] StartGame failed:', startRes);
    }

    const adapterName =
      activeRenderer === 'webgpu' ? getWebGPURendererName() : getWebGLRendererName();
    const backendTag = activeRenderer === 'webgpu' ? 'WebGPU' : 'WebGL2';
    const gpuLabel = `${backendTag}: ${adapterName}`;
    loader.setGpuBadge(gpuLabel);
    setLogRuntimeMetadata({ renderer: gpuLabel });

    attachInputController(canvas, host, () => textInputActive, {
      isDisabled: () => crashMonitor.hasCrashed(),
      onBridgeError: (err) => {
        crashMonitor.handleBridgeError('HostBridge', err, false);
      },
    });

    const TICK_HANG_TIMEOUT_MS = 60_000;
    let tickInFlight = false;
    let tickInFlightSinceMs: number | null = null;

    const onVisibilityChange = () => {
      if (crashMonitor.hasCrashed()) {
        document.removeEventListener('visibilitychange', onVisibilityChange);
        return;
      }
      if (document.visibilityState !== 'visible') {
        tickInFlightSinceMs = null;
      } else if (tickInFlight) {
        tickInFlightSinceMs = performance.now();
      }
    };
    document.addEventListener('visibilitychange', onVisibilityChange);

    const tick = () => {
      if (crashMonitor.hasCrashed()) {
        rafId = null;
        document.removeEventListener('visibilitychange', onVisibilityChange);
        return;
      }

      if (tickInFlight) {
        if (document.visibilityState !== 'visible') {
          tickInFlightSinceMs = null;
        } else if (tickInFlightSinceMs === null) {
          tickInFlightSinceMs = performance.now();
        } else {
          const stalledMs = performance.now() - tickInFlightSinceMs;
          if (stalledMs >= TICK_HANG_TIMEOUT_MS) {
            const recentDiag = getRecentLogs(15_000, ['error', 'warn', 'log', 'info'])
              .slice(-10)
              .map((entry) => `[${entry.level.toUpperCase()}] ${entry.message}`)
              .join('\n');
            const summaryLine = formatMessage(messages().crash.hangSummary, {
              seconds: (stalledMs / 1000).toFixed(1),
            });
            const details = recentDiag
              ? `${summaryLine}\n\n${messages().crash.recentLogsHeader}\n${recentDiag}`
              : summaryLine;
            crashMonitor.reportCrash(messages().crash.hangSource, details);
            rafId = null;
            document.removeEventListener('visibilitychange', onVisibilityChange);
            return;
          }
        }
      }

      rafId = requestAnimationFrame(tick);

      if (!tickInFlight) {
        tickInFlight = true;
        tickInFlightSinceMs =
          document.visibilityState === 'visible' ? performance.now() : null;
        host
          .TickFrameAsync()
          .then((activeText) => {
            textInputActive = Boolean(activeText);
          })
          .catch((e) => {
            console.error('[OsuWasm.Host] TickFrameAsync failed:', e);
            crashMonitor.handleBridgeError('TickFrameAsync', e, true);
          })
          .finally(() => {
            tickInFlight = false;
            tickInFlightSinceMs = null;
          });
      }
    };

    rafId = requestAnimationFrame(tick);
  } catch (err) {
    setLogRuntimeMetadata({ status: 'STARTUP_FAILED' });
    if (!crashMonitor.hasCrashed() && !crashMonitor.handleBridgeError('Startup', err, false)) {
      loader.showError(err instanceof Error ? err.stack || err.message : String(err));
    }
    throw err;
  }
}
