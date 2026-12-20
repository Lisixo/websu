import type {
  RenderCommandSink,
  RenderTextureBinding,
  RenderUboBinding,
  RenderVertexAttribute,
  WasmMemoryView,
} from '../types.ts';
import { drawVideoToScratchCanvas, getVideoElementForUpload, markVideoFrameUploaded } from '../video.ts';
import { decodeAndUploadImage } from './images.ts';
import { executeRenderCommandStream } from './protocol.ts';
import {
  compileGlsl450ToWgsl,
  ensureWebGPUShaderCompiler,
  FALLBACK_FS_WGSL,
  FALLBACK_VS_WGSL,
} from './webgpu-shaders.ts';

interface GpuShaderEntry {
  vsModule: GPUShaderModule;
  fsModule: GPUShaderModule;
  customUbos: RenderUboBinding[];
  textureBindings: RenderTextureBinding[];
  group1Layout: GPUBindGroupLayout;
  group2Layout: GPUBindGroupLayout;
  pipelineLayout: GPUPipelineLayout;
  singleTexBindGroupCache: Map<number, GPUBindGroup>;
  isFallback: boolean;
}

interface GpuTextureEntry {
  texture: GPUTexture;
  view: GPUTextureView;
  width: number;
  height: number;
  filteringMode: number;
  pixelFormat: number;
  gpuFormat: GPUTextureFormat;
}

interface GpuFrameBufferEntry {
  texId: number;
  width: number;
  height: number;
  withDepthStencil: boolean;
  depthTexture: GPUTexture | null;
  depthView: GPUTextureView | null;
}

const MAX_UBO_BINDING_SIZE = 2048;
const UNIFORM_ALIGN = 256;
const INITIAL_ARENA_BYTES = 2 * 1024 * 1024;
const MAX_INDEXED_QUADS = 16383;

let canvas: HTMLCanvasElement | null = null;
let gpuDevice: GPUDevice | null = null;
let gpuContext: GPUCanvasContext | null = null;
let presentationFormat: GPUTextureFormat = 'bgra8unorm';
let adapterLabel = 'Uninitialized';
let supportsR16Float = true;
let webgpuVideoScratchWarned = false;
const webgpuVideoSkipWarned = new Set<number>();

let linearSampler: GPUSampler | null = null;
let nearestSampler: GPUSampler | null = null;
let dummyTexture: GPUTexture | null = null;
let dummyTextureView: GPUTextureView | null = null;
let quadIndexBuffer: GPUBuffer | null = null;

let group0Layout: GPUBindGroupLayout | null = null;
let emptyGroupLayout: GPUBindGroupLayout | null = null;
let fallbackShaderEntry: GpuShaderEntry | null = null;

let backbufferDepthTexture: GPUTexture | null = null;
let backbufferDepthView: GPUTextureView | null = null;
let backbufferDepthW = 0;
let backbufferDepthH = 0;

const shaderEntries = new Map<number, GpuShaderEntry>();
const vertexLayouts = new Map<number, GPUVertexBufferLayout>();
const textures = new Map<number, GpuTextureEntry>();
const textureLifecycleGenerations = new Map<number, number>();
const textureRegionGenerations = new Map<number, Map<string, number>>();
const frameBuffers = new Map<number, GpuFrameBufferEntry>();
let nextUploadGen = 1;

function bumpTextureLifecycle(textureId: number): number {
  const gen = ++nextUploadGen;
  textureLifecycleGenerations.set(textureId, gen);
  textureRegionGenerations.delete(textureId);
  return gen;
}

function bumpTextureRegion(textureId: number, regionKey: string): number {
  let regions = textureRegionGenerations.get(textureId);
  if (!regions) {
    regions = new Map<string, number>();
    textureRegionGenerations.set(textureId, regions);
  }
  const gen = ++nextUploadGen;
  regions.set(regionKey, gen);
  return gen;
}

function clearTextureRegionIfCurrent(textureId: number, regionKey: string, expectedGen: number): void {
  const regions = textureRegionGenerations.get(textureId);
  if (!regions) return;
  if (regions.get(regionKey) === expectedGen) {
    regions.delete(regionKey);
    if (regions.size === 0) {
      textureRegionGenerations.delete(textureId);
    }
  }
}
const pipelines = new Map<string, GPURenderPipeline>();
const texBindGroupCache = new Map<string, GPUBindGroup>();
const sampledTexturesInEncoder = new Set<number>();

// Per-frame arenas
let vertexStaging = new Uint8Array(INITIAL_ARENA_BYTES);
let vertexArenaOffset = 0;
let vertexGpuBuffer: GPUBuffer | null = null;
let vertexGpuCapacity = 0;

let uniformStaging = new Uint8Array(INITIAL_ARENA_BYTES);
let uniformArenaOffset = 0;
let uniformGpuBuffer: GPUBuffer | null = null;
let uniformGpuCapacity = 0;
let uniformArenaGeneration = 0;

let globalUniformBindGroup: GPUBindGroup | null = null;
let globalUniformBindGroupGen = -1;
const customUboBindGroups = new Map<string, { generation: number; group: GPUBindGroup }>();

// Persistent latest uniform slices (for draws across frames before next upload)
const latestNamedUniforms = new Map<number, { buf: Uint8Array; len: number }>();
const frameNamedUniformOffsets = new Map<number, number>();
const emptyUniform256 = new Uint8Array(256);
let currentGlobalUniformOffset = -1;

// Preallocated dynamic offset arrays (avoid per-draw array allocations)
const globalOffsetArg: number[] = [0];
const customOffsetsPool: number[][] = [[], [0], [0, 0], [0, 0, 0], [0, 0, 0, 0]];
const tmpTexIds: number[] = [];

// Active frame / pass state
let activeShaderId = 0;
let activeFboId = 0;
const boundTextureIds = new Array<number>(8).fill(0);

let currentClearColor: GPUColorDict = { r: 0, g: 0, b: 0, a: 1 };
let currentClearDepth = 1.0;
let currentClearStencil = 0;
let pendingColorClear = false;
let pendingDepthClear = false;
let pendingStencilClear = false;

let lastViewport = { x: 0, y: 0, w: 1, h: 1 };
let lastScissor = { x: 0, y: 0, w: 1, h: 1 };
let scissorEnabled = false;

let blendState = {
  disabled: false,
  srcColor: 0x0302,
  dstColor: 0x0303,
  srcAlpha: 1,
  dstAlpha: 0x0303,
  rgbEq: 0x8006,
  alphaEq: 0x8006,
};
let cachedBlendKey = `${0x0302}:${0x0303}:1:${0x0303}:${0x8006}:${0x8006}`;
let colorWriteMask = GPUColorWrite.ALL;

let depthState = {
  depthTest: false,
  writeDepth: false,
  glFunc: 0x0201,
};
let cachedDepthKey = `0:0:${0x0201}`;

let stencilState = {
  stencilTest: false,
  glFunc: 0x0207,
  testValue: 0,
  mask: 0xff,
  failOp: 0x1e00,
  zFailOp: 0x1e00,
  passOp: 0x1e00,
};
let cachedStencilKey = 'off';

let pipelineDirty = true;
let lastPipeline: GPURenderPipeline | null = null;
let lastPipelineLayoutId = -1;
let lastPipelineTopology = -1;

let texBindDirty = true;
let lastResolvedTexGroup: GPUBindGroup | null = null;

let passPipeline: GPURenderPipeline | null = null;
let passGlobalGroup: GPUBindGroup | null = null;
let passGlobalOffset = -1;
let passCustomGroup: GPUBindGroup | null = null;
const passCustomOffsets: number[] = [];
let passCustomOffsetsLen = 0;
let passTexGroup: GPUBindGroup | null = null;
let passStencilRef = -1;
let passIndexBufferBound = false;

let frameEncoder: GPUCommandEncoder | null = null;
let activePass: GPURenderPassEncoder | null = null;
let currentSwapchainView: GPUTextureView | null = null;
let hasDrawsInCurrentEncoder = false;
const deferredDestroyResources: Array<GPUTexture | GPUBuffer> = [];

