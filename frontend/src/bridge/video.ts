import type { WasmMemoryView } from './types.ts';

interface HtmlVideoEntry {
  video: HTMLVideoElement;
  blobUrl: string;
  mime: string;
  width: number;
  height: number;
  durationMs: number;
  ready: boolean;
  ended: boolean;
  faulted: boolean;
  hasNewFrame: boolean;
  everUploaded: boolean;
  playErrorLogged: boolean;
  loadedLogged: boolean;
  uploadLogged: boolean;
  lastMediaTime: number;
  rvfcHandle: number;
  lastSeekPerfMs: number;
  disposed: boolean;
}

const videos = new Map<number, HtmlVideoEntry>();
const stateU8 = new Uint8Array(24);
const stateDv = new DataView(stateU8.buffer);

let videoHostContainer: HTMLDivElement | null = null;
let scratchCanvas: HTMLCanvasElement | null = null;
let scratchCtx: CanvasRenderingContext2D | null = null;

function ensureVideoHostContainer(): HTMLDivElement | null {
  if (typeof document === 'undefined') return null;
  if (videoHostContainer && videoHostContainer.isConnected) {
    return videoHostContainer;
  }

  const host = document.createElement('div');
  host.setAttribute('aria-hidden', 'true');
  host.style.position = 'fixed';
  host.style.left = '0';
  host.style.top = '0';
  host.style.width = '2px';
  host.style.height = '2px';
  host.style.opacity = '0.001';
  host.style.pointerEvents = 'none';
  host.style.overflow = 'hidden';
  host.style.zIndex = '-1';

  const parent = document.body || document.documentElement;
  if (!parent) return null;
  parent.appendChild(host);
  videoHostContainer = host;
  return host;
}

function scheduleFrameCallback(entry: HtmlVideoEntry): void {
  if (entry.disposed || typeof entry.video.requestVideoFrameCallback !== 'function') {
    return;
  }

  entry.rvfcHandle = entry.video.requestVideoFrameCallback((_now, metadata) => {
    if (entry.disposed) return;
    entry.hasNewFrame = true;
    if (typeof metadata?.mediaTime === 'number') {
      entry.lastMediaTime = metadata.mediaTime;
    }
    scheduleFrameCallback(entry);
  });
}

function updateMetadata(entry: HtmlVideoEntry): void {
  const v = entry.video;
  if (v.videoWidth > 0 && v.videoHeight > 0) {
    entry.width = v.videoWidth;
    entry.height = v.videoHeight;
  }
  const dur = v.duration;
  if (Number.isFinite(dur) && dur > 0) {
    entry.durationMs = dur * 1000.0;
  }
  if (v.readyState >= 2 && entry.width > 0 && entry.height > 0) {
    entry.ready = true;
  }
}

