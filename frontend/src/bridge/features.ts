import { flushPersistence } from './filesystem.ts';
import type { DotnetRuntime, WasmMemoryView } from './types.ts';

let dotnetRuntime: DotnetRuntime | null = null;
let satelliteCultureLookup: Map<string, string> | null = null;

let popupBlockedHandler: ((href: string) => void) | null = null;

export function setPopupBlockedHandler(handler: ((href: string) => void) | null): void {
  popupBlockedHandler = handler;
}

export function attachDotnetRuntime(runtime: DotnetRuntime | null): void {
  dotnetRuntime = runtime;
  satelliteCultureLookup = null;
}

function legacyCopyText(text: string): boolean {
  if (typeof document === 'undefined' || !document.body) return false;
  const prevFocused = document.activeElement as HTMLElement | null;
  const textarea = document.createElement('textarea');
  textarea.value = text;
  textarea.setAttribute('readonly', '');
  textarea.style.position = 'fixed';
  textarea.style.top = '-9999px';
  textarea.style.left = '-9999px';
  textarea.style.opacity = '0';
  document.body.appendChild(textarea);
  textarea.focus({ preventScroll: true });
  textarea.select();
  textarea.setSelectionRange(0, textarea.value.length);
  let ok = false;
  try {
    ok = document.execCommand('copy');
  } catch (err) {
    console.warn('[Clipboard] execCommand copy failed:', err);
  } finally {
    textarea.remove();
    if (prevFocused && typeof prevFocused.focus === 'function') {
      try {
        prevFocused.focus({ preventScroll: true });
      } catch {
        // Ignore focus restoration failures.
      }
    }
  }
  return ok;
}

export function clipboardWriteText(text: string): boolean {
  const value = text ?? '';
  if (typeof navigator !== 'undefined' && navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
    navigator.clipboard.writeText(value).catch((err) => {
      if (!legacyCopyText(value)) {
        console.warn('[Clipboard] writeText failed:', err);
      }
    });
    return true;
  }
  return legacyCopyText(value);
}

export function clipboardWriteImagePng(pngBytes: WasmMemoryView): boolean {
  if (!pngBytes || pngBytes.byteLength === 0) return false;
  // Copy synchronously while the WASM MemoryView span is valid.
  const copy = new Uint8Array(pngBytes.byteLength);
  pngBytes.copyTo(copy);

  if (
    typeof navigator !== 'undefined' &&
    navigator.clipboard &&
    typeof navigator.clipboard.write === 'function' &&
    typeof ClipboardItem === 'function'
  ) {
    try {
      const item = new ClipboardItem({ 'image/png': new Blob([copy], { type: 'image/png' }) });
      navigator.clipboard.write([item]).catch((err) => {
        console.warn('[Clipboard] write image failed:', err);
      });
      return true;
    } catch (err) {
      console.warn('[Clipboard] ClipboardItem image failed:', err);
      return false;
    }
  }
  return false;
}

export function openUrl(url: string): boolean {
  if (typeof url !== 'string') return false;
  const trimmed = url.trim();
  if (!trimmed) return false;

  let parsed: URL;
  try {
    parsed = new URL(trimmed);
  } catch {
    console.warn('[Links] Rejected invalid URL:', trimmed);
    return false;
  }

  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:' && parsed.protocol !== 'mailto:') {
    console.warn('[Links] Rejected unsupported URL protocol:', parsed.protocol);
    return false;
  }

  const href = parsed.href;
  if (parsed.protocol === 'mailto:') {
    if (typeof document !== 'undefined' && document.body) {
      const a = document.createElement('a');
      a.href = href;
      a.rel = 'noopener noreferrer';
      document.body.appendChild(a);
      a.click();
      a.remove();
      return true;
    }
    return false;
  }

  // Omit 'noopener' in window features so browsers return the Window handle for popup-block detection.
  const win = window.open(href, '_blank');
  if (win) {
    try {
      win.opener = null;
    } catch {
      // Ignore cross-origin opener guard.
    }
    return true;
  }

  console.warn('[Links] Popup blocked for URL, showing fallback banner:', href);
  popupBlockedHandler?.(href);
  return false;
}