function destroyGpuResource(resource: GPUTexture | GPUBuffer | null | undefined): void {
  if (!resource) return;
  if (frameEncoder) {
    deferredDestroyResources.push(resource);
  } else {
    resource.destroy();
  }
}

function flushDeferredDestroys(): void {
  if (deferredDestroyResources.length === 0) return;
  for (let i = 0; i < deferredDestroyResources.length; i++) {
    deferredDestroyResources[i].destroy();
  }
  deferredDestroyResources.length = 0;
}

const DEFAULT_VERTEX_LAYOUT: GPUVertexBufferLayout = {
  arrayStride: 60,
  stepMode: 'vertex',
  attributes: [
    { shaderLocation: 0, offset: 0, format: 'float32x2' },
    { shaderLocation: 1, offset: 8, format: 'float32x4' },
    { shaderLocation: 2, offset: 24, format: 'float32x2' },
    { shaderLocation: 3, offset: 32, format: 'float32x4' },
    { shaderLocation: 4, offset: 48, format: 'float32x2' },
    { shaderLocation: 5, offset: 56, format: 'float32' },
  ],
};

function alignUp(value: number, alignment: number): number {
  return (value + alignment - 1) & ~(alignment - 1);
}

export function isWebGPUSupported(): boolean {
  return typeof navigator !== 'undefined' && 'gpu' in navigator && Boolean(navigator.gpu);
}

export function getRendererName(): string {
  return adapterLabel;
}

export function getMaxTextureSize(): number {
  return gpuDevice ? gpuDevice.limits.maxTextureDimension2D || 4096 : 4096;
}

function buildFallbackShaderEntry(device: GPUDevice): GpuShaderEntry {
  const vsModule = device.createShaderModule({ label: 'FallbackVS', code: FALLBACK_VS_WGSL });
  const fsModule = device.createShaderModule({ label: 'FallbackFS', code: FALLBACK_FS_WGSL });
  const g2 = device.createBindGroupLayout({
    label: 'FallbackTexGroupLayout',
    entries: [
      { binding: 0, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: 'float' } },
      { binding: 1, visibility: GPUShaderStage.FRAGMENT, sampler: { type: 'filtering' } },
    ],
  });
  const pipelineLayout = device.createPipelineLayout({
    bindGroupLayouts: [group0Layout!, emptyGroupLayout!, g2],
  });
  return {
    vsModule,
    fsModule,
    customUbos: [],
    textureBindings: [{ uniformName: 'm_Texture', unit: 0 }],
    group1Layout: emptyGroupLayout!,
    group2Layout: g2,
    pipelineLayout,
    singleTexBindGroupCache: new Map(),
    isFallback: true,
  };
}

function ensureBackbufferDepth(width: number, height: number): void {
  if (!gpuDevice) return;
  const w = Math.max(1, width);
  const h = Math.max(1, height);
  if (backbufferDepthTexture && backbufferDepthW === w && backbufferDepthH === h) {
    return;
  }
  destroyGpuResource(backbufferDepthTexture);
  backbufferDepthTexture = gpuDevice.createTexture({
    label: 'BackbufferDepthStencil',
    size: [w, h],
    format: 'depth24plus-stencil8',
    usage: GPUTextureUsage.RENDER_ATTACHMENT,
  });
  backbufferDepthView = backbufferDepthTexture.createView();
  backbufferDepthW = w;
  backbufferDepthH = h;
}

export async function initWebGPU(canvasEl: HTMLCanvasElement, width: number, height: number): Promise<boolean> {
  if (!isWebGPUSupported()) return false;

  try {
    const adapter = await navigator.gpu.requestAdapter({ powerPreference: 'high-performance' });
    if (!adapter) return false;

    const device = await adapter.requestDevice();
    const ctx = canvasEl.getContext('webgpu');
    if (!ctx) {
      device.destroy();
      return false;
    }

    await ensureWebGPUShaderCompiler();

    canvas = canvasEl;
    gpuDevice = device;
    gpuContext = ctx;
    presentationFormat = navigator.gpu.getPreferredCanvasFormat();

    const info = adapter.info;
    const descParts = [info?.vendor, info?.architecture, info?.description].filter(Boolean);
    adapterLabel = descParts.length > 0 ? descParts.join(' ') : 'WebGPU Adapter';

    device.lost.then((lostInfo) => {
      console.error(`[WebGPU] Device lost (${lostInfo.reason}): ${lostInfo.message}`);
    });

    supportsR16Float = true;

    linearSampler = device.createSampler({
      magFilter: 'linear',
      minFilter: 'linear',
      addressModeU: 'clamp-to-edge',
      addressModeV: 'clamp-to-edge',
    });

    nearestSampler = device.createSampler({
      magFilter: 'nearest',
      minFilter: 'nearest',
      addressModeU: 'clamp-to-edge',
      addressModeV: 'clamp-to-edge',
    });

    dummyTexture = device.createTexture({
      label: 'Dummy1x1',
      size: [1, 1],
      format: 'rgba8unorm',
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
    });
    device.queue.writeTexture(
      { texture: dummyTexture },
      new Uint8Array([0, 0, 0, 0]),
      { bytesPerRow: 4 },
      { width: 1, height: 1 },
    );
    dummyTextureView = dummyTexture.createView();

    group0Layout = device.createBindGroupLayout({
      label: 'GlobalUniformsLayout',
      entries: [
        {
          binding: 0,
          visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
          buffer: { type: 'uniform', hasDynamicOffset: true, minBindingSize: 0 },
        },
      ],
    });
    emptyGroupLayout = device.createBindGroupLayout({ label: 'EmptyGroupLayout', entries: [] });
    fallbackShaderEntry = buildFallbackShaderEntry(device);

    const quadIndices = new Uint16Array(MAX_INDEXED_QUADS * 6);
    for (let q = 0; q < MAX_INDEXED_QUADS; q++) {
      const v = q * 4;
      const i = q * 6;
      quadIndices[i] = v;
      quadIndices[i + 1] = v + 1;
      quadIndices[i + 2] = v + 3;
      quadIndices[i + 3] = v + 2;
      quadIndices[i + 4] = v + 3;
      quadIndices[i + 5] = v + 1;
    }
    quadIndexBuffer?.destroy();
    quadIndexBuffer = device.createBuffer({
      label: 'SharedQuadIndexBuffer',
      size: quadIndices.byteLength,
      usage: GPUBufferUsage.INDEX | GPUBufferUsage.COPY_DST,
    });
    device.queue.writeBuffer(quadIndexBuffer, 0, quadIndices);

    shaderEntries.clear();
    vertexLayouts.clear();
    textures.clear();
    frameBuffers.clear();
    pipelines.clear();
    texBindGroupCache.clear();
    customUboBindGroups.clear();
    sampledTexturesInEncoder.clear();
    flushDeferredDestroys();
    ensureVertexGpuBuffer(INITIAL_ARENA_BYTES);
    ensureUniformGpuBuffer(INITIAL_ARENA_BYTES);

    initWebGPUCanvas(width, height);
    return true;
  } catch (err) {
    console.warn('[WebGPU] Initialization failed, falling back to WebGL2:', err);
    return false;
  }
}

export function initWebGPUCanvas(width: number, height: number): void {
  if (!canvas || !gpuDevice || !gpuContext) return;
  resizeSurface(width, height);
}

function resizeSurface(width: number, height: number): void {
  if (!canvas || !gpuDevice || !gpuContext) return;
  const newW = Math.max(320, width);
  const newH = Math.max(240, height);
  if (canvas.width !== newW || canvas.height !== newH) {
    endActivePass();
    currentSwapchainView = null;
    canvas.width = newW;
    canvas.height = newH;
    gpuContext.configure({
      device: gpuDevice,
      format: presentationFormat,
      alphaMode: 'opaque',
    });
    ensureBackbufferDepth(newW, newH);
  } else if (!backbufferDepthTexture) {
    gpuContext.configure({
      device: gpuDevice,
      format: presentationFormat,
      alphaMode: 'opaque',
    });
    ensureBackbufferDepth(newW, newH);
  }

  if (activeFboId === 0) {
    lastViewport = { x: 0, y: 0, w: canvas.width, h: canvas.height };
  }
}

