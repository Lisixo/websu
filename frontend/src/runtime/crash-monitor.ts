import {
  getRecentLogs,
  recordLog,
  safeFormatArg,
  setLogRuntimeMetadata,
  subscribeLogs,
} from './log-collector.ts';

export interface CrashReport {
  source: string;
  summary: string;
  details: string;
  timestamp: string;
  exitCode?: number;
}

export interface DotnetModuleCrashHooks {
  print: (...args: unknown[]) => void;
  printErr: (...args: unknown[]) => void;
  onAbort: (reason: unknown) => void;
  onExit: (code: number) => void;
}

export interface CrashMonitorOptions {
  onCrash: (report: CrashReport) => void;
  onCrashDetailUpdate?: (report: CrashReport) => void;
}

export interface CrashMonitorController {
  getModuleConfigHooks(): DotnetModuleCrashHooks;
  markRuntimeStarted(): void;
  hasCrashed(): boolean;
  handleBridgeError(context: string, err: unknown, alwaysFatal?: boolean): boolean;
  reportCrash(source: string, details: string, exitCode?: number): void;
  dispose(): void;
}

const MAX_CRASH_DETAILS_LENGTH = 16_384;
const CRASH_DETAIL_MERGE_WINDOW_MS = 5_000;

const FATAL_MONO_PATTERNS: readonly RegExp[] = [
  /MONO_WASM:\s*forcing abort/i,
  /(?:^|\r?\n)\[MONO\]\s/,
  /(?:^|\r?\n)Aborted\(/,
  /\.NET runtime already exited/i,
  /worker sent an error!/i,
  /WebAssembly\.RuntimeError/i,
  /\bRuntimeError:\s*(?:unreachable|memory access out of bounds|table index is out of bounds|indirect call|integer divide by zero|integer overflow|function signature mismatch)/i,
];

const FATAL_MONO_STDOUT_PATTERNS: readonly RegExp[] = [
  /WAITING for \d+ threads, got \d+ suspended/i,
  /STATE CUE CARD:/,
  /Dumping web worker info as seen by UI thread/i,
];

const STW_DIAGNOSTIC_CONTINUATION_PATTERN =
  /(?:WAITING for \d+ threads|STATE CUE CARD:|GC INITIATOR|\b0x[0-9a-f?*]+\s*-\s*(?:starting|detached|running|async suspended|self suspended|blocking)|Dumping web worker info|\[MONO\])/i;

export function isFatalMonoMessage(text: string): boolean {
  if (!text) return false;
  for (let i = 0; i < FATAL_MONO_PATTERNS.length; i++) {
    if (FATAL_MONO_PATTERNS[i].test(text)) {
      return true;
    }
  }
  return false;
}

export function isFatalMonoStdoutMessage(text: string): boolean {
  if (!text) return false;
  for (let i = 0; i < FATAL_MONO_STDOUT_PATTERNS.length; i++) {
    if (FATAL_MONO_STDOUT_PATTERNS[i].test(text)) {
      return true;
    }
  }
  return false;
}

export function isFatalRuntimeError(err: unknown): boolean {
  if (typeof WebAssembly !== 'undefined' && err instanceof WebAssembly.RuntimeError) {
    return true;
  }
  if (typeof err === 'object' && err !== null && (err as { name?: unknown }).name === 'ExitStatus') {
    return true;
  }
  const text = safeFormatArg(err);
  return isFatalMonoMessage(text);
}

function inferCrashSourceFromMessage(text: string): string {
  if (isFatalMonoStdoutMessage(text)) {
    return 'Mono GC/thread suspension timeout';
  }
  if (/MONO_WASM:\s*forcing abort/i.test(text) || /(?:^|\r?\n)Aborted\(/.test(text)) {
    return 'Mono runtime abort';
  }
  if (/(?:^|\r?\n)\[MONO\]\s/.test(text)) {
    return 'Mono native error';
  }
  if (/worker sent an error!/i.test(text)) {
    return 'Worker thread error';
  }
  if (/\.NET runtime already exited/i.test(text)) {
    return 'Mono runtime exited';
  }
  if (/WebAssembly\.RuntimeError/i.test(text) || /\bRuntimeError:/i.test(text)) {
    return 'WebAssembly runtime error';
  }
  return 'Mono runtime error';
}

function summarizeCrashDetails(details: string, fallback: string): string {
  const lines = details.split(/\r?\n/);
  for (let i = 0; i < lines.length; i++) {
    const trimmed = lines[i].trim();
    if (trimmed.length > 0) {
      return trimmed.length > 220 ? `${trimmed.slice(0, 217)}...` : trimmed;
    }
  }
  return fallback;
}

function findRecentFatalDetail(): string | null {
  const recentLogs = getRecentLogs(15_000, ['error', 'log', 'info']);
  const matched: string[] = [];
  const recentErrors: string[] = [];
  for (let i = 0; i < recentLogs.length; i++) {
    const entry = recentLogs[i];
    const msg = entry.message;
    if (entry.level === 'error') {
      recentErrors.push(msg);
      if (
        isFatalMonoMessage(msg) ||
        msg.includes('[MONO]') ||
        msg.includes('MONO_WASM') ||
        msg.includes('Aborted(')
      ) {
        matched.push(msg);
      }
    } else if (isFatalMonoStdoutMessage(msg) || STW_DIAGNOSTIC_CONTINUATION_PATTERN.test(msg)) {
      matched.push(msg);
    }
  }
  if (matched.length > 0) {
    return matched.slice(-12).join('\n\n');
  }
  if (recentErrors.length > 0) {
    return recentErrors.slice(-3).join('\n\n');
  }
  return null;
}

export function createCrashMonitor(options: CrashMonitorOptions): CrashMonitorController {
  let crashed = false;
  let runtimeStarted = false;
  let crashedAtMs = 0;
  let activeReport: CrashReport | null = null;
  let disposed = false;

  const triggerCrash = (source: string, rawDetails: string, exitCode?: number): void => {
    if (disposed) return;
    const details = rawDetails.trim() || `${source}${exitCode !== undefined ? ` (exit code ${exitCode})` : ''}`;

    if (crashed) {
      if (
        activeReport &&
        Date.now() - crashedAtMs <= CRASH_DETAIL_MERGE_WINDOW_MS &&
        !activeReport.details.includes(details) &&
        activeReport.details.length < MAX_CRASH_DETAILS_LENGTH
      ) {
        const merged = `${activeReport.details}\n\n${details}`;
        activeReport = {
          ...activeReport,
          details:
            merged.length > MAX_CRASH_DETAILS_LENGTH
              ? `${merged.slice(0, MAX_CRASH_DETAILS_LENGTH)}... [truncated]`
              : merged,
        };
        options.onCrashDetailUpdate?.(activeReport);
      }
      return;
    }

    crashed = true;
    crashedAtMs = Date.now();
    const summary = summarizeCrashDetails(details, source);
    const report: CrashReport = {
      source,
      summary,
      details,
      timestamp: new Date(crashedAtMs).toISOString(),
      exitCode,
    };
    activeReport = report;

    setLogRuntimeMetadata({
      status: 'CRASHED',
      crashSource: source,
      crashSummary: summary,
    });
    recordLog('fatal', `[CrashMonitor] ${source}: ${summary}`, 'crash-monitor');
    options.onCrash(report);
  };

  const unsubscribeLogs = subscribeLogs((entry) => {
    if (disposed) return;
    if (entry.level === 'error') {
      if (!isFatalMonoMessage(entry.message)) return;
      triggerCrash(inferCrashSourceFromMessage(entry.message), entry.message);
      return;
    }

    if (entry.level === 'log' || entry.level === 'info') {
      if (isFatalMonoStdoutMessage(entry.message)) {
        triggerCrash(inferCrashSourceFromMessage(entry.message), entry.message);
      } else if (crashed && STW_DIAGNOSTIC_CONTINUATION_PATTERN.test(entry.message)) {
        triggerCrash('Mono GC/thread suspension timeout', entry.message);
      }
    }
  });

  const onWindowError = (ev: ErrorEvent) => {
    if (disposed) return;
    const location =
      ev.filename ? ` (${ev.filename}:${ev.lineno || 0}:${ev.colno || 0})` : '';
    const errText = ev.error !== undefined && ev.error !== null ? safeFormatArg(ev.error) : ev.message || 'Unknown error';
    const formatted = errText.includes(ev.filename || '') ? errText : `${errText}${location}`;
    recordLog('error', formatted, 'window.error');

    const isDotnetScriptError =
      typeof ev.filename === 'string' &&
      ev.filename.includes('/_framework/dotnet') &&
      ev.error !== undefined &&
      ev.error !== null;

    if (isFatalRuntimeError(ev.error) || isFatalMonoMessage(formatted) || isDotnetScriptError) {
      triggerCrash(inferCrashSourceFromMessage(formatted), formatted);
    }
  };

  const onUnhandledRejection = (ev: PromiseRejectionEvent) => {
    if (disposed) return;
    const formatted = safeFormatArg(ev.reason);
    recordLog('error', formatted, 'unhandledrejection');

    if (isFatalRuntimeError(ev.reason) || isFatalMonoMessage(formatted)) {
      triggerCrash(inferCrashSourceFromMessage(formatted), formatted);
    }
  };

  const hasWindowListeners = typeof window !== 'undefined' && typeof window.addEventListener === 'function';
  if (hasWindowListeners) {
    window.addEventListener('error', onWindowError);
    window.addEventListener('unhandledrejection', onUnhandledRejection);
  }

  return {
    getModuleConfigHooks(): DotnetModuleCrashHooks {
      return {
        print: (...args: unknown[]) => {
          console.log(...args);
        },
        printErr: (...args: unknown[]) => {
          console.error(...args);
        },
        onAbort: (reason: unknown) => {
          const reasonText = reason !== undefined && reason !== null && reason !== '' ? safeFormatArg(reason) : '';
          const recentDetail = findRecentFatalDetail();
          let details = reasonText;
          if (recentDetail && (!details || !recentDetail.includes(details))) {
            details = details ? `${details}\n\n${recentDetail}` : recentDetail;
          }
          if (!details) {
            details = 'Mono WebAssembly runtime aborted unexpectedly.';
          }
          triggerCrash('Mono runtime abort', details, 1);
        },
        onExit: (code: number) => {
          if (code === 0 && !runtimeStarted) return;
          const recentDetail = findRecentFatalDetail();
          const header = `Mono WebAssembly runtime exited with code ${code}.`;
          const details = recentDetail ? `${header}\n\n${recentDetail}` : header;
          triggerCrash(code === 0 ? 'Mono runtime exited' : `Mono runtime exited (${code})`, details, code);
        },
      };
    },
    markRuntimeStarted() {
      runtimeStarted = true;
    },
    hasCrashed() {
      return crashed;
    },
    handleBridgeError(context: string, err: unknown, alwaysFatal = false): boolean {
      const formatted = safeFormatArg(err);
      if (alwaysFatal || isFatalRuntimeError(err) || isFatalMonoMessage(formatted)) {
        triggerCrash(`${context} error`, formatted);
        return true;
      }
      return false;
    },
    reportCrash(source: string, details: string, exitCode?: number) {
      triggerCrash(source, details, exitCode);
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      unsubscribeLogs();
      if (hasWindowListeners && typeof window.removeEventListener === 'function') {
        window.removeEventListener('error', onWindowError);
        window.removeEventListener('unhandledrejection', onUnhandledRejection);
      }
    },
  };
}
