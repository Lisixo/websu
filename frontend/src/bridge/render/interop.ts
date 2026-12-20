import * as webgl from './webgl.ts';
import * as webgpu from './webgpu.ts';
import type { WasmMemoryView } from '../types.ts';

let activeBackend: 0 | 1 = 0;

const capsI32 = new Int32Array(4);
const capsU8 = new Uint8Array(capsI32.buffer);

export function initRenderer(backendKind: number, width: number, height: number): void {
  activeBackend = backendKind === 1 ? 1 : 0;
  if (activeBackend === 1) {
    webgpu.initWebGPUCanvas(width, height);
  } else {
    webgl.initWebGL(width, height);
  }
}

export function executeRenderCommands(cmdBytes: WasmMemoryView): void {
  if (activeBackend === 1) {
    webgpu.executeRenderCommands(cmdBytes);
  } else {
    webgl.executeRenderCommands(cmdBytes);
  }
}

export function queryCapabilities(outCapsBytes: WasmMemoryView | null | undefined): void {
  if (!outCapsBytes || outCapsBytes.byteLength < 16) {
    return;
  }

  capsI32[0] = activeBackend === 1 ? webgpu.getMaxTextureSize() : webgl.getMaxTextureSize();
  capsI32[1] = typeof createImageBitmap === 'function' ? 1 : 0;
  capsI32[2] = activeBackend;
  capsI32[3] = 0;
  outCapsBytes.set(capsU8);
}