function getTargetDimensions(): { w: number; h: number } {
  if (activeFboId === 0) {
    return { w: canvas ? canvas.width : 1, h: canvas ? canvas.height : 1 };
  }
  const fbo = frameBuffers.get(activeFboId);
  return fbo ? { w: fbo.width, h: fbo.height } : { w: 1, h: 1 };
}

function resetPassBoundState(): void {
  passPipeline = null;
  passGlobalGroup = null;
  passGlobalOffset = -1;
  passCustomGroup = null;
  passCustomOffsetsLen = 0;
  passTexGroup = null;
  passStencilRef = -1;
  passIndexBufferBound = false;
}

function endActivePass(): void {
  if (activePass) {
    activePass.end();
    activePass = null;
  }
  resetPassBoundState();
}

function flushPendingClear(): void {
  if (pendingColorClear || pendingDepthClear || pendingStencilClear) {
    ensureRenderPass();
    endActivePass();
  }
}

function ensureVertexGpuBuffer(neededBytes: number): void {
  if (!gpuDevice) return;
  const target = Math.max(INITIAL_ARENA_BYTES, neededBytes);
  if (vertexGpuBuffer && vertexGpuCapacity >= target) return;
  let newCap = Math.max(INITIAL_ARENA_BYTES, vertexGpuCapacity || INITIAL_ARENA_BYTES);
  while (newCap < target) newCap *= 2;
  destroyGpuResource(vertexGpuBuffer);
  vertexGpuBuffer = gpuDevice.createBuffer({
    label: 'VertexArena',
    size: newCap,
    usage: GPUBufferUsage.VERTEX | GPUBufferUsage.COPY_DST,
  });
  vertexGpuCapacity = newCap;
}

function ensureUniformGpuBuffer(neededBytes: number): void {
  if (!gpuDevice) return;
  const target = Math.max(INITIAL_ARENA_BYTES, neededBytes + MAX_UBO_BINDING_SIZE);
  if (uniformGpuBuffer && uniformGpuCapacity >= target) return;
  let newCap = Math.max(INITIAL_ARENA_BYTES, uniformGpuCapacity || INITIAL_ARENA_BYTES);
  while (newCap < target) newCap *= 2;
  destroyGpuResource(uniformGpuBuffer);
  uniformGpuBuffer = gpuDevice.createBuffer({
    label: 'UniformArena',
    size: newCap,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });
  uniformGpuCapacity = newCap;
  uniformArenaGeneration++;
}

function flushEncoderMidFrame(): void {
  if (!gpuDevice || !frameEncoder) return;
  endActivePass();

  if (vertexArenaOffset > 0) {
    ensureVertexGpuBuffer(vertexArenaOffset);
    gpuDevice.queue.writeBuffer(vertexGpuBuffer!, 0, vertexStaging, 0, vertexArenaOffset);
  }
  if (uniformArenaOffset > 0) {
    ensureUniformGpuBuffer(uniformArenaOffset);
    gpuDevice.queue.writeBuffer(uniformGpuBuffer!, 0, uniformStaging, 0, uniformArenaOffset);
  }

  gpuDevice.queue.submit([frameEncoder.finish()]);
  flushDeferredDestroys();
  frameEncoder = gpuDevice.createCommandEncoder();
  vertexArenaOffset = 0;
  uniformArenaOffset = 0;
  frameNamedUniformOffsets.clear();
  currentGlobalUniformOffset = -1;
  hasDrawsInCurrentEncoder = false;
  sampledTexturesInEncoder.clear();
  texBindDirty = true;
}

function stageUniformSlice(slice: Uint8Array): number {
  const padded = Math.max(UNIFORM_ALIGN, alignUp(slice.byteLength, UNIFORM_ALIGN));
  if (hasDrawsInCurrentEncoder && uniformArenaOffset + padded + MAX_UBO_BINDING_SIZE > uniformGpuCapacity) {
    flushEncoderMidFrame();
  }
  const needed = uniformArenaOffset + padded + MAX_UBO_BINDING_SIZE;
  if (needed > uniformStaging.byteLength) {
    let newCap = uniformStaging.byteLength;
    while (newCap < needed) newCap *= 2;
    const next = new Uint8Array(newCap);
    next.set(uniformStaging.subarray(0, uniformArenaOffset));
    uniformStaging = next;
  }

  const offset = uniformArenaOffset;
  uniformStaging.set(slice, offset);
  if (slice.byteLength < padded) {
    uniformStaging.fill(0, offset + slice.byteLength, offset + padded);
  }
  uniformArenaOffset += padded;
  return offset;
}

function stageVertexSlice(slice: Uint8Array): number {
  const alignedSize = alignUp(slice.byteLength, 4);
  if (hasDrawsInCurrentEncoder && vertexArenaOffset + alignedSize > vertexGpuCapacity) {
    flushEncoderMidFrame();
  }
  const needed = vertexArenaOffset + alignedSize;
  if (needed > vertexStaging.byteLength) {
    let newCap = vertexStaging.byteLength;
    while (newCap < needed) newCap *= 2;
    const next = new Uint8Array(newCap);
    next.set(vertexStaging.subarray(0, vertexArenaOffset));
    vertexStaging = next;
  }

  const offset = vertexArenaOffset;
  vertexStaging.set(slice, offset);
  vertexArenaOffset += alignedSize;
  return offset;
}

function ensureRenderPass(): GPURenderPassEncoder | null {
  if (activePass) return activePass;
  if (!gpuDevice || !frameEncoder || !gpuContext) return null;

  let colorView: GPUTextureView;
  let depthView: GPUTextureView | null = null;
  let targetW = 1;
  let targetH = 1;

  if (activeFboId === 0) {
    if (!currentSwapchainView) {
      currentSwapchainView = gpuContext.getCurrentTexture().createView();
    }
    colorView = currentSwapchainView;
    targetW = canvas ? canvas.width : 1;
    targetH = canvas ? canvas.height : 1;
    ensureBackbufferDepth(targetW, targetH);
    depthView = backbufferDepthView;
  } else {
    const fbo = frameBuffers.get(activeFboId);
    const tex = fbo ? textures.get(fbo.texId) : undefined;
    if (!fbo || !tex) return null;
    colorView = tex.view;
    targetW = fbo.width;
    targetH = fbo.height;
    depthView = fbo.withDepthStencil ? fbo.depthView : null;
  }

  const desc: GPURenderPassDescriptor = {
    colorAttachments: [
      {
        view: colorView,
        clearValue: currentClearColor,
        loadOp: pendingColorClear ? 'clear' : 'load',
        storeOp: 'store',
      },
    ],
  };

  if (depthView) {
    desc.depthStencilAttachment = {
      view: depthView,
      depthClearValue: Math.min(1, Math.max(0, currentClearDepth)),
      depthLoadOp: pendingDepthClear ? 'clear' : 'load',
      depthStoreOp: 'store',
      stencilClearValue: currentClearStencil >>> 0,
      stencilLoadOp: pendingStencilClear ? 'clear' : 'load',
      stencilStoreOp: 'store',
    };
  }

  pendingColorClear = false;
  pendingDepthClear = false;
  pendingStencilClear = false;

  activePass = frameEncoder.beginRenderPass(desc);
  resetPassBoundState();
  applyViewportAndScissorToPass(activePass, targetW, targetH);
  texBindDirty = true;
  return activePass;
}

function applyViewportAndScissorToPass(pass: GPURenderPassEncoder, targetW: number, targetH: number): void {
  const vx = Math.max(0, Math.min(lastViewport.x, targetW - 1));
  const vy = Math.max(0, Math.min(lastViewport.y, targetH - 1));
  const vw = Math.max(1, Math.min(lastViewport.w, targetW - vx));
  const vh = Math.max(1, Math.min(lastViewport.h, targetH - vy));
  pass.setViewport(vx, vy, vw, vh, 0, 1);

  if (scissorEnabled) {
    const sx = Math.max(0, Math.min(lastScissor.x, targetW));
    const sy = Math.max(0, Math.min(lastScissor.y, targetH));
    const sw = Math.max(0, Math.min(lastScissor.w, targetW - sx));
    const sh = Math.max(0, Math.min(lastScissor.h, targetH - sy));
    pass.setScissorRect(sx, sy, sw, sh);
  } else {
    pass.setScissorRect(0, 0, targetW, targetH);
  }
}