export function videoCreate(
  videoId: number,
  encodedBytes: WasmMemoryView | null | undefined,
  mime: string,
  loop: boolean,
): void {
  videoDispose(videoId);

  if (!encodedBytes || encodedBytes.byteLength <= 0) {
    return;
  }

  const copy = new Uint8Array(encodedBytes.byteLength);
  encodedBytes.copyTo(copy);

  const blobOptions = mime && mime !== 'video/x-matroska' ? { type: mime } : undefined;
  const blob = new Blob([copy], blobOptions);
  const blobUrl = URL.createObjectURL(blob);

  const video = document.createElement('video');
  video.muted = true;
  video.playsInline = true;
  video.preload = 'auto';
  video.loop = Boolean(loop);
  video.style.width = '2px';
  video.style.height = '2px';
  video.style.display = 'block';

  const host = ensureVideoHostContainer();
  if (host) {
    host.appendChild(video);
  }

  console.info(`[OsuWasm.Video] #${videoId} create: ${copy.byteLength} bytes, mime='${mime || 'sniff'}'`);

  const entry: HtmlVideoEntry = {
    video,
    blobUrl,
    mime,
    width: 0,
    height: 0,
    durationMs: 0,
    ready: false,
    ended: false,
    faulted: false,
    hasNewFrame: false,
    everUploaded: false,
    playErrorLogged: false,
    loadedLogged: false,
    uploadLogged: false,
    lastMediaTime: -1,
    rvfcHandle: 0,
    lastSeekPerfMs: 0,
    disposed: false,
  };

  video.addEventListener('loadedmetadata', () => {
    if (entry.disposed) return;
    updateMetadata(entry);
  });

  video.addEventListener('loadeddata', () => {
    if (entry.disposed) return;
    updateMetadata(entry);
    entry.hasNewFrame = true;
    if (!entry.loadedLogged) {
      entry.loadedLogged = true;
      console.info(
        `[OsuWasm.Video] #${videoId} loadeddata: ${entry.width}x${entry.height}, duration=${entry.durationMs.toFixed(0)}ms, readyState=${video.readyState}`,
      );
    }
  });

  video.addEventListener('canplay', () => {
    if (entry.disposed) return;
    updateMetadata(entry);
    entry.hasNewFrame = true;
  });

  video.addEventListener('seeked', () => {
    if (entry.disposed) return;
    entry.ended = false;
    entry.hasNewFrame = true;
  });

  video.addEventListener('ended', () => {
    if (entry.disposed) return;
    entry.ended = !entry.video.loop;
  });

  video.addEventListener('error', () => {
    if (entry.disposed) return;
    entry.faulted = true;
    const code = video.error?.code ?? 0;
    const msg = video.error?.message ?? 'unknown error';
    const legacyHint =
      code === 4
        ? ' (browser <video> cannot decode legacy containers/codecs such as .avi or .flv)'
        : '';
    console.warn(`[OsuWasm.Video] #${videoId} <video> error (mime='${mime}', code=${code}): ${msg}${legacyHint}`);
  });

  videos.set(videoId, entry);
  scheduleFrameCallback(entry);
  video.src = blobUrl;
  video.load();
}

export function videoSync(
  videoId: number,
  playbackPosMs: number,
  rate: number,
  shouldPlay: boolean,
  loop: boolean,
  outStateBytes: WasmMemoryView | null | undefined,
): void {
  const entry = videos.get(videoId);
  if (!entry || entry.disposed) {
    if (outStateBytes && outStateBytes.byteLength >= 24) {
      stateU8.fill(0);
      stateDv.setInt32(16, 4, true); // faulted
      outStateBytes.set(stateU8);
    }
    return;
  }

  const v = entry.video;
  const wantLoop = Boolean(loop);
  if (v.loop !== wantLoop) {
    v.loop = wantLoop;
  }

  updateMetadata(entry);

  if (entry.ready && !entry.faulted) {
    const durSec = Number.isFinite(v.duration) && v.duration > 0 ? v.duration : 0;
    let targetSec = Math.max(0, playbackPosMs / 1000.0);
    if (durSec > 0) {
      if (wantLoop) {
        targetSec = targetSec % durSec;
      } else if (targetSec > durSec) {
        targetSec = durSec;
      }
    }

    const clampedRate = Number.isFinite(rate) ? Math.min(4.0, Math.max(0.25, rate)) : 1.0;
    if (Math.abs(v.playbackRate - clampedRate) > 0.02) {
      try {
        v.playbackRate = clampedRate;
      } catch {
        // Ignore unsupported playbackRate values in some browsers.
      }
    }

    const withinBounds = wantLoop || entry.durationMs <= 0 || playbackPosMs < entry.durationMs;
    const activePlay = Boolean(shouldPlay) && playbackPosMs >= 0 && withinBounds;

    if (activePlay) {
      if (v.paused && !v.seeking) {
        void v.play().catch((err) => {
          if (!entry.playErrorLogged && !entry.disposed) {
            entry.playErrorLogged = true;
            console.warn(`[OsuWasm.Video] #${videoId} play() rejected:`, err);
          }
        });
      }
    } else if (!v.paused) {
      v.pause();
    }

    const driftMs = Math.abs(v.currentTime - targetSec) * 1000.0;
    const now = performance.now();
    if (activePlay) {
      if (driftMs > 350 && !v.seeking && now - entry.lastSeekPerfMs > 250) {
        entry.lastSeekPerfMs = now;
        v.currentTime = targetSec;
        entry.ended = false;
      }
    } else if (driftMs > 50 && !v.seeking && now - entry.lastSeekPerfMs > 80) {
      entry.lastSeekPerfMs = now;
      v.currentTime = targetSec;
      entry.ended = false;
    }

    if (v.readyState >= 2 && !v.seeking && v.currentTime !== entry.lastMediaTime) {
      entry.lastMediaTime = v.currentTime;
      entry.hasNewFrame = true;
    }
  }

  if (outStateBytes && outStateBytes.byteLength >= 24) {
    const ready = entry.ready && entry.width > 0 && entry.height > 0;
    const canUpload = ready && !entry.faulted && v.readyState >= 2 && !v.seeking;

    let flags = 0;
    if (ready) flags |= 1;
    if (canUpload && (entry.hasNewFrame || !entry.everUploaded)) flags |= 2;
    if (entry.faulted) flags |= 4;
    if (entry.ended) flags |= 8;

    stateDv.setInt32(0, entry.width, true);
    stateDv.setInt32(4, entry.height, true);
    stateDv.setFloat64(8, entry.durationMs, true);
    stateDv.setInt32(16, flags, true);
    stateDv.setFloat32(20, (v.currentTime || 0) * 1000.0, true);
    outStateBytes.set(stateU8);
  }
}

