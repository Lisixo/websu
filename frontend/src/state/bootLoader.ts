import { createStore } from 'solid-js';
import { formatMessage, messages } from '../i18n/index.ts';

export interface BootLoaderController {
  setThreadBadge(multithreaded: boolean): void;
  setGpuBadge(label: string): void;
  setPhase(step: number, totalSteps: number, label: string, detail?: string): void;
  setDownloadProgress(loaded: number, total: number): void;
  hide(): void;
  showError(message: string): void;
}

export interface BootLoaderState {
  visible: boolean;
  hiding: boolean;
  step: number;
  totalSteps: number;
  phaseLabel: string;
  detail: string;
  percent: number;
  rendererBadge: string;
  threadBadge: string;
  multithreaded: boolean;
  errorMessage: string | null;
  logsDownloaded: boolean;
}

export interface BootLoaderActions {
  onReload?: () => void;
  onDownloadLogs?: () => void;
}

export interface BootLoaderStore {
  state: BootLoaderState;
  controller: BootLoaderController;
  setActions: (next: BootLoaderActions) => void;
  triggerReload: () => void;
  triggerDownloadLogs: () => void;
  reset: () => void;
}

function createInitialState(): BootLoaderState {
  const m = messages().loader;
  return {
    visible: true,
    hiding: false,
    step: 1,
    totalSteps: 5,
    phaseLabel: m.phaseInit,
    detail: m.defaultDetail,
    percent: 0,
    rendererBadge: m.rendererPending,
    threadBadge: m.threadsPending,
    multithreaded: false,
    errorMessage: null,
    logsDownloaded: false,
  };
}

export function createBootLoaderStore(): BootLoaderStore {
  const [state, setState] = createStore<BootLoaderState>(createInitialState());

  let currentPercent = 0;
  let lastResourcePercent = 0;
  let hideTimer: number | null = null;
  let logsTimer: number | null = null;
  let actions: BootLoaderActions = {};

  const clearTimers = () => {
    if (hideTimer !== null) {
      window.clearTimeout(hideTimer);
      hideTimer = null;
    }
    if (logsTimer !== null) {
      window.clearTimeout(logsTimer);
      logsTimer = null;
    }
  };

  const applyProgress = (pct: number) => {
    const clamped = Math.max(0, Math.min(100, pct));
    if (clamped < currentPercent) return;
    currentPercent = clamped;
    setState((draft) => {
      draft.percent = clamped;
    });
  };

  const controller: BootLoaderController = {
    setThreadBadge(multithreaded: boolean) {
      const m = messages().loader;
      setState((draft) => {
        draft.multithreaded = multithreaded;
        draft.threadBadge = multithreaded ? m.threadsMt : m.threadsSt;
      });
    },

    setGpuBadge(label: string) {
      setState((draft) => {
        draft.rendererBadge = label;
      });
    },

    setPhase(step: number, totalSteps: number, label: string, detail?: string) {
      const safeTotal = Math.max(1, totalSteps);
      const defaultDetail = messages().loader.defaultDetail;
      setState((draft) => {
        draft.step = step;
        draft.totalSteps = safeTotal;
        draft.phaseLabel = label;
        draft.detail = detail ?? defaultDetail;
      });

      // Step 1 uses real resource download progress up to 55%; later steps advance smoothly to 100%.
      const stageTarget =
        step <= 1
          ? Math.max(8, lastResourcePercent * 0.55)
          : 55 + ((step - 1) / Math.max(1, safeTotal - 1)) * 45;
      applyProgress(stageTarget);
    },

    setDownloadProgress(loaded: number, total: number) {
      if (total <= 0) return;
      const ratio = Math.max(0, Math.min(1, loaded / total));
      lastResourcePercent = ratio * 100;
      applyProgress(Math.max(8, ratio * 55));

      const mbLoaded = (loaded / (1024 * 1024)).toFixed(1);
      const mbTotal = (total / (1024 * 1024)).toFixed(1);
      const detail = formatMessage(messages().loader.downloadingPackages, {
        loaded: mbLoaded,
        total: mbTotal,
      });
      setState((draft) => {
        draft.detail = detail;
      });
    },

    hide() {
      applyProgress(100);
      if (hideTimer !== null) {
        window.clearTimeout(hideTimer);
      }
      setState((draft) => {
        draft.hiding = true;
      });
      hideTimer = window.setTimeout(() => {
        hideTimer = null;
        setState((draft) => {
          draft.visible = false;
        });
      }, 280);
    },

    showError(message: string) {
      if (hideTimer !== null) {
        window.clearTimeout(hideTimer);
        hideTimer = null;
      }
      setState((draft) => {
        draft.visible = true;
        draft.hiding = false;
        draft.phaseLabel = messages().loader.startupFailedTitle;
        draft.errorMessage = message;
      });
    },
  };

  const setActions = (next: BootLoaderActions) => {
    actions = { ...next };
  };

  const triggerReload = () => {
    if (actions.onReload) {
      actions.onReload();
      return;
    }
    window.location.reload();
  };

  const triggerDownloadLogs = () => {
    if (!actions.onDownloadLogs) return;
    actions.onDownloadLogs();
    setState((draft) => {
      draft.logsDownloaded = true;
    });
    if (logsTimer !== null) {
      window.clearTimeout(logsTimer);
    }
    logsTimer = window.setTimeout(() => {
      logsTimer = null;
      setState((draft) => {
        draft.logsDownloaded = false;
      });
    }, 2000);
  };

  const reset = () => {
    clearTimers();
    currentPercent = 0;
    lastResourcePercent = 0;
    const initial = createInitialState();
    setState((draft) => {
      draft.visible = initial.visible;
      draft.hiding = initial.hiding;
      draft.step = initial.step;
      draft.totalSteps = initial.totalSteps;
      draft.phaseLabel = initial.phaseLabel;
      draft.detail = initial.detail;
      draft.percent = initial.percent;
      draft.rendererBadge = initial.rendererBadge;
      draft.threadBadge = initial.threadBadge;
      draft.multithreaded = initial.multithreaded;
      draft.errorMessage = initial.errorMessage;
      draft.logsDownloaded = initial.logsDownloaded;
    });
  };

  return {
    state,
    controller,
    setActions,
    triggerReload,
    triggerDownloadLogs,
    reset,
  };
}

export const bootLoader = createBootLoaderStore();
export const bootLoaderState = bootLoader.state;
export const bootLoaderController = bootLoader.controller;
export const setBootLoaderActions = bootLoader.setActions;
export const resetBootLoader = bootLoader.reset;

declare global {
  interface Window {
    __bootLoader?: {
      controller: BootLoaderController;
      reset: () => void;
    };
  }
}

if (import.meta.env.DEV && typeof window !== 'undefined') {
  window.__bootLoader = {
    controller: bootLoaderController,
    reset: resetBootLoader,
  };
}