function mapBlendFactor(glFactor: number): GPUBlendFactor {
  switch (glFactor) {
    case 0:
      return 'zero';
    case 1:
      return 'one';
    case 0x0300:
      return 'src';
    case 0x0301:
      return 'one-minus-src';
    case 0x0302:
      return 'src-alpha';
    case 0x0303:
      return 'one-minus-src-alpha';
    case 0x0304:
      return 'dst-alpha';
    case 0x0305:
      return 'one-minus-dst-alpha';
    case 0x0306:
      return 'dst';
    case 0x0307:
      return 'one-minus-dst';
    case 0x0308:
      return 'src-alpha-saturated';
    case 0x8001:
    case 0x8003:
      return 'constant';
    case 0x8002:
    case 0x8004:
      return 'one-minus-constant';
    default:
      return 'one';
  }
}

function mapBlendOp(glEq: number): GPUBlendOperation {
  switch (glEq) {
    case 0x800a:
      return 'subtract';
    case 0x800b:
      return 'reverse-subtract';
    case 0x8007:
      return 'min';
    case 0x8008:
      return 'max';
    default:
      return 'add';
  }
}

function mapCompareFunc(glFunc: number): GPUCompareFunction {
  switch (glFunc) {
    case 0x0200:
      return 'never';
    case 0x0201:
      return 'less';
    case 0x0202:
      return 'equal';
    case 0x0203:
      return 'less-equal';
    case 0x0204:
      return 'greater';
    case 0x0205:
      return 'not-equal';
    case 0x0206:
      return 'greater-equal';
    case 0x0207:
      return 'always';
    default:
      return 'less';
  }
}

function mapStencilOp(glOp: number): GPUStencilOperation {
  switch (glOp) {
    case 0:
      return 'zero';
    case 0x150a:
      return 'invert';
    case 0x1e00:
      return 'keep';
    case 0x1e01:
      return 'replace';
    case 0x1e02:
      return 'increment-clamp';
    case 0x1e03:
      return 'decrement-clamp';
    case 0x8507:
      return 'increment-wrap';
    case 0x8508:
      return 'decrement-wrap';
    default:
      return 'keep';
  }
}

function mapTopology(topology: number): GPUPrimitiveTopology {
  switch (topology) {
    case 0:
      return 'point-list';
    case 1:
      return 'line-list';
    case 2:
      return 'line-strip';
    case 4:
      return 'triangle-strip';
    default:
      return 'triangle-list';
  }
}

function mapVertexFormat(glType: number, count: number, normalized: boolean): GPUVertexFormat {
  if (glType === 0x1406) {
    if (count === 1) return 'float32';
    if (count === 2) return 'float32x2';
    if (count === 3) return 'float32x3';
    return 'float32x4';
  }
  if (glType === 0x1401) {
    if (count <= 2) return normalized ? 'unorm8x2' : 'uint8x2';
    return normalized ? 'unorm8x4' : 'uint8x4';
  }
  if (glType === 0x1400) {
    if (count <= 2) return normalized ? 'snorm8x2' : 'sint8x2';
    return normalized ? 'snorm8x4' : 'sint8x4';
  }
  if (glType === 0x1403) {
    if (count <= 2) return normalized ? 'unorm16x2' : 'uint16x2';
    return normalized ? 'unorm16x4' : 'uint16x4';
  }
  if (glType === 0x1402) {
    if (count <= 2) return normalized ? 'snorm16x2' : 'sint16x2';
    return normalized ? 'snorm16x4' : 'sint16x4';
  }
  if (glType === 0x1404) {
    if (count === 1) return 'sint32';
    if (count === 2) return 'sint32x2';
    if (count === 3) return 'sint32x3';
    return 'sint32x4';
  }
  if (glType === 0x1405) {
    if (count === 1) return 'uint32';
    if (count === 2) return 'uint32x2';
    if (count === 3) return 'uint32x3';
    return 'uint32x4';
  }
  if (glType === 0x140b) {
    return count <= 2 ? 'float16x2' : 'float16x4';
  }
  return 'float32x4';
}

function getActiveTargetFormatInfo(): { colorFormat: GPUTextureFormat; hasDepthStencil: boolean } {
  if (activeFboId === 0) {
    return { colorFormat: presentationFormat, hasDepthStencil: true };
  }
  const fbo = frameBuffers.get(activeFboId);
  if (!fbo) {
    return { colorFormat: presentationFormat, hasDepthStencil: true };
  }
  const tex = textures.get(fbo.texId);
  return {
    colorFormat: tex ? tex.gpuFormat : 'rgba8unorm',
    hasDepthStencil: fbo.withDepthStencil,
  };
}

function getOrCreatePipeline(shaderId: number, shader: GpuShaderEntry, layoutId: number, topology: number): GPURenderPipeline {
  if (!pipelineDirty && lastPipeline && lastPipelineLayoutId === layoutId && lastPipelineTopology === topology) {
    return lastPipeline;
  }

  const { colorFormat, hasDepthStencil } = getActiveTargetFormatInfo();
  const gpuTopology = mapTopology(topology);
  const key = `${shaderId}|${shader.isFallback ? 1 : 0}|${layoutId}|${gpuTopology}|${cachedBlendKey}|${colorWriteMask}|${cachedDepthKey}|${cachedStencilKey}|${colorFormat}|${hasDepthStencil ? 1 : 0}`;
  let pipeline = pipelines.get(key);
  if (!pipeline) {
    const vertexLayout = vertexLayouts.get(layoutId) || DEFAULT_VERTEX_LAYOUT;

    const colorOp = mapBlendOp(blendState.rgbEq);
    const alphaOp = mapBlendOp(blendState.alphaEq);
    const isColorMinMax = colorOp === 'min' || colorOp === 'max';
    const isAlphaMinMax = alphaOp === 'min' || alphaOp === 'max';

    const blend: GPUBlendState | undefined = blendState.disabled
      ? undefined
      : {
          color: {
            srcFactor: isColorMinMax ? 'one' : mapBlendFactor(blendState.srcColor),
            dstFactor: isColorMinMax ? 'one' : mapBlendFactor(blendState.dstColor),
            operation: colorOp,
          },
          alpha: {
            srcFactor: isAlphaMinMax ? 'one' : mapBlendFactor(blendState.srcAlpha),
            dstFactor: isAlphaMinMax ? 'one' : mapBlendFactor(blendState.dstAlpha),
            operation: alphaOp,
          },
        };

    const stencilFace: GPUStencilFaceState = stencilState.stencilTest
      ? {
          compare: mapCompareFunc(stencilState.glFunc),
          failOp: mapStencilOp(stencilState.failOp),
          depthFailOp: mapStencilOp(stencilState.zFailOp),
          passOp: mapStencilOp(stencilState.passOp),
        }
      : { compare: 'always', failOp: 'keep', depthFailOp: 'keep', passOp: 'keep' };

    pipeline = gpuDevice!.createRenderPipeline({
      layout: shader.pipelineLayout,
      vertex: {
        module: shader.vsModule,
        entryPoint: 'main',
        buffers: [vertexLayout],
      },
      fragment: {
        module: shader.fsModule,
        entryPoint: 'main',
        targets: [
          {
            format: colorFormat,
            blend,
            writeMask: colorWriteMask,
          },
        ],
      },
      primitive: {
        topology: gpuTopology,
        cullMode: 'none',
      },
      depthStencil: hasDepthStencil
        ? {
            format: 'depth24plus-stencil8',
            depthWriteEnabled: depthState.depthTest && depthState.writeDepth,
            depthCompare: depthState.depthTest ? mapCompareFunc(depthState.glFunc) : 'always',
            stencilReadMask: stencilState.mask >>> 0,
            stencilWriteMask: stencilState.stencilTest ? 0xff : 0x00,
            stencilFront: stencilFace,
            stencilBack: stencilFace,
          }
        : undefined,
    });

    pipelines.set(key, pipeline);
  }

  pipelineDirty = false;
  lastPipeline = pipeline;
  lastPipelineLayoutId = layoutId;
  lastPipelineTopology = topology;
  return pipeline;
}

