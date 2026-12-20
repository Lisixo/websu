import { createStore } from 'solid-js';
import { flushPersistence } from '../bridge/filesystem.ts';
import type { CrashReport } from '../runtime/crash-monitor.ts';
import { downloadCollectedLogs } from '../runtime/log-collector.ts';

export interface CrashScreenController {
  show(report: CrashReport): void;
  updateDetails(report: CrashReport): void;
  reset(): void;
}

export interface CrashScreenState {
  visible: boolean;
  report: CrashReport | null;
  restarting: boolean;
  logsDownloaded: boolean;
}

const [state, setState] = createStore<CrashScreenState>({
  visible: false,
  report: null,
  restarting: false,
  logsDownloaded: false,
});

let downloadLabelTimer: number | null = null;

export const crashScreenState = state;

export const crashScreenController: CrashScreenController = {
  show(report: CrashReport) {
    setState((draft) => {
      draft.visible = true;
      draft.report = { ...report };
    });
  },

  updateDetails(report: CrashReport) {
    setState((draft) => {
      draft.report = { ...report };
    });
  },

  reset() {
    if (downloadLabelTimer !== null) {
      window.clearTimeout(downloadLabelTimer);
      downloadLabelTimer = null;
    }
    setState((draft) => {
      draft.visible = false;
      draft.report = null;
      draft.restarting = false;
      draft.logsDownloaded = false;
    });
  },
};

export function triggerCrashRestart(): void {
  if (state.restarting) return;
  setState((draft) => {
    draft.restarting = true;
  });

  void (async () => {
    try {
      await Promise.race([
        flushPersistence().catch(() => {}),
        new Promise<void>((resolve) => window.setTimeout(resolve, 500)),
      ]);
    } finally {
      window.location.reload();
    }
  })();
}

export function triggerCrashDownloadLogs(): void {
  downloadCollectedLogs('game-crash');
  setState((draft) => {
    draft.logsDownloaded = true;
  });
  if (downloadLabelTimer !== null) {
    window.clearTimeout(downloadLabelTimer);
  }
  downloadLabelTimer = window.setTimeout(() => {
    downloadLabelTimer = null;
    setState((draft) => {
      draft.logsDownloaded = false;
    });
  }, 2000);
}

declare global {
  interface Window {
    __crashScreen?: {
      show: (report: CrashReport) => void;
      reset: () => void;
    };
  }
}

if (import.meta.env.DEV && typeof window !== 'undefined') {
  window.__crashScreen = {
    show: crashScreenController.show,
    reset: crashScreenController.reset,
  };
}