export function videoSeek(videoId: number, targetMs: number): void {
  const entry = videos.get(videoId);
  if (!entry || entry.disposed) return;

  const targetSec = Math.max(0, targetMs / 1000.0);
  entry.lastSeekPerfMs = performance.now();
  entry.ended = false;
  entry.hasNewFrame = true;
  if (entry.ready) {
    try {
      entry.video.currentTime = targetSec;
    } catch {
      // Ignore transient seek failure before metadata settles.
    }
  }
}

export function videoDispose(videoId: number): void {
  const entry = videos.get(videoId);
  if (!entry) return;

  entry.disposed = true;
  videos.delete(videoId);

  if (entry.rvfcHandle && typeof entry.video.cancelVideoFrameCallback === 'function') {
    try {
      entry.video.cancelVideoFrameCallback(entry.rvfcHandle);
    } catch {
      // Ignore cleanup errors.
    }
    entry.rvfcHandle = 0;
  }

  try {
    entry.video.pause();
    entry.video.removeAttribute('src');
    entry.video.load();
    entry.video.remove();
  } catch {
    // Ignore cleanup errors.
  }

  try {
    URL.revokeObjectURL(entry.blobUrl);
  } catch {
    // Ignore cleanup errors.
  }
}

export function getVideoElementForUpload(videoId: number): HTMLVideoElement | null {
  const entry = videos.get(videoId);
  if (!entry || entry.disposed || entry.faulted) return null;

  const v = entry.video;
  if (v.readyState < 2 || v.seeking || v.videoWidth <= 0 || v.videoHeight <= 0) {
    return null;
  }

  return v;
}

export function markVideoFrameUploaded(videoId: number, backend: string): void {
  const entry = videos.get(videoId);
  if (!entry || entry.disposed) return;

  entry.hasNewFrame = false;
  entry.everUploaded = true;
  if (!entry.uploadLogged) {
    entry.uploadLogged = true;
    console.info(
      `[OsuWasm.Video] #${videoId} first GPU frame uploaded via ${backend} (${entry.width}x${entry.height})`,
    );
  }
}

export function drawVideoToScratchCanvas(
  videoEl: HTMLVideoElement,
  width: number,
  height: number,
): HTMLCanvasElement | null {
  if (!scratchCanvas) {
    scratchCanvas = document.createElement('canvas');
    scratchCtx = scratchCanvas.getContext('2d', { alpha: false });
  }
  if (!scratchCanvas || !scratchCtx) return null;

  const w = Math.max(1, width);
  const h = Math.max(1, height);
  if (scratchCanvas.width !== w || scratchCanvas.height !== h) {
    scratchCanvas.width = w;
    scratchCanvas.height = h;
  }

  scratchCtx.drawImage(videoEl, 0, 0, w, h);
  return scratchCanvas;
}