function getGlobalUniformBindGroup(): GPUBindGroup {
  if (!globalUniformBindGroup || globalUniformBindGroupGen !== uniformArenaGeneration) {
    globalUniformBindGroup = gpuDevice!.createBindGroup({
      layout: group0Layout!,
      entries: [
        {
          binding: 0,
          resource: {
            buffer: uniformGpuBuffer!,
            offset: 0,
            size: MAX_UBO_BINDING_SIZE,
          },
        },
      ],
    });
    globalUniformBindGroupGen = uniformArenaGeneration;
  }
  return globalUniformBindGroup;
}

function getCustomUboBindGroup(shaderId: number, shader: GpuShaderEntry): GPUBindGroup {
  const key = `${shaderId}:${shader.isFallback ? 'fb' : 'ok'}`;
  const cached = customUboBindGroups.get(key);
  if (cached && cached.generation === uniformArenaGeneration) {
    return cached.group;
  }
  const entries: GPUBindGroupEntry[] = shader.customUbos.map((_, idx) => ({
    binding: idx,
    resource: {
      buffer: uniformGpuBuffer!,
      offset: 0,
      size: MAX_UBO_BINDING_SIZE,
    },
  }));
  const group = gpuDevice!.createBindGroup({
    layout: shader.group1Layout,
    entries,
  });
  customUboBindGroups.set(key, { generation: uniformArenaGeneration, group });
  return group;
}

function getTextureBindGroup(shaderId: number, shader: GpuShaderEntry): GPUBindGroup {
  if (!texBindDirty && lastResolvedTexGroup) {
    return lastResolvedTexGroup;
  }

  const fboEntry = activeFboId !== 0 ? frameBuffers.get(activeFboId) : undefined;
  const fboTexId = fboEntry ? fboEntry.texId : 0;

  if (shader.textureBindings.length === 1) {
    const unit = shader.textureBindings[0].unit;
    const rawTexId = unit >= 0 && unit < boundTextureIds.length ? boundTextureIds[unit] : 0;
    const safeTexId = fboTexId !== 0 && rawTexId === fboTexId ? 0 : rawTexId;
    const texEntry = safeTexId > 0 ? textures.get(safeTexId) : undefined;
    const effectiveTexId = texEntry ? safeTexId : 0;
    if (effectiveTexId > 0) {
      sampledTexturesInEncoder.add(effectiveTexId);
    }

    let group = shader.singleTexBindGroupCache.get(effectiveTexId);
    if (!group) {
      const view = texEntry ? texEntry.view : dummyTextureView!;
      const sampler = texEntry && texEntry.filteringMode === 1 ? nearestSampler! : linearSampler!;
      group = gpuDevice!.createBindGroup({
        layout: shader.group2Layout,
        entries: [
          { binding: unit * 2, resource: view },
          { binding: unit * 2 + 1, resource: sampler },
        ],
      });
      shader.singleTexBindGroupCache.set(effectiveTexId, group);
    }

    texBindDirty = false;
    lastResolvedTexGroup = group;
    return group;
  }

  tmpTexIds.length = 0;
  for (let i = 0; i < shader.textureBindings.length; i++) {
    const unit = shader.textureBindings[i].unit;
    const rawTexId = unit >= 0 && unit < boundTextureIds.length ? boundTextureIds[unit] : 0;
    const safeTexId = fboTexId !== 0 && rawTexId === fboTexId ? 0 : rawTexId;
    const texEntry = safeTexId > 0 ? textures.get(safeTexId) : undefined;
    const effectiveTexId = texEntry ? safeTexId : 0;
    if (effectiveTexId > 0) {
      sampledTexturesInEncoder.add(effectiveTexId);
    }
    tmpTexIds.push(effectiveTexId);
  }

  const key = `${shaderId}:${shader.isFallback ? 1 : 0}:${tmpTexIds.join(',')}`;
  let group = texBindGroupCache.get(key);
  if (!group) {
    const entries: GPUBindGroupEntry[] = [];
    for (let i = 0; i < shader.textureBindings.length; i++) {
      const unit = shader.textureBindings[i].unit;
      const effectiveTexId = tmpTexIds[i];
      const texEntry = effectiveTexId > 0 ? textures.get(effectiveTexId) : undefined;
      const view = texEntry ? texEntry.view : dummyTextureView!;
      const sampler = texEntry && texEntry.filteringMode === 1 ? nearestSampler! : linearSampler!;
      entries.push({ binding: unit * 2, resource: view });
      entries.push({ binding: unit * 2 + 1, resource: sampler });
    }
    group = gpuDevice!.createBindGroup({
      layout: shader.group2Layout,
      entries,
    });
    texBindGroupCache.set(key, group);
  }

  texBindDirty = false;
  lastResolvedTexGroup = group;
  return group;
}

function invalidateTextureBindGroupCache(texId: number): void {
  fallbackShaderEntry?.singleTexBindGroupCache.delete(texId);
  for (const s of shaderEntries.values()) {
    s.singleTexBindGroupCache.delete(texId);
  }
  const texIdStr = String(texId);
  for (const k of Array.from(texBindGroupCache.keys())) {
    const lastColon = k.lastIndexOf(':');
    if (lastColon >= 0) {
      const ids = k.slice(lastColon + 1).split(',');
      if (ids.includes(texIdStr)) {
        texBindGroupCache.delete(k);
      }
    }
  }
  texBindDirty = true;
}

function resolveGpuTextureFormat(pixelFormat: number): GPUTextureFormat {
  if (pixelFormat === 1) {
    return supportsR16Float ? 'r16float' : 'r8unorm';
  }
  if (pixelFormat === 2) {
    return 'r8unorm';
  }
  return 'rgba8unorm';
}

function createTextureWithId(id: number, width: number, height: number, filteringMode: number, pixelFormat = 0): void {
  if (!gpuDevice || id <= 0) return;
  destroyGpuResource(textures.get(id)?.texture);
  invalidateTextureBindGroupCache(id);
  bumpTextureLifecycle(id);

  const w = Math.max(1, width);
  const h = Math.max(1, height);
  const gpuFormat = resolveGpuTextureFormat(pixelFormat);
  const texture = gpuDevice.createTexture({
    label: `Tex_${id}`,
    size: [w, h],
    format: gpuFormat,
    usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST | GPUTextureUsage.RENDER_ATTACHMENT,
  });
  textures.set(id, {
    texture,
    view: texture.createView(),
    width: w,
    height: h,
    filteringMode,
    pixelFormat,
    gpuFormat,
  });
}

function resizeTexture(textureId: number, width: number, height: number): void {
  if (!gpuDevice) return;
  const old = textures.get(textureId);
  if (!old) return;
  createTextureWithId(textureId, width, height, old.filteringMode, old.pixelFormat);
}

function uploadTextureSlice(textureId: number, x: number, y: number, width: number, height: number, rgbaSlice: Uint8Array): void {
  if (!gpuDevice) return;
  const tex = textures.get(textureId);
  if (!tex) return;
  const isFullOverwrite = x === 0 && y === 0 && width >= tex.width && height >= tex.height;
  if (isFullOverwrite) {
    bumpTextureLifecycle(textureId);
  } else {
    bumpTextureRegion(textureId, `${x}:${y}:${width}:${height}`);
  }
  const bytesPerPixel = tex.pixelFormat === 2 ? 1 : 4;
  const expectedBytes = width * height * bytesPerPixel;
  if (rgbaSlice.byteLength < expectedBytes) {
    console.warn(`[WebGPU uploadTexture] buffer too small: got ${rgbaSlice.byteLength}, expected ${expectedBytes}`);
    return;
  }

  if (hasDrawsInCurrentEncoder && sampledTexturesInEncoder.has(textureId)) {
    flushEncoderMidFrame();
  }

  const slice = rgbaSlice.byteLength === expectedBytes ? rgbaSlice : rgbaSlice.subarray(0, expectedBytes);
  gpuDevice.queue.writeTexture(
    { texture: tex.texture, origin: { x, y, z: 0 } },
    slice as Uint8Array<ArrayBuffer>,
    { bytesPerRow: width * bytesPerPixel, rowsPerImage: height },
    { width, height, depthOrArrayLayers: 1 },
  );
}

