export type LogLevel = 'debug' | 'info' | 'log' | 'warn' | 'error' | 'fatal';

export interface LogEntry {
  seq: number;
  timestamp: string;
  timeMs: number;
  level: LogLevel;
  source: string;
  message: string;
}

export interface LogCounts {
  total: number;
  dropped: number;
  debug: number;
  info: number;
  log: number;
  warn: number;
  error: number;
  fatal: number;
}

export interface LogRuntimeMetadata {
  renderer?: string;
  multithreaded?: boolean;
  status?: string;
  crashSource?: string;
  crashSummary?: string;
}

const MAX_LOG_ENTRIES = 10_000;
const MAX_ARG_LENGTH = 32_768;

const LEVEL_TAGS: Record<LogLevel, string> = {
  debug: 'DEBUG',
  info: 'INFO ',
  log: 'LOG  ',
  warn: 'WARN ',
  error: 'ERROR',
  fatal: 'FATAL',
};

const entries: LogEntry[] = [];
const listeners = new Set<(entry: LogEntry) => void>();
const countsByLevel: Record<LogLevel, number> = {
  debug: 0,
  info: 0,
  log: 0,
  warn: 0,
  error: 0,
  fatal: 0,
};

let nextSeq = 1;
let droppedCount = 0;
let installed = false;
let capturing = false;
let runtimeMetadata: LogRuntimeMetadata = {
  status: 'BOOTING',
};

function truncateText(text: string): string {
  if (text.length <= MAX_ARG_LENGTH) return text;
  return `${text.slice(0, MAX_ARG_LENGTH)}... [truncated ${text.length - MAX_ARG_LENGTH} chars]`;
}

function formatError(err: Error, seen: WeakSet<object>): string {
  if (seen.has(err)) return '[Circular Error]';
  seen.add(err);
  const base = err.stack || `${err.name}: ${err.message}`;
  const cause = (err as { cause?: unknown }).cause;
  if (cause !== undefined) {
    const causeText =
      cause instanceof Error ? formatError(cause, seen) : safeFormatArg(cause, seen);
    return `${base}\nCaused by: ${causeText}`;
  }
  return base;
}

export function safeFormatArg(arg: unknown, seen = new WeakSet<object>()): string {
  if (typeof arg === 'string') return truncateText(arg);
  if (arg === null) return 'null';
  if (arg === undefined) return 'undefined';
  if (typeof arg === 'number' || typeof arg === 'boolean' || typeof arg === 'bigint') {
    return String(arg);
  }
  if (typeof arg === 'symbol') return arg.toString();
  if (typeof arg === 'function') {
    return `[Function ${arg.name || 'anonymous'}]`;
  }
  if (arg instanceof Error) {
    return truncateText(formatError(arg, seen));
  }
  if (typeof arg === 'object') {
    try {
      const jsonSeen = new WeakSet<object>();
      const serialized = JSON.stringify(arg, (_key, value: unknown) => {
        if (value instanceof Error) {
          return formatError(value, seen);
        }
        if (typeof value === 'bigint') {
          return `${value.toString()}n`;
        }
        if (typeof value === 'object' && value !== null) {
          if (jsonSeen.has(value)) return '[Circular]';
          jsonSeen.add(value);
        }
        return value;
      });
      if (serialized !== undefined) {
        return truncateText(serialized);
      }
    } catch {
      // Fall back to String(arg) below.
    }
  }
  try {
    return truncateText(String(arg));
  } catch {
    return '[Unprintable value]';
  }
}

export function formatLogArgs(args: readonly unknown[]): string {
  if (args.length === 0) return '';
  const parts: string[] = [];
  for (let i = 0; i < args.length; i++) {
    parts.push(safeFormatArg(args[i]));
  }
  return parts.join(' ');
}

function appendEntry(level: LogLevel, message: string, source: string): LogEntry {
  const now = Date.now();
  const entry: LogEntry = {
    seq: nextSeq++,
    timestamp: new Date(now).toISOString(),
    timeMs: now,
    level,
    source,
    message,
  };

  if (entries.length >= MAX_LOG_ENTRIES) {
    entries.shift();
    droppedCount++;
  }
  entries.push(entry);
  countsByLevel[level]++;

  for (const listener of listeners) {
    try {
      listener(entry);
    } catch {
      // Never let a log subscriber throw back into console or runtime callers.
    }
  }

  return entry;
}

export function recordLog(level: LogLevel, message: string, source = 'runtime'): LogEntry {
  return appendEntry(level, truncateText(message), source);
}

