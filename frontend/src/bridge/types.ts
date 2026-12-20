export type RendererBackend = 'webgl2' | 'webgpu';

export interface WasmMemoryView {
  readonly byteLength: number;
  copyTo(target: Uint8Array, targetOffset?: number): void;
  set(source: ArrayLike<number>, targetOffset?: number): void;
  slice?(start?: number, end?: number): Uint8Array;
}

export interface EmscriptenFsNode {
  name: string;
  mode: number;
  contents?: Uint8Array & { subarray?: (begin?: number, end?: number) => Uint8Array };
  usedBytes?: number;
  parent?: {
    contents?: Record<string, EmscriptenFsNode>;
  };
  node_ops?: Record<string, unknown>;
  stream_ops?: Record<string, unknown>;
  _persistDirty?: boolean;
}

export interface EmscriptenFsStream {
  node?: EmscriptenFsNode;
  _persistWrote?: boolean;
}

export interface EmscriptenFS {
  filesystems?: {
    MEMFS?: {
      createNode(parent: EmscriptenFsNode | null, name: string, mode: number, dev: number): EmscriptenFsNode;
      node_ops: {
        getattr: (...args: unknown[]) => unknown;
        setattr: (node: EmscriptenFsNode, attr: { size?: number } | null | undefined) => void;
        lookup: (...args: unknown[]) => unknown;
        readdir: (...args: unknown[]) => unknown;
        symlink: (...args: unknown[]) => unknown;
        rename: (oldNode: EmscriptenFsNode, newDir: EmscriptenFsNode, newName: string) => void;
        unlink: (parent: EmscriptenFsNode, name: string) => void;
        rmdir: (parent: EmscriptenFsNode, name: string) => void;
      };
      stream_ops: {
        llseek: (...args: unknown[]) => unknown;
        read: (...args: unknown[]) => unknown;
        mmap: (...args: unknown[]) => unknown;
        msync: (...args: unknown[]) => unknown;
        write: (stream: EmscriptenFsStream, buffer: unknown, offset: number, length: number, position: number, canOwn: boolean) => number;
        allocate: (stream: EmscriptenFsStream, offset: number, length: number) => void;
      };
    };
  };
  isDir(mode: number): boolean;
  isFile(mode: number): boolean;
  getPath(node: EmscriptenFsNode): string;
  mkdirTree(path: string): void;
  mount(fs: unknown, opts: Record<string, unknown>, mountpoint: string): void;
  writeFile(path: string, data: Uint8Array, opts?: { canOwn?: boolean }): void;
  utime(path: string, atime: number, mtime: number): void;
}

export interface DotnetConfig {
  mainAssemblyName: string;
  resources?: {
    satelliteResources?: Record<string, unknown>;
  };
}

export interface DotnetRuntime {
  runMain(mainAssemblyName: string, args: string[]): Promise<number>;
  getAssemblyExports(assemblyName: string): Promise<{
    OsuWasm: {
      Host: {
        HostBridge: HostBridgeExports;
      };
    };
  }>;
  getConfig(): DotnetConfig;
  setModuleImports(moduleName: string, moduleImports: Record<string, unknown>): void;
  runtimeBuildInfo?: {
    wasmEnableThreads?: boolean;
  };
  Module?: {
    FS?: EmscriptenFS;
    PThread?: {
      terminateAllThreads?: () => void;
    };
  };
  INTERNAL?: {
    loadSatelliteAssemblies?: (cultures: string[]) => Promise<void>;
  };
}