function uploadEncodedTextureSlice(
  textureId: number,
  x: number,
  y: number,
  width: number,
  height: number,
  mimeId: number,
  encodedSlice: Uint8Array,
): void {
  if (!gpuDevice || encodedSlice.byteLength === 0 || x < 0 || y < 0) return;
  const targetEntry = textures.get(textureId);
  if (!targetEntry) return;

  const isFullOverwrite =
    x === 0 &&
    y === 0 &&
    (width <= 0 || width >= targetEntry.width) &&
    (height <= 0 || height >= targetEntry.height);

  let expectedLifecycleGen: number;
  let regionKey: string | null = null;
  let expectedRegionGen = 0;

  if (isFullOverwrite) {
    expectedLifecycleGen = bumpTextureLifecycle(textureId);
  } else {
    expectedLifecycleGen = textureLifecycleGenerations.get(textureId) ?? 0;
    regionKey = `${x}:${y}:${width}:${height}`;
    expectedRegionGen = bumpTextureRegion(textureId, regionKey);
  }

  decodeAndUploadImage(
    encodedSlice,
    mimeId,
    (bitmap) => {
      if (!gpuDevice) return;
      if (textures.get(textureId) !== targetEntry) return;
      if (textureLifecycleGenerations.get(textureId) !== expectedLifecycleGen) return;
      if (regionKey !== null) {
        if (textureRegionGenerations.get(textureId)?.get(regionKey) !== expectedRegionGen) return;
        clearTextureRegionIfCurrent(textureId, regionKey, expectedRegionGen);
      }

      const maxW = Math.max(0, targetEntry.width - x);
      const maxH = Math.max(0, targetEntry.height - y);
      const reqW = width > 0 ? width : bitmap.width;
      const reqH = height > 0 ? height : bitmap.height;
      const uploadW = Math.min(bitmap.width, reqW, maxW);
      const uploadH = Math.min(bitmap.height, reqH, maxH);
      if (uploadW <= 0 || uploadH <= 0) return;

      if (hasDrawsInCurrentEncoder && sampledTexturesInEncoder.has(textureId)) {
        flushEncoderMidFrame();
      }

      gpuDevice.queue.copyExternalImageToTexture(
        { source: bitmap, flipY: false },
        { texture: targetEntry.texture, origin: { x, y, z: 0 }, premultipliedAlpha: false },
        { width: uploadW, height: uploadH },
      );
    },
    'WebGPU',
    textureId,
  );
}

function uploadVideoTextureFrame(textureId: number, videoId: number): void {
  if (!gpuDevice) return;
  let targetEntry = textures.get(textureId);
  if (!targetEntry) {
    if (!webgpuVideoSkipWarned.has(videoId)) {
      webgpuVideoSkipWarned.add(videoId);
      console.warn(`[OsuWasm.Video] WebGPU upload skipped for tex=${textureId} video=${videoId}: missing GPU texture.`);
    }
    return;
  }

  const videoEl = getVideoElementForUpload(videoId);
  if (!videoEl) {
    if (!webgpuVideoSkipWarned.has(videoId)) {
      webgpuVideoSkipWarned.add(videoId);
      console.warn(`[OsuWasm.Video] WebGPU upload skipped for tex=${textureId} video=${videoId}: video element not ready for upload.`);
    }
    return;
  }

  const vw = videoEl.videoWidth;
  const vh = videoEl.videoHeight;
  if (vw <= 0 || vh <= 0) return;

  if (targetEntry.width !== vw || targetEntry.height !== vh || targetEntry.pixelFormat !== 0) {
    createTextureWithId(textureId, vw, vh, targetEntry.filteringMode, 0);
    targetEntry = textures.get(textureId);
    if (!targetEntry) return;
  }

  if (hasDrawsInCurrentEncoder && sampledTexturesInEncoder.has(textureId)) {
    flushEncoderMidFrame();
  }

  bumpTextureLifecycle(textureId);

  let uploaded = false;
  try {
    gpuDevice.queue.copyExternalImageToTexture(
      { source: videoEl, flipY: false },
      { texture: targetEntry.texture, origin: { x: 0, y: 0, z: 0 }, premultipliedAlpha: false },
      { width: vw, height: vh },
    );
    uploaded = true;
  } catch (err) {
    if (!webgpuVideoScratchWarned) {
      webgpuVideoScratchWarned = true;
      console.warn('[OsuWasm.Video] WebGPU direct video upload failed; falling back to 2D canvas drawImage.', err);
    }
    const scratch = drawVideoToScratchCanvas(videoEl, vw, vh);
    if (scratch) {
      gpuDevice.queue.copyExternalImageToTexture(
        { source: scratch, flipY: false },
        { texture: targetEntry.texture, origin: { x: 0, y: 0, z: 0 }, premultipliedAlpha: false },
        { width: vw, height: vh },
      );
      uploaded = true;
    }
  }

  if (uploaded) {
    markVideoFrameUploaded(videoId, 'WebGPU');
  }
}

function bindTexture(textureId: number, unit: number): void {
  if (unit >= 0 && unit < boundTextureIds.length && boundTextureIds[unit] !== textureId) {
    boundTextureIds[unit] = textureId;
    texBindDirty = true;
  }
}

function deleteTexture(textureId: number): void {
  for (let u = 0; u < boundTextureIds.length; u++) {
    if (boundTextureIds[u] === textureId) boundTextureIds[u] = 0;
  }
  textureLifecycleGenerations.delete(textureId);
  textureRegionGenerations.delete(textureId);
  const tex = textures.get(textureId);
  if (tex) {
    destroyGpuResource(tex.texture);
    textures.delete(textureId);
  }
  invalidateTextureBindGroupCache(textureId);
}

function createFrameBufferDepth(width: number, height: number): { texture: GPUTexture; view: GPUTextureView } {
  const texture = gpuDevice!.createTexture({
    label: 'FboDepthStencil',
    size: [Math.max(1, width), Math.max(1, height)],
    format: 'depth24plus-stencil8',
    usage: GPUTextureUsage.RENDER_ATTACHMENT,
  });
  return { texture, view: texture.createView() };
}

function createFrameBufferWithId(id: number, textureId: number, withDepthStencil: boolean): void {
  if (!gpuDevice || id <= 0) return;
  const tex = textures.get(textureId);
  if (!tex) return;

  const existing = frameBuffers.get(id);
  destroyGpuResource(existing?.depthTexture);

  const ds = withDepthStencil ? createFrameBufferDepth(tex.width, tex.height) : null;
  frameBuffers.set(id, {
    texId: textureId,
    width: tex.width,
    height: tex.height,
    withDepthStencil,
    depthTexture: ds ? ds.texture : null,
    depthView: ds ? ds.view : null,
  });
  if (activeFboId === id) {
    pipelineDirty = true;
    texBindDirty = true;
  }
}

function resizeFrameBuffer(fboId: number, textureId: number, width: number, height: number, withDepthStencil: boolean): void {
  if (!gpuDevice) return;
  const entry = frameBuffers.get(fboId);
  if (!entry) return;

  const w = Math.max(1, width);
  const h = Math.max(1, height);
  entry.texId = textureId;
  entry.width = w;
  entry.height = h;
  entry.withDepthStencil = withDepthStencil;

  if (withDepthStencil) {
    destroyGpuResource(entry.depthTexture);
    const ds = createFrameBufferDepth(w, h);
    entry.depthTexture = ds.texture;
    entry.depthView = ds.view;
  }

  if (activeFboId === fboId) {
    if (activePass) {
      endActivePass();
    }
    pipelineDirty = true;
    texBindDirty = true;
  }
}