export function installLogCollector(): void {
  if (installed) return;
  installed = true;

  const origDebug = console.debug.bind(console);
  const origInfo = console.info.bind(console);
  const origLog = console.log.bind(console);
  const origWarn = console.warn.bind(console);
  const origError = console.error.bind(console);
  const origAssert = console.assert.bind(console);

  const wrap = (level: LogLevel, original: (...args: unknown[]) => void) => {
    return (...args: unknown[]) => {
      original(...args);
      if (capturing) return;
      capturing = true;
      try {
        appendEntry(level, formatLogArgs(args), 'console');
      } finally {
        capturing = false;
      }
    };
  };

  console.debug = wrap('debug', origDebug);
  console.info = wrap('info', origInfo);
  console.log = wrap('log', origLog);
  console.warn = wrap('warn', origWarn);
  console.error = wrap('error', origError);
  console.assert = (condition?: boolean, ...args: unknown[]) => {
    origAssert(condition, ...args);
    if (condition || capturing) return;
    capturing = true;
    try {
      const detail = args.length > 0 ? `: ${formatLogArgs(args)}` : '';
      appendEntry('error', `Assertion failed${detail}`, 'console.assert');
    } finally {
      capturing = false;
    }
  };
}

export function subscribeLogs(listener: (entry: LogEntry) => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function getRecentLogs(windowMs = 15_000, levels?: readonly LogLevel[]): LogEntry[] {
  const cutoff = Date.now() - windowMs;
  const levelSet = levels ? new Set(levels) : null;
  const out: LogEntry[] = [];
  for (let i = entries.length - 1; i >= 0; i--) {
    const entry = entries[i];
    if (entry.timeMs < cutoff) break;
    if (!levelSet || levelSet.has(entry.level)) {
      out.push(entry);
    }
  }
  out.reverse();
  return out;
}

export function getLogCounts(): LogCounts {
  return {
    total:
      countsByLevel.debug +
      countsByLevel.info +
      countsByLevel.log +
      countsByLevel.warn +
      countsByLevel.error +
      countsByLevel.fatal,
    dropped: droppedCount,
    debug: countsByLevel.debug,
    info: countsByLevel.info,
    log: countsByLevel.log,
    warn: countsByLevel.warn,
    error: countsByLevel.error,
    fatal: countsByLevel.fatal,
  };
}

export function setLogRuntimeMetadata(patch: Partial<LogRuntimeMetadata>): void {
  runtimeMetadata = { ...runtimeMetadata, ...patch };
}

export function formatLogsForExport(extraMeta?: Partial<LogRuntimeMetadata>): string {
  const meta: LogRuntimeMetadata = { ...runtimeMetadata, ...extraMeta };
  const counts = getLogCounts();
  const lines: string[] = [
    '=== Log Export ===',
    `Exported: ${new Date().toISOString()}`,
    `URL: ${typeof window !== 'undefined' ? window.location.href : 'N/A'}`,
    `User-Agent: ${typeof navigator !== 'undefined' ? navigator.userAgent : 'N/A'}`,
    `Cross-Origin Isolated: ${Boolean(globalThis.crossOriginIsolated)}`,
    `Renderer: ${meta.renderer ?? 'unknown'}`,
    `Threads: ${meta.multithreaded === undefined ? 'unknown' : meta.multithreaded ? 'MT (SAB)' : 'ST'}`,
    `Status: ${meta.status ?? 'unknown'}`,
  ];

  if (meta.crashSource) {
    lines.push(`Crash Source: ${meta.crashSource}`);
  }
  if (meta.crashSummary) {
    lines.push(`Crash Summary: ${meta.crashSummary}`);
  }

  lines.push(
    `Total Captured Entries: ${counts.total}${counts.dropped > 0 ? ` (${counts.dropped} dropped)` : ''}`,
    `Counts by Level: debug=${counts.debug} info=${counts.info} log=${counts.log} warn=${counts.warn} error=${counts.error} fatal=${counts.fatal}`,
    '================================================',
  );

  if (droppedCount > 0) {
    lines.push(`--- ${droppedCount} older log entries dropped (ring buffer limit: ${MAX_LOG_ENTRIES}) ---`);
  }

  for (let i = 0; i < entries.length; i++) {
    const entry = entries[i];
    const tag = LEVEL_TAGS[entry.level];
    const indented = entry.message.replace(/\r?\n/g, '\n    ');
    lines.push(`${entry.timestamp} [${tag}] ${indented}`);
  }

  lines.push('');
  return lines.join('\n');
}

function pad2(n: number): string {
  return String(n).padStart(2, '0');
}

export function downloadCollectedLogs(
  filenamePrefix = 'game-logs',
  extraMeta?: Partial<LogRuntimeMetadata>,
): string {
  const now = new Date();
  const stamp =
    `${now.getFullYear()}${pad2(now.getMonth() + 1)}${pad2(now.getDate())}-` +
    `${pad2(now.getHours())}${pad2(now.getMinutes())}${pad2(now.getSeconds())}`;
  const filename = `${filenamePrefix}-${stamp}.log`;
  const content = formatLogsForExport(extraMeta);
  const blob = new Blob([content], { type: 'text/plain;charset=utf-8' });
  const url = URL.createObjectURL(blob);

  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  link.style.display = 'none';
  document.body.appendChild(link);
  link.click();
  link.remove();

  window.setTimeout(() => {
    URL.revokeObjectURL(url);
  }, 1000);

  return filename;
}
