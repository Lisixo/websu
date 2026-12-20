import { initAudio } from '../bridge/audio.ts';
import { setFullscreenToggleHandler } from '../bridge/features.ts';
import { flushPersistence, hasPendingPersistOps } from '../bridge/filesystem.ts';
import type { HostBridgeExports } from '../bridge/types.ts';

export interface CanvasMetrics {
  dpr: number;
  rect: DOMRect;
  physW: number;
  physH: number;
}

export function getCanvasMetrics(canvas: HTMLCanvasElement): CanvasMetrics {
  const dpr = Math.min(window.devicePixelRatio || 1, 2);
  const rect = canvas.getBoundingClientRect();
  return {
    dpr,
    rect,
    physW: Math.max(320, Math.round(rect.width * dpr)),
    physH: Math.max(240, Math.round(rect.height * dpr)),
  };
}

const PREVENTED_CODES = new Set([
  'Escape',
  'Space',
  'Tab',
  'Backspace',
  'Enter',
  'NumpadEnter',
  'ArrowUp',
  'ArrowDown',
  'ArrowLeft',
  'ArrowRight',
  'Home',
  'End',
  'PageUp',
  'PageDown',
  'Insert',
  'Delete',
  'ContextMenu',
  'AltLeft',
  'AltRight',
  'Slash',
  'Quote',
  'F1',
  'F2',
  'F3',
  'F4',
  'F5',
  'F6',
  'F7',
  'F8',
  'F9',
  'F10',
]);

function isEditableTarget(target: EventTarget | null): boolean {
  if (!target || !(target instanceof HTMLElement)) return false;
  if (target.isContentEditable) return true;
  const tag = target.tagName;
  if (tag === 'TEXTAREA') return true;
  if (tag === 'INPUT') {
    const type = ((target as HTMLInputElement).type || 'text').toLowerCase();
    return type !== 'hidden' && type !== 'file' && type !== 'button' && type !== 'submit' && type !== 'reset';
  }
  return false;
}

function shouldPreventBrowserKey(ev: KeyboardEvent, code: string, isPasteShortcut: boolean): boolean {
  if (code === 'F12' || code === 'F11') return false;
  if (ev.ctrlKey && ev.shiftKey && !ev.altKey && !ev.metaKey && code === 'KeyI') return false;
  if (isPasteShortcut) return false;
  if (PREVENTED_CODES.has(code)) return true;
  return ev.ctrlKey || ev.altKey;
}

export interface InputControllerOptions {
  isDisabled?: () => boolean;
  onBridgeError?: (err: unknown) => void;
}