function bindFrameBuffer(fboId: number): void {
  if (activeFboId === fboId) return;
  flushPendingClear();
  endActivePass();
  activeFboId = fboId;
  pipelineDirty = true;
  texBindDirty = true;
}

function deleteFrameBuffer(fboId: number): void {
  if (activeFboId === fboId) {
    pendingColorClear = false;
    pendingDepthClear = false;
    pendingStencilClear = false;
    endActivePass();
    activeFboId = 0;
    pipelineDirty = true;
    texBindDirty = true;
  }
  const entry = frameBuffers.get(fboId);
  if (!entry) return;
  destroyGpuResource(entry.depthTexture);
  frameBuffers.delete(fboId);
}

function clear(
  r: number,
  g: number,
  b: number,
  a: number,
  depth: number,
  stencil: number,
  clearDepth: boolean,
  clearStencil: boolean,
): void {
  endActivePass();
  currentClearColor = { r, g, b, a };
  pendingColorClear = true;
  if (clearDepth) {
    currentClearDepth = depth;
    pendingDepthClear = true;
  }
  if (clearStencil) {
    currentClearStencil = stencil;
    pendingStencilClear = true;
  }
}

function setViewport(x: number, y: number, width: number, height: number): void {
  lastViewport = { x, y, w: Math.max(1, width), h: Math.max(1, height) };
  if (activePass) {
    const { w, h } = getTargetDimensions();
    applyViewportAndScissorToPass(activePass, w, h);
  }
}

function setScissorState(enabled: boolean): void {
  scissorEnabled = enabled;
  if (activePass) {
    const { w, h } = getTargetDimensions();
    applyViewportAndScissorToPass(activePass, w, h);
  }
}

function setScissor(x: number, y: number, width: number, height: number): void {
  lastScissor = { x, y, w: Math.max(0, width), h: Math.max(0, height) };
  if (activePass) {
    const { w, h } = getTargetDimensions();
    applyViewportAndScissorToPass(activePass, w, h);
  }
}

function setBlend(
  disabled: boolean,
  srcColor: number,
  dstColor: number,
  srcAlpha: number,
  dstAlpha: number,
  rgbEq: number,
  alphaEq: number,
): void {
  blendState = { disabled, srcColor, dstColor, srcAlpha, dstAlpha, rgbEq, alphaEq };
  cachedBlendKey = disabled
    ? 'none'
    : `${srcColor}:${dstColor}:${srcAlpha}:${dstAlpha}:${rgbEq}:${alphaEq}`;
  pipelineDirty = true;
}

function setBlendMask(r: boolean, g: boolean, b: boolean, a: boolean): void {
  let mask = 0;
  if (r) mask |= GPUColorWrite.RED;
  if (g) mask |= GPUColorWrite.GREEN;
  if (b) mask |= GPUColorWrite.BLUE;
  if (a) mask |= GPUColorWrite.ALPHA;
  if (colorWriteMask !== mask) {
    colorWriteMask = mask;
    pipelineDirty = true;
  }
}

function setDepthInfo(depthTest: boolean, writeDepth: boolean, glFunc: number): void {
  depthState = { depthTest, writeDepth, glFunc };
  cachedDepthKey = `${depthTest ? 1 : 0}:${writeDepth ? 1 : 0}:${glFunc}`;
  pipelineDirty = true;
}

function setStencilInfo(
  stencilTest: boolean,
  glFunc: number,
  testValue: number,
  mask: number,
  failOp: number,
  zFailOp: number,
  passOp: number,
): void {
  stencilState = { stencilTest, glFunc, testValue, mask, failOp, zFailOp, passOp };
  cachedStencilKey = stencilTest ? `${glFunc}:${mask}:${failOp}:${zFailOp}:${passOp}` : 'off';
  pipelineDirty = true;
  if (activePass && stencilTest) {
    const refVal = testValue >>> 0;
    if (refVal !== passStencilRef) {
      activePass.setStencilReference(refVal);
      passStencilRef = refVal;
    }
  }
}

function useShader(shaderId: number): void {
  if (activeShaderId !== shaderId) {
    activeShaderId = shaderId;
    pipelineDirty = true;
    texBindDirty = true;
  }
}

function createShaderProgram(
  shaderId: number,
  name: string,
  vsSource: string,
  fsSource: string,
  textureBindings: RenderTextureBinding[],
  customUboBindings: RenderUboBinding[],
): void {
  if (!gpuDevice || !fallbackShaderEntry) return;

  try {
    const vsWgsl = compileGlsl450ToWgsl('vertex', vsSource);
    const fsWgsl = compileGlsl450ToWgsl('fragment', fsSource);

    const vsModule = gpuDevice.createShaderModule({ label: `${name}_VS`, code: vsWgsl });
    const fsModule = gpuDevice.createShaderModule({ label: `${name}_FS`, code: fsWgsl });

    const group1Layout =
      customUboBindings.length > 0
        ? gpuDevice.createBindGroupLayout({
            label: `${name}_Group1`,
            entries: customUboBindings.map((_, idx) => ({
              binding: idx,
              visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
              buffer: { type: 'uniform', hasDynamicOffset: true, minBindingSize: 0 },
            })),
          })
        : emptyGroupLayout!;

    const group2Layout =
      textureBindings.length > 0
        ? gpuDevice.createBindGroupLayout({
            label: `${name}_Group2`,
            entries: textureBindings.flatMap((tex) => [
              {
                binding: tex.unit * 2,
                visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
                texture: { sampleType: 'float' as GPUTextureSampleType },
              },
              {
                binding: tex.unit * 2 + 1,
                visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
                sampler: { type: 'filtering' as GPUSamplerBindingType },
              },
            ]),
          })
        : emptyGroupLayout!;

    const pipelineLayout = gpuDevice.createPipelineLayout({
      label: `${name}_Layout`,
      bindGroupLayouts: [group0Layout!, group1Layout, group2Layout],
    });

    shaderEntries.set(shaderId, {
      vsModule,
      fsModule,
      customUbos: customUboBindings,
      textureBindings,
      group1Layout,
      group2Layout,
      pipelineLayout,
      singleTexBindGroupCache: new Map(),
      isFallback: false,
    });
  } catch (err) {
    console.error(`[WebGPU] Shader '${name}' translation/creation failed, using fallback:`, err);
    shaderEntries.set(shaderId, fallbackShaderEntry);
  }
}

function deleteShaderProgram(shaderId: number): void {
  shaderEntries.delete(shaderId);
  for (const k of Array.from(pipelines.keys())) {
    if (k.startsWith(`${shaderId}|`)) pipelines.delete(k);
  }
  for (const k of Array.from(customUboBindGroups.keys())) {
    if (k.startsWith(`${shaderId}:`)) customUboBindGroups.delete(k);
  }
  for (const k of Array.from(texBindGroupCache.keys())) {
    if (k.startsWith(`${shaderId}:`)) texBindGroupCache.delete(k);
  }
  if (activeShaderId === shaderId) {
    pipelineDirty = true;
    texBindDirty = true;
  }
}

function registerVertexLayout(layoutId: number, stride: number, attributes: RenderVertexAttribute[]): void {
  vertexLayouts.set(layoutId, {
    arrayStride: stride,
    stepMode: 'vertex',
    attributes: attributes.map((a) => ({
      shaderLocation: a.location,
      offset: a.offset,
      format: mapVertexFormat(a.glType, a.count, a.normalized),
    })),
  });
}

function recordLatestUniform(blockId: number, u8Slice: Uint8Array): void {
  let entry = latestNamedUniforms.get(blockId);
  if (!entry) {
    const buf = new Uint8Array(Math.max(256, u8Slice.byteLength));
    buf.set(u8Slice);
    latestNamedUniforms.set(blockId, { buf, len: u8Slice.byteLength });
  } else {
    if (u8Slice.byteLength > entry.buf.byteLength) {
      entry.buf = new Uint8Array(u8Slice.byteLength);
    }
    entry.buf.set(u8Slice);
    entry.len = u8Slice.byteLength;
  }
}

function updateGlobalUniformsSlice(u8Slice: Uint8Array): void {
  recordLatestUniform(0, u8Slice);
  currentGlobalUniformOffset = stageUniformSlice(u8Slice);
}