export interface HostBridgeExports {
  ResolveStartupRendererAsync(urlRenderer: string | null, webGpuSupported: boolean): Promise<RendererBackend>;
  StartGameAsync(
    physWidth: number,
    physHeight: number,
    scale: number,
    multithreaded: boolean,
    renderer: RendererBackend,
  ): Promise<string>;
  TickFrameAsync(): Promise<boolean>;
  ResizeAsync(physWidth: number, physHeight: number, scale: number): Promise<void>;
  OnPointerMoveAsync(physX: number, physY: number): Promise<void>;
  OnMouseButtonAsync(button: number, down: boolean): Promise<void>;
  OnWheelAsync(deltaX: number, deltaY: number, isPrecise: boolean): Promise<void>;
  OnKeyEventAsync(code: string, key: string, down: boolean, ctrl: boolean, alt: boolean, shift: boolean, meta: boolean): Promise<void>;
  SyncModifiersAsync(ctrl: boolean, alt: boolean, shift: boolean, meta: boolean): Promise<void>;
  ReleaseAllKeysAsync(): Promise<void>;
  OnTextInputAsync(text: string): Promise<void>;
  OnPasteAsync(text: string): Promise<void>;
  StageImportFileAsync(filename: string, data: Uint8Array): Promise<number>;
  CommitStagedImportsAsync(): Promise<string>;
  FlushPersistenceAsync(): Promise<void>;
  OnFullscreenChangedAsync(isFullscreen: boolean): Promise<void>;
}

export interface ImportSummary {
  ok: boolean;
  count?: number;
  files?: string[];
  error?: string;
}

export interface RenderVertexAttribute {
  location: number;
  count: number;
  glType: number;
  normalized: boolean;
  offset: number;
}

export interface RenderTextureBinding {
  uniformName: string;
  unit: number;
}

export interface RenderUboBinding {
  blockName: string;
  blockId: number;
}

export interface RenderCommandSink {
  resizeSurface(width: number, height: number): void;
  clear(r: number, g: number, b: number, a: number, depth: number, stencil: number, clearDepth: boolean, clearStencil: boolean): void;
  setViewport(x: number, y: number, width: number, height: number): void;
  setScissorState(enabled: boolean): void;
  setScissor(x: number, y: number, width: number, height: number): void;
  setBlend(disabled: boolean, srcColor: number, dstColor: number, srcAlpha: number, dstAlpha: number, rgbEq: number, alphaEq: number): void;
  setBlendMask(r: boolean, g: boolean, b: boolean, a: boolean): void;
  createTextureWithId(texId: number, width: number, height: number, filter: number, pixelFormat: number): void;
  resizeTexture(texId: number, width: number, height: number): void;
  uploadTextureSlice(texId: number, x: number, y: number, width: number, height: number, rgbaSlice: Uint8Array): void;
  uploadEncodedTextureSlice(texId: number, x: number, y: number, width: number, height: number, mimeId: number, encodedSlice: Uint8Array): void;
  uploadVideoTextureFrame(texId: number, videoId: number): void;
  bindTexture(texId: number, unit: number): void;
  deleteTexture(texId: number): void;
  createFrameBufferWithId(fboId: number, texId: number, withDepthStencil: boolean): void;
  resizeFrameBuffer(fboId: number, texId: number, width: number, height: number, withDepthStencil: boolean): void;
  bindFrameBuffer(fboId: number): void;
  deleteFrameBuffer(fboId: number): void;
  useShader(shaderId: number): void;
  updateGlobalUniformsSlice(u8Slice: Uint8Array): void;
  updateNamedUniformsSlice(blockId: number, u8Slice: Uint8Array): void;
  drawVerticesSlice(layoutId: number, vertexSlice: Uint8Array, vertexCount: number, topology: number): void;
  drawIndexedQuadsSlice(layoutId: number, vertexSlice: Uint8Array, quadCount: number): void;
  createShaderProgram(
    shaderId: number,
    name: string,
    vsSource: string,
    fsSource: string,
    textureBindings: RenderTextureBinding[],
    customUboBindings: RenderUboBinding[],
  ): void;
  deleteShaderProgram(shaderId: number): void;
  registerVertexLayout(layoutId: number, stride: number, attributes: RenderVertexAttribute[]): void;
  setDepthInfo(depthTest: boolean, writeDepth: boolean, glFunc: number): void;
  setStencilInfo(stencilTest: boolean, glFunc: number, testValue: number, mask: number, failOp: number, zFailOp: number, passOp: number): void;
}