interface SatelliteAssetEntry {
  name?: string;
}

function getSatelliteCultureLookup(): Map<string, string> {
  if (satelliteCultureLookup) return satelliteCultureLookup;
  const map = new Map<string, string>();
  const resources = dotnetRuntime?.getConfig?.()?.resources?.satelliteResources;
  if (resources && typeof resources === 'object') {
    for (const key of Object.keys(resources)) {
      map.set(key.toLowerCase(), key);
    }
  }
  satelliteCultureLookup = map;
  return map;
}

export function getSatelliteAssetUrls(culturesCsv: string): string {
  if (typeof culturesCsv !== 'string' || !culturesCsv.trim()) return '';
  const satelliteResources = dotnetRuntime?.getConfig?.()?.resources?.satelliteResources;
  if (!satelliteResources || typeof satelliteResources !== 'object') return '';

  const lookup = getSatelliteCultureLookup();
  const urls: string[] = [];
  const seen = new Set<string>();

  for (const raw of culturesCsv.split(',')) {
    const trimmed = raw.trim();
    if (!trimmed) continue;
    const canonical = lookup.get(trimmed.toLowerCase());
    if (!canonical) continue;

    const entries = satelliteResources[canonical];
    if (Array.isArray(entries)) {
      for (const item of entries as SatelliteAssetEntry[]) {
        if (!item || typeof item.name !== 'string' || !item.name) continue;
        const url = `/_framework/${canonical}/${item.name}`;
        if (!seen.has(url)) {
          seen.add(url);
          urls.push(url);
        }
      }
    } else if (entries && typeof entries === 'object') {
      for (const assetName of Object.keys(entries as Record<string, unknown>)) {
        if (!assetName) continue;
        const url = `/_framework/${canonical}/${assetName}`;
        if (!seen.has(url)) {
          seen.add(url);
          urls.push(url);
        }
      }
    }
  }

  return urls.join('\n');
}

const stagedAssets = new Map<string, Uint8Array>();

export async function fetchAssetBytes(url: string): Promise<number> {
  const resp = await fetch(url, { cache: 'force-cache' });
  if (!resp.ok) {
    throw new Error(`HTTP ${resp.status} while fetching ${url}`);
  }
  const bytes = new Uint8Array(await resp.arrayBuffer());
  stagedAssets.set(url, bytes);
  return bytes.byteLength;
}

export function takeFetchedAssetBytes(url: string, dstBytes: WasmMemoryView): number {
  const bytes = stagedAssets.get(url);
  stagedAssets.delete(url);
  if (!bytes || bytes.byteLength === 0) return 0;
  dstBytes.set(bytes);
  return bytes.byteLength;
}

export function reloadApp(clearRendererQueryParam: boolean): void {
  void (async () => {
    try {
      await flushPersistence();
    } catch (err) {
      console.warn('[Persistence] Flush before reload failed:', err);
    }

    if (clearRendererQueryParam) {
      const url = new URL(window.location.href);
      if (url.searchParams.has('renderer')) {
        url.searchParams.delete('renderer');
        window.location.replace(url.toString());
        return;
      }
    }

    window.location.reload();
  })();
}