function updateNamedUniformsSlice(blockId: number, u8Slice: Uint8Array): void {
  if (blockId === 0) {
    updateGlobalUniformsSlice(u8Slice);
    return;
  }
  recordLatestUniform(blockId, u8Slice);
  const offset = stageUniformSlice(u8Slice);
  frameNamedUniformOffsets.set(blockId, offset);
}

function getCustomOffsetsArray(count: number): number[] {
  while (customOffsetsPool.length <= count) {
    customOffsetsPool.push(new Array<number>(customOffsetsPool.length).fill(0));
  }
  return customOffsetsPool[count];
}

function executeDrawInternal(
  layoutId: number,
  u8Slice: Uint8Array,
  vertexCount: number,
  topology: number,
  isIndexedQuad: boolean,
  quadCount: number,
): void {
  if (!gpuDevice || vertexCount <= 0) return;

  const shader = shaderEntries.get(activeShaderId) || fallbackShaderEntry;
  if (!shader) return;

  const alignedVertexBytes = alignUp(u8Slice.byteLength, 4);
  const maxNeededUniformBytes = (1 + shader.customUbos.length) * MAX_UBO_BINDING_SIZE;
  if (
    hasDrawsInCurrentEncoder &&
    (vertexArenaOffset + alignedVertexBytes > vertexGpuCapacity ||
      uniformArenaOffset + maxNeededUniformBytes + MAX_UBO_BINDING_SIZE > uniformGpuCapacity)
  ) {
    flushEncoderMidFrame();
  }

  const vertexOffset = stageVertexSlice(u8Slice);

  if (currentGlobalUniformOffset < 0) {
    const prevGlobal = latestNamedUniforms.get(0);
    currentGlobalUniformOffset = stageUniformSlice(
      prevGlobal ? prevGlobal.buf.subarray(0, prevGlobal.len) : emptyUniform256,
    );
  }

  const customCount = shader.customUbos.length;
  const customOffsets = getCustomOffsetsArray(customCount);
  for (let i = 0; i < customCount; i++) {
    const blockId = shader.customUbos[i].blockId;
    let off = frameNamedUniformOffsets.get(blockId);
    if (off === undefined) {
      const prev = latestNamedUniforms.get(blockId);
      off = stageUniformSlice(prev ? prev.buf.subarray(0, prev.len) : emptyUniform256);
      frameNamedUniformOffsets.set(blockId, off);
    }
    customOffsets[i] = off;
  }

  const pass = ensureRenderPass();
  if (!pass) return;

  const pipeline = getOrCreatePipeline(activeShaderId, shader, layoutId, topology);

  ensureVertexGpuBuffer(vertexArenaOffset);
  ensureUniformGpuBuffer(uniformArenaOffset);

  const globalGroup = getGlobalUniformBindGroup();
  const customGroup = customCount > 0 ? getCustomUboBindGroup(activeShaderId, shader) : null;
  const texGroup = shader.textureBindings.length > 0 ? getTextureBindGroup(activeShaderId, shader) : null;

  if (passPipeline !== pipeline) {
    pass.setPipeline(pipeline);
    passPipeline = pipeline;
  }

  if (passGlobalGroup !== globalGroup || passGlobalOffset !== currentGlobalUniformOffset) {
    globalOffsetArg[0] = currentGlobalUniformOffset;
    pass.setBindGroup(0, globalGroup, globalOffsetArg);
    passGlobalGroup = globalGroup;
    passGlobalOffset = currentGlobalUniformOffset;
  }

  if (customGroup) {
    let customChanged = passCustomGroup !== customGroup || passCustomOffsetsLen !== customCount;
    if (!customChanged) {
      for (let i = 0; i < customCount; i++) {
        if (passCustomOffsets[i] !== customOffsets[i]) {
          customChanged = true;
          break;
        }
      }
    }
    if (customChanged) {
      pass.setBindGroup(1, customGroup, customOffsets);
      passCustomGroup = customGroup;
      passCustomOffsetsLen = customCount;
      for (let i = 0; i < customCount; i++) {
        passCustomOffsets[i] = customOffsets[i];
      }
    }
  }

  if (texGroup && passTexGroup !== texGroup) {
    pass.setBindGroup(2, texGroup);
    passTexGroup = texGroup;
  }

  if (stencilState.stencilTest) {
    const refVal = stencilState.testValue >>> 0;
    if (passStencilRef !== refVal) {
      pass.setStencilReference(refVal);
      passStencilRef = refVal;
    }
  }

  pass.setVertexBuffer(0, vertexGpuBuffer!, vertexOffset, u8Slice.byteLength);

  if (isIndexedQuad) {
    if (!passIndexBufferBound) {
      pass.setIndexBuffer(quadIndexBuffer!, 'uint16');
      passIndexBufferBound = true;
    }
    if (quadCount <= MAX_INDEXED_QUADS) {
      pass.drawIndexed(quadCount * 6, 1, 0, 0, 0);
    } else {
      for (let done = 0; done < quadCount; ) {
        const chunk = Math.min(MAX_INDEXED_QUADS, quadCount - done);
        pass.drawIndexed(chunk * 6, 1, 0, done * 4, 0);
        done += chunk;
      }
    }
  } else {
    pass.draw(vertexCount, 1, 0, 0);
  }

  hasDrawsInCurrentEncoder = true;
}

function drawVerticesSlice(layoutId: number, u8Slice: Uint8Array, vertexCount: number, topology: number): void {
  executeDrawInternal(layoutId, u8Slice, vertexCount, topology, false, 0);
}

function drawIndexedQuadsSlice(layoutId: number, u8Slice: Uint8Array, quadCount: number): void {
  executeDrawInternal(layoutId, u8Slice, quadCount * 6, 3, true, quadCount);
}

const webgpuSink: RenderCommandSink = {
  resizeSurface,
  clear,
  setViewport,
  setScissorState,
  setScissor,
  setBlend,
  setBlendMask,
  createTextureWithId,
  resizeTexture,
  uploadTextureSlice,
  uploadEncodedTextureSlice,
  uploadVideoTextureFrame,
  bindTexture,
  deleteTexture,
  createFrameBufferWithId,
  resizeFrameBuffer,
  bindFrameBuffer,
  deleteFrameBuffer,
  useShader,
  updateGlobalUniformsSlice,
  updateNamedUniformsSlice,
  drawVerticesSlice,
  drawIndexedQuadsSlice,
  createShaderProgram,
  deleteShaderProgram,
  registerVertexLayout,
  setDepthInfo,
  setStencilInfo,
};

export function executeRenderCommands(cmdBytes: WasmMemoryView): void {
  if (!gpuDevice || !gpuContext) return;

  vertexArenaOffset = 0;
  uniformArenaOffset = 0;
  frameNamedUniformOffsets.clear();
  currentGlobalUniformOffset = -1;
  currentSwapchainView = null;
  hasDrawsInCurrentEncoder = false;
  sampledTexturesInEncoder.clear();
  pipelineDirty = true;
  texBindDirty = true;

  frameEncoder = gpuDevice.createCommandEncoder();
  executeRenderCommandStream(cmdBytes, webgpuSink, 'WebGPU');

  if (pendingColorClear || pendingDepthClear || pendingStencilClear) {
    ensureRenderPass();
  }
  endActivePass();
  pendingColorClear = false;
  pendingDepthClear = false;
  pendingStencilClear = false;

  if (vertexArenaOffset > 0) {
    ensureVertexGpuBuffer(vertexArenaOffset);
    gpuDevice.queue.writeBuffer(vertexGpuBuffer!, 0, vertexStaging, 0, vertexArenaOffset);
  }
  if (uniformArenaOffset > 0) {
    ensureUniformGpuBuffer(uniformArenaOffset);
    gpuDevice.queue.writeBuffer(uniformGpuBuffer!, 0, uniformStaging, 0, uniformArenaOffset);
  }

  gpuDevice.queue.submit([frameEncoder.finish()]);
  flushDeferredDestroys();
  frameEncoder = null;
  currentSwapchainView = null;
}