export function attachInputController(
  canvas: HTMLCanvasElement,
  host: HostBridgeExports,
  isTextInputActive: () => boolean,
  options?: InputControllerOptions,
): void {
  const isDisabled = () => Boolean(options?.isDisabled?.());

  const fire = (p: Promise<unknown> | undefined) => {
    if (isDisabled()) return;
    if (p && typeof p.catch === 'function') {
      p.catch((e) => {
        console.error('[OsuWasm.Host] Async export error:', e);
        options?.onBridgeError?.(e);
      });
    }
  };

  let cachedMetrics = getCanvasMetrics(canvas);
  const refreshCanvasMetrics = () => {
    cachedMetrics = getCanvasMetrics(canvas);
  };

  if (typeof ResizeObserver !== 'undefined') {
    const resizeObserver = new ResizeObserver(refreshCanvasMetrics);
    resizeObserver.observe(canvas);
  }

  window.addEventListener('resize', () => {
    if (isDisabled()) return;
    refreshCanvasMetrics();
    fire(host.ResizeAsync(cachedMetrics.physW, cachedMetrics.physH, cachedMetrics.dpr));
  });

  window.addEventListener('scroll', refreshCanvasMetrics, { capture: true, passive: true });
  canvas.addEventListener('pointerenter', refreshCanvasMetrics);

  canvas.addEventListener('contextmenu', (ev) => {
    if (isDisabled()) return;
    ev.preventDefault();
  });

  let lastPhysX = Number.NaN;
  let lastPhysY = Number.NaN;
  let virtualPhysX = Number.NaN;
  let virtualPhysY = Number.NaN;
  let exclusiveCursorDesired = false;

  const requestPointerLockRaw = () => {
    if (typeof canvas.requestPointerLock !== 'function') return;
    try {
      const maybePromise = (
        canvas as unknown as {
          requestPointerLock: (opts?: { unadjustedMovement?: boolean }) => Promise<void> | void;
        }
      ).requestPointerLock({ unadjustedMovement: true });
      if (maybePromise && typeof (maybePromise as Promise<void>).catch === 'function') {
        (maybePromise as Promise<void>).catch(() => {
          try {
            const fallback = canvas.requestPointerLock() as unknown;
            if (fallback && typeof (fallback as Promise<void>).catch === 'function') {
              (fallback as Promise<void>).catch((err) => {
                console.warn('[Input] requestPointerLock failed:', err);
              });
            }
          } catch (err) {
            console.warn('[Input] requestPointerLock fallback failed:', err);
          }
        });
      }
    } catch {
      try {
        const fallback = canvas.requestPointerLock() as unknown;
        if (fallback && typeof (fallback as Promise<void>).catch === 'function') {
          (fallback as Promise<void>).catch((err) => {
            console.warn('[Input] requestPointerLock failed:', err);
          });
        }
      } catch (err) {
        console.warn('[Input] requestPointerLock failed:', err);
      }
    }
  };

  let escapeKeyLocked = false;
  let escapeKeyLockInFlight = false;
  let escapeKeyLockUnsupportedWarned = false;
  let lastEscapeKeyLockFailureAt = 0;
  const ESCAPE_LOCK_RETRY_COOLDOWN_MS = 1000;

  const lockEscapeKey = (force = false) => {
    if (!document.fullscreenElement) return;
    if (escapeKeyLocked || escapeKeyLockInFlight) return;
    if (!force && lastEscapeKeyLockFailureAt > 0 && performance.now() - lastEscapeKeyLockFailureAt < ESCAPE_LOCK_RETRY_COOLDOWN_MS) {
      return;
    }

    const kb = (
      navigator as Navigator & {
        keyboard?: { lock?: (keys?: string[]) => Promise<void>; unlock?: () => void };
      }
    ).keyboard;
    if (!kb || typeof kb.lock !== 'function') {
      if (!escapeKeyLockUnsupportedWarned) {
        escapeKeyLockUnsupportedWarned = true;
        console.warn('[Input] navigator.keyboard.lock is unavailable (requires a Chromium-based browser in a secure context such as https:// or localhost).');
      }
      return;
    }

    escapeKeyLockInFlight = true;
    try {
      const p = kb.lock(['Escape']);
      if (p && typeof p.then === 'function') {
        p.then(
          () => {
            escapeKeyLockInFlight = false;
            escapeKeyLocked = true;
            lastEscapeKeyLockFailureAt = 0;
          },
          (err) => {
            escapeKeyLockInFlight = false;
            escapeKeyLocked = false;
            lastEscapeKeyLockFailureAt = performance.now();
            console.warn('[Input] navigator.keyboard.lock(["Escape"]) failed:', err);
          },
        );
      } else {
        escapeKeyLockInFlight = false;
        escapeKeyLocked = true;
        lastEscapeKeyLockFailureAt = 0;
      }
    } catch (err) {
      escapeKeyLockInFlight = false;
      escapeKeyLocked = false;
      lastEscapeKeyLockFailureAt = performance.now();
      console.warn('[Input] navigator.keyboard.lock(["Escape"]) failed:', err);
    }
  };

  const unlockKeyboard = () => {
    escapeKeyLocked = false;
    escapeKeyLockInFlight = false;
    lastEscapeKeyLockFailureAt = 0;
    const kb = (
      navigator as Navigator & {
        keyboard?: { lock?: (keys?: string[]) => Promise<void>; unlock?: () => void };
      }
    ).keyboard;
    if (!kb || typeof kb.unlock !== 'function') return;
    try {
      kb.unlock();
    } catch {
      // Ignore keyboard unlock errors.
    }
  };

  const onFullscreenEntered = () => {
    lockEscapeKey(true);
    if (exclusiveCursorDesired && document.fullscreenElement && document.pointerLockElement !== canvas) {
      requestPointerLockRaw();
    }
  };

  const toggleFullscreenExclusive = (): boolean => {
    if (document.fullscreenElement) {
      exclusiveCursorDesired = false;
      unlockKeyboard();
      if (document.pointerLockElement && typeof document.exitPointerLock === 'function') {
        try {
          document.exitPointerLock();
        } catch {
          // Ignore pointer lock exit errors.
        }
      }
      if (typeof document.exitFullscreen === 'function') {
        document.exitFullscreen().catch((err) => {
          console.warn('[Fullscreen] exitFullscreen failed:', err);
        });
      }
      return false;
    }

    exclusiveCursorDesired = true;
    const root = document.documentElement;
    if (typeof root.requestFullscreen === 'function') {
      try {
        const p = root.requestFullscreen({ navigationUI: 'hide' });
        if (p && typeof p.then === 'function') {
          p.then(
            () => onFullscreenEntered(),
            () => {
              root
                .requestFullscreen()
                .then(() => onFullscreenEntered())
                .catch((err) => {
                  console.warn('[Fullscreen] requestFullscreen failed:', err);
                });
            },
          );
        }
      } catch {
        root
          .requestFullscreen()
          .then(() => onFullscreenEntered())
          .catch((err) => {
            console.warn('[Fullscreen] requestFullscreen failed:', err);
          });
      }
    }
    return true;
  };

  setFullscreenToggleHandler(toggleFullscreenExclusive);

  document.addEventListener('fullscreenchange', () => {
    if (isDisabled()) return;
    const isFs = Boolean(document.fullscreenElement);
    if (!isFs) {
      exclusiveCursorDesired = false;
      unlockKeyboard();
      if (document.pointerLockElement === canvas && typeof document.exitPointerLock === 'function') {
        try {
          document.exitPointerLock();
        } catch {
          // Ignore pointer lock exit errors.
        }
      }
    } else {
      onFullscreenEntered();
    }

    refreshCanvasMetrics();
    fire(host.ResizeAsync(cachedMetrics.physW, cachedMetrics.physH, cachedMetrics.dpr));
    requestAnimationFrame(() => {
      if (isDisabled()) return;
      refreshCanvasMetrics();
      fire(host.ResizeAsync(cachedMetrics.physW, cachedMetrics.physH, cachedMetrics.dpr));
    });
    fire(host.OnFullscreenChangedAsync(isFs));
  });

  document.addEventListener('pointerlockchange', () => {
    if (isDisabled()) return;
    if (document.pointerLockElement === canvas) {
      refreshCanvasMetrics();
      virtualPhysX = Number.isFinite(lastPhysX)
        ? Math.min(Math.max(lastPhysX, 0), cachedMetrics.physW)
        : cachedMetrics.physW * 0.5;
      virtualPhysY = Number.isFinite(lastPhysY)
        ? Math.min(Math.max(lastPhysY, 0), cachedMetrics.physH)
        : cachedMetrics.physH * 0.5;
    } else {
      lastPhysX = Number.NaN;
      lastPhysY = Number.NaN;
    }
  });

  const emitPointerPosition = (clientX: number, clientY: number) => {
    const { rect, dpr } = cachedMetrics;
    const physX = (clientX - rect.left) * dpr;
    const physY = (clientY - rect.top) * dpr;
    if (physX === lastPhysX && physY === lastPhysY) return;
    lastPhysX = physX;
    lastPhysY = physY;
    fire(host.OnPointerMoveAsync(physX, physY));
  };

  const emitPointerDelta = (movementX: number, movementY: number) => {
    if (movementX === 0 && movementY === 0) return;
    const { physW, physH, dpr } = cachedMetrics;
    if (!Number.isFinite(virtualPhysX) || !Number.isFinite(virtualPhysY)) {
      virtualPhysX = physW * 0.5;
      virtualPhysY = physH * 0.5;
    }
    virtualPhysX = Math.min(Math.max(virtualPhysX + movementX * dpr, 0), physW);
    virtualPhysY = Math.min(Math.max(virtualPhysY + movementY * dpr, 0), physH);
    lastPhysX = virtualPhysX;
    lastPhysY = virtualPhysY;
    fire(host.OnPointerMoveAsync(virtualPhysX, virtualPhysY));
  };

  if ('onpointerrawupdate' in window) {
    canvas.addEventListener('pointerrawupdate' as keyof HTMLElementEventMap, (ev) => {
      if (isDisabled()) return;
      const pe = ev as PointerEvent;
      if (document.pointerLockElement === canvas) {
        emitPointerDelta(pe.movementX || 0, pe.movementY || 0);
      } else {
        emitPointerPosition(pe.clientX, pe.clientY);
      }
    });
  } else {
    canvas.addEventListener('pointermove', (ev) => {
      if (isDisabled()) return;
      const locked = document.pointerLockElement === canvas;
      const coalesced = typeof ev.getCoalescedEvents === 'function' ? ev.getCoalescedEvents() : null;
      if (coalesced && coalesced.length > 0) {
        for (let i = 0; i < coalesced.length; i++) {
          if (locked) {
            emitPointerDelta(coalesced[i].movementX || 0, coalesced[i].movementY || 0);
          } else {
            emitPointerPosition(coalesced[i].clientX, coalesced[i].clientY);
          }
        }
      } else if (locked) {
        emitPointerDelta(ev.movementX || 0, ev.movementY || 0);
      } else {
        emitPointerPosition(ev.clientX, ev.clientY);
      }
    });
  }

  canvas.addEventListener('pointerdown', (ev) => {
    if (isDisabled()) return;
    initAudio();
    refreshCanvasMetrics();
    const active = document.activeElement as HTMLElement | null;
    if (active && active !== document.body && active !== canvas && typeof active.blur === 'function') {
      active.blur();
    }
    if (document.fullscreenElement) {
      lockEscapeKey();
      if (exclusiveCursorDesired && document.pointerLockElement !== canvas) {
        requestPointerLockRaw();
      }
    }
    fire(host.SyncModifiersAsync(ev.ctrlKey, ev.altKey, ev.shiftKey, ev.metaKey));
    if (document.pointerLockElement !== canvas) {
      emitPointerPosition(ev.clientX, ev.clientY);
    }
    fire(host.OnMouseButtonAsync(ev.button, true));
  });

  canvas.addEventListener('pointerup', (ev) => {
    if (isDisabled()) return;
    fire(host.OnMouseButtonAsync(ev.button, false));
  });

  canvas.addEventListener(
    'wheel',
    (ev) => {
      if (isDisabled()) return;
      ev.preventDefault();
      // osu.Framework expects notches (up = positive Y)
      const scale = ev.deltaMode === 1 ? 1.0 : 1.0 / 100.0;
      fire(host.OnWheelAsync(-ev.deltaX * scale, -ev.deltaY * scale, ev.deltaMode === 0));
    },
    { passive: false },
  );

  const pressedKeyIds = new Set<string>();
  const releaseAllKeys = () => {
    if (isDisabled()) return;
    pressedKeyIds.clear();
    fire(host.ReleaseAllKeysAsync());
  };

  window.addEventListener(
    'keydown',
    (ev) => {
      if (isDisabled()) return;
      initAudio();

      if (isEditableTarget(ev.target)) return;

      const code = ev.code || '';
      const key = ev.key || '';
      if (document.fullscreenElement && code !== 'Escape') {
        lockEscapeKey();
      }
      const isPasteShortcut =
        ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey && code === 'KeyV' && isTextInputActive();

      if (shouldPreventBrowserKey(ev, code, isPasteShortcut)) {
        ev.preventDefault();
      }

      if (!isPasteShortcut && !ev.repeat) {
        pressedKeyIds.add(code || key);
        fire(host.OnKeyEventAsync(code, key, true, ev.ctrlKey, ev.altKey, ev.shiftKey, ev.metaKey));
      } else if (isPasteShortcut) {
        fire(host.SyncModifiersAsync(ev.ctrlKey, ev.altKey, ev.shiftKey, ev.metaKey));
      }

      const isAltGr =
        (ev.ctrlKey && ev.altKey) ||
        (typeof ev.getModifierState === 'function' && ev.getModifierState('AltGraph'));
      if (!ev.metaKey && (!ev.ctrlKey || isAltGr) && (!ev.altKey || isAltGr) && key.length === 1) {
        fire(host.OnTextInputAsync(key));
      }
    },
    { capture: true },
  );

  window.addEventListener('paste', (ev) => {
    if (isDisabled()) return;
    if (isEditableTarget(ev.target) || !isTextInputActive()) return;
    const text = ev.clipboardData?.getData('text');
    if (text) {
      ev.preventDefault();
      fire(host.OnPasteAsync(text));
    }
  });

  window.addEventListener(
    'keyup',
    (ev) => {
      if (isDisabled()) return;
      const code = ev.code || '';
      const key = ev.key || '';
      if (document.fullscreenElement && code !== 'Escape') {
        lockEscapeKey();
      }
      const keyId = code || key;
      if (isEditableTarget(ev.target) && !pressedKeyIds.has(keyId)) return;

      if (
        !isEditableTarget(ev.target) &&
        (code === 'AltLeft' || code === 'AltRight' || code === 'Escape' || code === 'Tab')
      ) {
        ev.preventDefault();
      }

      pressedKeyIds.delete(keyId);
      fire(host.OnKeyEventAsync(code, key, false, ev.ctrlKey, ev.altKey, ev.shiftKey, ev.metaKey));
    },
    { capture: true },
  );

  const flushBeforeHideOrUnload = () => {
    if (isDisabled()) return;
    fire(host.FlushPersistenceAsync());
    void flushPersistence();
  };

  window.addEventListener('blur', () => {
    escapeKeyLocked = false;
    releaseAllKeys();
  });

  window.addEventListener('focus', () => {
    if (isDisabled()) return;
    if (document.fullscreenElement) {
      lockEscapeKey();
    }
  });

  document.addEventListener('visibilitychange', () => {
    if (isDisabled()) return;
    if (document.visibilityState === 'hidden') {
      escapeKeyLocked = false;
      releaseAllKeys();
      flushBeforeHideOrUnload();
    } else if (document.visibilityState === 'visible' && document.fullscreenElement) {
      lockEscapeKey();
    }
  });

  window.addEventListener('pagehide', () => {
    if (isDisabled()) return;
    releaseAllKeys();
    flushBeforeHideOrUnload();
  });

  window.addEventListener('beforeunload', (ev) => {
    if (isDisabled()) return;
    flushBeforeHideOrUnload();
    if (hasPendingPersistOps()) {
      ev.preventDefault();
      ev.returnValue = '';
    }
  });
}