export function downloadFile(filename: string, dataBytes: WasmMemoryView): boolean {
  if (typeof document === 'undefined' || !document.body) return false;
  const cleanName = (filename || 'download.bin').trim() || 'download.bin';
  const len = dataBytes ? dataBytes.byteLength : 0;
  const copy = new Uint8Array(len);
  if (len > 0 && dataBytes) {
    dataBytes.copyTo(copy);
  }
  const blob = new Blob([copy], { type: 'application/octet-stream' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = cleanName;
  a.style.display = 'none';
  document.body.appendChild(a);
  a.click();
  a.remove();
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000);
  return true;
}

const stagedPickedFiles: Array<{ name: string; bytes: Uint8Array }> = [];

export function pickLocalFiles(): Promise<number> {
  stagedPickedFiles.length = 0;
  if (typeof document === 'undefined' || !document.body) {
    return Promise.resolve(0);
  }

  return new Promise<number>((resolve) => {
    const input = document.createElement('input');
    input.type = 'file';
    input.multiple = true;
    input.style.position = 'fixed';
    input.style.top = '-9999px';
    input.style.left = '-9999px';
    input.style.opacity = '0';

    let settled = false;
    let focusTimer: number | null = null;

    const cleanup = () => {
      if (focusTimer !== null) {
        window.clearTimeout(focusTimer);
        focusTimer = null;
      }
      window.removeEventListener('focus', onWindowFocus, true);
      input.removeEventListener('change', onChange);
      input.removeEventListener('cancel', onCancel);
      input.remove();
    };

    const finish = (count: number) => {
      if (settled) return;
      settled = true;
      cleanup();
      resolve(count);
    };

    const onChange = () => {
      if (settled) return;
      const files = input.files ? Array.from(input.files) : [];
      if (files.length === 0) {
        finish(0);
        return;
      }
      void (async () => {
        try {
          for (const file of files) {
            const buf = await file.arrayBuffer();
            stagedPickedFiles.push({
              name: file.name,
              bytes: new Uint8Array(buf),
            });
          }
          finish(stagedPickedFiles.length);
        } catch (err) {
          console.warn('[FileExplorer] Failed reading picked files:', err);
          stagedPickedFiles.length = 0;
          finish(0);
        }
      })();
    };

    const onCancel = () => {
      finish(0);
    };

    const onWindowFocus = () => {
      if (focusTimer !== null) {
        window.clearTimeout(focusTimer);
      }
      focusTimer = window.setTimeout(() => {
        if (!settled && (!input.files || input.files.length === 0)) {
          finish(0);
        }
      }, 500);
    };

    input.addEventListener('change', onChange);
    input.addEventListener('cancel', onCancel);
    window.addEventListener('focus', onWindowFocus, true);

    document.body.appendChild(input);
    input.click();
  });
}

export function getPickedFileName(index: number): string {
  if (index < 0 || index >= stagedPickedFiles.length) return '';
  return stagedPickedFiles[index].name;
}

export function getPickedFileSize(index: number): number {
  if (index < 0 || index >= stagedPickedFiles.length) return 0;
  return stagedPickedFiles[index].bytes.byteLength;
}

export function copyPickedFileBytes(index: number, dstBytes: WasmMemoryView): number {
  if (index < 0 || index >= stagedPickedFiles.length) return 0;
  const bytes = stagedPickedFiles[index].bytes;
  if (!bytes || bytes.byteLength === 0) return 0;
  const len = Math.min(bytes.byteLength, dstBytes.byteLength);
  dstBytes.set(len === bytes.byteLength ? bytes : bytes.subarray(0, len));
  return len;
}

export function clearPickedFiles(): void {
  stagedPickedFiles.length = 0;
}

let fullscreenToggleHandler: (() => boolean) | null = null;

export function setFullscreenToggleHandler(handler: (() => boolean) | null): void {
  fullscreenToggleHandler = handler;
}

export function toggleFullscreen(): boolean {
  return fullscreenToggleHandler ? fullscreenToggleHandler() : false;
}

export function getPageOrigin(): string {
  return typeof window !== 'undefined' && window.location ? window.location.origin : '';
}

export function loadSatelliteCultures(_culturesCsv: string): Promise<number> {
  return Promise.resolve(0);
}

export function isFullscreen(): boolean {
  return typeof document !== 'undefined' && Boolean(document.fullscreenElement);
}
