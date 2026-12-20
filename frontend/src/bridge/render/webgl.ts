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

interface ShaderProgramEntry {
  prog: WebGLProgram;
  customUbos: Array<{ slot: number; blockId: number }>;
  isFallback: boolean;
}

interface NamedUboEntry {
  buf: WebGLBuffer;
  capacity: number;
}

interface FrameBufferEntry {
  fbo: WebGLFramebuffer;
  rbo: WebGLRenderbuffer | null;
  texId: number;
  width: number;
  height: number;
}

let canvas: HTMLCanvasElement | null = null;
let gl: WebGL2RenderingContext | null = null;
let vao: WebGLVertexArrayObject | null = null;
let vbo: WebGLBuffer | null = null;
let vboByteCapacity = 4 * 1024 * 1024;
let vboWriteOffset = 0;
let stagingU8 = new Uint8Array(262144);

let quadEbo: WebGLBuffer | null = null;
let quadEboCapacityQuads = 0;

let globalUbo: WebGLBuffer | null = null;
let globalUboCapacity = 1024 * 1024;
let globalUboWriteOffset = 0;
let currentGlobalUboOffset = 0;
let currentGlobalUboRange = 512;
let uboAlign = 256;
let globalUboScratch = new Uint8Array(512);

let customUbo: WebGLBuffer | null = null;
let customUboCapacity = 256;
let customUboScratch = new Uint8Array(customUboCapacity);

let hasColorBufferFloat = false;
let webglVideoScratchWarned = false;
const webglVideoSkipWarned = new Set<number>();
let fallbackProgramEntry: ShaderProgramEntry | null = null;
const shaderPrograms = new Map<number, ShaderProgramEntry>();
const namedUbos = new Map<number, NamedUboEntry>();
const vaos = new Map<number, WebGLVertexArrayObject>();
const vaoStrides = new Map<number, number>();
let activeShaderId = 0;

// Cached GL state to skip redundant driver calls
let boundProgram: WebGLProgram | null = null;
let boundVao: WebGLVertexArrayObject | null = null;
let boundGlobalUboOffset = -1;
let boundGlobalUboSize = -1;
const boundCustomUboBufs = new Map<number, WebGLBuffer>();
let glScissorEnabled: boolean | null = null;
let glBlendDisabled: boolean | null = null;
let glBlendSrcC = -1;
let glBlendDstC = -1;
let glBlendSrcA = -1;
let glBlendDstA = -1;
let glBlendRgbEq = -1;
let glBlendAlphaEq = -1;
let glMaskR: boolean | null = null;
let glMaskG: boolean | null = null;
let glMaskB: boolean | null = null;
let glMaskA: boolean | null = null;
let glDepthTest: boolean | null = null;
let glDepthWrite: boolean | null = null;
let glDepthFunc = -1;
let glStencilTest: boolean | null = null;
let glStencilFunc = -1;
let glStencilRef = -1;
let glStencilMask = -1;
let glStencilFail = -1;
let glStencilZFail = -1;
let glStencilPass = -1;

const textures = new Map<number, WebGLTexture>();
const textureFormats = new Map<number, number>(); // texId -> pixelFormat (0=RGBA8, 1=R16F, 2=R8)
const textureDimensions = new Map<number, { width: number; height: number }>();
const textureLifecycleGenerations = new Map<number, number>();
const textureRegionGenerations = new Map<number, Map<string, number>>();
let nextTextureId = 1;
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
const frameBuffers = new Map<number, FrameBufferEntry>();
let nextFboId = 1;
let activeFboId = 0;
const boundTextureIds = new Array<number>(8).fill(0);
let lastViewport = { x: 0, y: 0, w: 1, h: 1 };
let lastScissor = { x: 0, y: 0, w: 1, h: 1 };

function getTargetHeight(): number {
  if (activeFboId === 0) return canvas ? canvas.height : 1;
  const entry = frameBuffers.get(activeFboId);
  return entry ? entry.height : canvas ? canvas.height : 1;
}

function getActiveFboTexId(): number {
  if (activeFboId === 0) return 0;
  const entry = frameBuffers.get(activeFboId);
  return entry ? entry.texId : 0;
}

function applyViewport(): void {
  if (!gl) return;
  const glY = getTargetHeight() - (lastViewport.y + lastViewport.h);
  gl.viewport(lastViewport.x, glY, lastViewport.w, lastViewport.h);
}

function applyScissor(): void {
  if (!gl) return;
  const glY = getTargetHeight() - (lastScissor.y + lastScissor.h);
  gl.scissor(lastScissor.x, glY, lastScissor.w, lastScissor.h);
}

function syncTextureUnit(unit: number): void {
  if (!gl || unit < 0 || unit >= boundTextureIds.length) return;
  const texId = boundTextureIds[unit];
  const fboTexId = getActiveFboTexId();
  gl.activeTexture(gl.TEXTURE0 + unit);
  if (fboTexId !== 0 && texId === fboTexId) {
    gl.bindTexture(gl.TEXTURE_2D, null);
  } else {
    gl.bindTexture(gl.TEXTURE_2D, textures.get(texId) || null);
  }
}

function syncAllTextureUnits(): void {
  if (!gl) return;
  for (let u = 0; u < boundTextureIds.length; u++) {
    syncTextureUnit(u);
  }
  gl.activeTexture(gl.TEXTURE0);
}

export function attachCanvas(canvasEl: HTMLCanvasElement | null): void {
  canvas = canvasEl;
}

export function getRendererName(): string {
  if (!gl) return 'Uninitialized';
  const dbg = gl.getExtension('WEBGL_debug_renderer_info');
  return dbg
    ? String(gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) || gl.getParameter(gl.RENDERER))
    : String(gl.getParameter(gl.RENDERER));
}

export function getMaxTextureSize(): number {
  return gl ? Number(gl.getParameter(gl.MAX_TEXTURE_SIZE)) || 4096 : 4096;
}

const COMMON_VS = `#version 300 es
precision highp float;
precision highp int;

layout(location = 0) in vec2 m_Position;
layout(location = 1) in vec4 m_Colour;
layout(location = 2) in vec2 m_TexCoord;
layout(location = 3) in vec4 m_TexRect;
layout(location = 4) in vec2 m_BlendRange;
layout(location = 5) in float m_BackbufferDrawDepth;

layout(std140) uniform g_GlobalUniforms {
    bool g_BackbufferDraw;
    bool g_IsDepthRangeZeroToOne;
    bool g_IsClipSpaceYInverted;
    bool g_IsUvOriginTopLeft;
    mat4 g_ProjMatrix;
    mat3 g_ToMaskingSpace;
    bool g_IsMasking;
    float g_CornerRadius;
    float g_CornerExponent;
    vec4 g_MaskingRect;
    float g_BorderThickness;
    mat4 g_BorderColour;
    float g_MaskingBlendRange;
    float g_AlphaExponent;
    vec2 g_EdgeOffset;
    bool g_DiscardInner;
    float g_InnerCornerRadius;
    int g_WrapModeS;
    int g_WrapModeT;
};

out vec2 v_MaskingPosition;
out vec4 v_Colour;
out vec2 v_TexCoord;
out vec4 v_TexRect;
out vec2 v_BlendRange;

void main() {
    vec3 maskingPos = g_ToMaskingSpace * vec3(m_Position, 1.0);
    v_MaskingPosition = abs(maskingPos.z) > 0.00001 ? maskingPos.xy / maskingPos.z : m_Position;
    v_Colour = m_Colour;
    v_TexCoord = m_TexCoord;
    v_TexRect = m_TexRect;
    v_BlendRange = m_BlendRange;

    gl_Position = g_ProjMatrix * vec4(m_Position, 0.0, 1.0);
    gl_Position.z = 0.0;

    bool requiresFramebufferInvert = !g_BackbufferDraw && !g_IsUvOriginTopLeft;
    if (g_IsClipSpaceYInverted || requiresFramebufferInvert) {
        gl_Position.y = -gl_Position.y;
    }
}`;

const COMMON_FS_HEADER = `#version 300 es
precision highp float;
precision highp int;

in vec2 v_MaskingPosition;
in vec4 v_Colour;
in vec2 v_TexCoord;
in vec4 v_TexRect;
in vec2 v_BlendRange;

layout(std140) uniform g_GlobalUniforms {
    bool g_BackbufferDraw;
    bool g_IsDepthRangeZeroToOne;
    bool g_IsClipSpaceYInverted;
    bool g_IsUvOriginTopLeft;
    mat4 g_ProjMatrix;
    mat3 g_ToMaskingSpace;
    bool g_IsMasking;
    float g_CornerRadius;
    float g_CornerExponent;
    vec4 g_MaskingRect;
    float g_BorderThickness;
    mat4 g_BorderColour;
    float g_MaskingBlendRange;
    float g_AlphaExponent;
    vec2 g_EdgeOffset;
    bool g_DiscardInner;
    float g_InnerCornerRadius;
    int g_WrapModeS;
    int g_WrapModeT;
};

uniform sampler2D m_Texture;

vec4 blendStraight(vec4 src, vec4 dst) {
    float finalAlpha = src.a + dst.a * (1.0 - src.a);
    if (finalAlpha == 0.0) return vec4(0.0);
    return vec4((src.rgb * src.a + dst.rgb * dst.a * (1.0 - src.a)) / finalAlpha, finalAlpha);
}

float wrapCoord1D(float coord, int mode, float rangeMin, float rangeMax) {
    if (mode == 1) return clamp(coord, rangeMin, rangeMax);
    if (mode == 3) {
        float span = max(rangeMax - rangeMin, 1e-12);
        return mod(coord - rangeMin, span) + rangeMin;
    }
    return coord;
}

vec2 wrapTex(vec2 texCoord, vec4 texRect) {
    return vec2(
        wrapCoord1D(texCoord.x, g_WrapModeS, texRect.x, texRect.z),
        wrapCoord1D(texCoord.y, g_WrapModeT, texRect.y, texRect.w)
    );
}

vec4 wrappedSample(vec2 wrappedCoord, vec4 texRect) {
    if ((g_WrapModeS == 2 && (wrappedCoord.x < texRect.x || wrappedCoord.x > texRect.z)) ||
        (g_WrapModeT == 2 && (wrappedCoord.y < texRect.y || wrappedCoord.y > texRect.w)))
        return vec4(0.0);
    return texture(m_Texture, wrappedCoord);
}

float distanceFromRoundedRect(vec2 offset, float radius) {
    vec2 maskingPosition = v_MaskingPosition + offset;
    vec2 topLeftOffset = g_MaskingRect.xy - maskingPosition;
    vec2 bottomRightOffset = maskingPosition - g_MaskingRect.zw;
    vec2 distShrunk = max(bottomRightOffset + vec2(radius), topLeftOffset + vec2(radius));
    float maxDist = max(distShrunk.x, distShrunk.y);
    if (maxDist <= 0.0) return maxDist;
    float ce = max(g_CornerExponent, 0.001);
    distShrunk = max(vec2(0.0), distShrunk);
    return pow(pow(distShrunk.x, ce) + pow(distShrunk.y, ce), 1.0 / ce);
}

float distanceFromDrawingRect(vec2 texCoord) {
    vec2 topLeftOffset = v_TexRect.xy - texCoord;
    topLeftOffset = vec2(
        v_BlendRange.x > 0.0 ? topLeftOffset.x / v_BlendRange.x : 0.0,
        v_BlendRange.y > 0.0 ? topLeftOffset.y / v_BlendRange.y : 0.0);
    vec2 bottomRightOffset = texCoord - v_TexRect.zw;
    bottomRightOffset = vec2(
        v_BlendRange.x > 0.0 ? bottomRightOffset.x / v_BlendRange.x : 0.0,
        v_BlendRange.y > 0.0 ? bottomRightOffset.y / v_BlendRange.y : 0.0);
    vec2 xyDist = max(topLeftOffset, bottomRightOffset);
    return max(xyDist.x, xyDist.y);
}

vec4 getBorderColour() {
    vec2 span = max(g_MaskingRect.zw - g_MaskingRect.xy, vec2(0.00001));
    vec2 rel = v_MaskingPosition / span;
    vec4 top = mix(g_BorderColour[0], g_BorderColour[2], rel.x);
    vec4 bottom = mix(g_BorderColour[1], g_BorderColour[3], rel.x);
    return mix(top, bottom, rel.y);
}

vec4 getRoundedColor(vec4 texel, vec2 texCoord) {
    if (!g_IsMasking && v_BlendRange == vec2(0.0)) {
        return v_Colour * texel;
    }

    float blendRange = max(g_MaskingBlendRange, 0.0001);
    float dist = g_IsMasking ? distanceFromRoundedRect(vec2(0.0), g_CornerRadius) : -blendRange;
    float alphaFactor = 1.0;
    float alphaExp = max(g_AlphaExponent, 0.001);

    if (g_IsMasking && g_DiscardInner) {
        float innerDist = (g_EdgeOffset == vec2(0.0) && g_InnerCornerRadius == g_CornerRadius)
            ? dist
            : distanceFromRoundedRect(g_EdgeOffset, g_InnerCornerRadius);
        float denom = max(v_BlendRange.x, 0.0001);
        float innerBlendFactor = (g_InnerCornerRadius - blendRange - innerDist) / denom;
        if (innerBlendFactor > 1.0) return vec4(0.0);
        alphaFactor = pow(clamp(1.0 - innerBlendFactor, 0.0, 1.0), 1.0 / alphaExp);
    }

    if (g_IsMasking) {
        dist /= blendRange;
        float radiusCorrection = g_CornerRadius <= 0.0 ? blendRange : max(0.0, blendRange - g_CornerRadius);
        float fadeStart = (g_CornerRadius + radiusCorrection) / blendRange;
        alphaFactor *= min(fadeStart - dist, 1.0);

        if (v_BlendRange.x > 0.0 || v_BlendRange.y > 0.0) {
            alphaFactor *= clamp(1.0 - distanceFromDrawingRect(texCoord), 0.0, 1.0);
        }
        if (alphaFactor <= 0.0) return vec4(0.0);

        alphaFactor = pow(alphaFactor, alphaExp);

        float borderStart = 1.0 + fadeStart - g_BorderThickness;
        float colourWeight = min(borderStart - dist, 1.0);
        vec4 contentColour = v_Colour * texel;

        if (colourWeight >= 1.0) return vec4(contentColour.rgb, contentColour.a * alphaFactor);
        vec4 borderColour = getBorderColour();
        if (colourWeight <= 0.0) return vec4(borderColour.rgb, borderColour.a * alphaFactor);

        contentColour.a *= alphaFactor;
        borderColour.a *= 1.0 - colourWeight;
        return blendStraight(borderColour, contentColour);
    }

    if (v_BlendRange.x > 0.0 || v_BlendRange.y > 0.0) {
        alphaFactor *= clamp(1.0 - distanceFromDrawingRect(texCoord), 0.0, 1.0);
    }
    if (alphaFactor <= 0.0) return vec4(0.0);
    vec4 c = v_Colour * texel;
    return vec4(c.rgb, c.a * pow(alphaFactor, alphaExp));
}
`;

const FS_TEXTURE = `${COMMON_FS_HEADER}
out vec4 o_Colour;
void main() {
    vec2 wrapped = wrapTex(v_TexCoord, v_TexRect);
    o_Colour = getRoundedColor(wrappedSample(wrapped, v_TexRect), wrapped);
}`;

function compileShader(context: WebGL2RenderingContext, type: number, src: string): WebGLShader {
  const s = context.createShader(type);
  if (!s) throw new Error('Unable to allocate WebGLShader');
  context.shaderSource(s, src);
  context.compileShader(s);
  if (!context.getShaderParameter(s, context.COMPILE_STATUS)) {
    const log = context.getShaderInfoLog(s);
    context.deleteShader(s);
    throw new Error(`Shader compile failed: ${log}`);
  }
  return s;
}

function buildFallbackProgram(context: WebGL2RenderingContext): ShaderProgramEntry {
  const vs = compileShader(context, context.VERTEX_SHADER, COMMON_VS);
  const fs = compileShader(context, context.FRAGMENT_SHADER, FS_TEXTURE);
  const prog = context.createProgram();
  if (!prog) throw new Error('Unable to allocate WebGLProgram');
  context.attachShader(prog, vs);
  context.attachShader(prog, fs);
  context.linkProgram(prog);
  context.deleteShader(vs);
  context.deleteShader(fs);
  if (!context.getProgramParameter(prog, context.LINK_STATUS)) {
    throw new Error(`WebGL2 fallback program link error: ${context.getProgramInfoLog(prog)}`);
  }

  const globalIdx = context.getUniformBlockIndex(prog, 'g_GlobalUniforms');
  if (globalIdx !== context.INVALID_INDEX) {
    context.uniformBlockBinding(prog, globalIdx, 0);
  }

  const texLoc = context.getUniformLocation(prog, 'm_Texture');
  if (texLoc !== null) {
    context.useProgram(prog);
    boundProgram = prog;
    context.uniform1i(texLoc, 0);
  }

  return { prog, customUbos: [], isFallback: true };
}

function formatNumberedSource(src: string): string {
  return src
    .split('\n')
    .map((line, i) => `${String(i + 1).padStart(4, ' ')}: ${line}`)
    .join('\n');
}

function createShaderProgram(
  shaderId: number,
  name: string,
  vsSource: string,
  fsSource: string,
  textureBindings: RenderTextureBinding[],
  customUboBindings: RenderUboBinding[],
): void {
  if (!gl || !fallbackProgramEntry) return;
  try {
    const vs = compileShader(gl, gl.VERTEX_SHADER, vsSource);
    let fs: WebGLShader | null = null;
    try {
      fs = compileShader(gl, gl.FRAGMENT_SHADER, fsSource);
    } catch (err) {
      gl.deleteShader(vs);
      console.error(
        `[WebGL2] Fragment shader compile failed for '${name}':`,
        (err as Error).message,
        `\n${formatNumberedSource(fsSource)}`,
      );
      shaderPrograms.set(shaderId, fallbackProgramEntry);
      return;
    }

    const prog = gl.createProgram();
    if (!prog) {
      gl.deleteShader(vs);
      gl.deleteShader(fs);
      shaderPrograms.set(shaderId, fallbackProgramEntry);
      return;
    }
    gl.attachShader(prog, vs);
    gl.attachShader(prog, fs);
    gl.linkProgram(prog);
    gl.deleteShader(vs);
    gl.deleteShader(fs);

    if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) {
      const log = gl.getProgramInfoLog(prog);
      gl.deleteProgram(prog);
      console.error(
        `[WebGL2] Program link failed for '${name}': ${log}`,
        `\nVS:\n${formatNumberedSource(vsSource)}`,
        `\nFS:\n${formatNumberedSource(fsSource)}`,
      );
      shaderPrograms.set(shaderId, fallbackProgramEntry);
      return;
    }

    const globalIdx = gl.getUniformBlockIndex(prog, 'g_GlobalUniforms');
    if (globalIdx !== gl.INVALID_INDEX) {
      gl.uniformBlockBinding(prog, globalIdx, 0);
    }

    const customUbos: Array<{ slot: number; blockId: number }> = [];
    for (const ubo of customUboBindings) {
      const idx = gl.getUniformBlockIndex(prog, ubo.blockName);
      if (idx !== gl.INVALID_INDEX) {
        const slot = 1 + customUbos.length;
        gl.uniformBlockBinding(prog, idx, slot);
        customUbos.push({ slot, blockId: ubo.blockId });
      }
    }

    gl.useProgram(prog);
    boundProgram = prog;
    for (const tex of textureBindings) {
      const loc = gl.getUniformLocation(prog, tex.uniformName);
      if (loc !== null) {
        gl.uniform1i(loc, tex.unit);
      }
    }

    shaderPrograms.set(shaderId, { prog, customUbos, isFallback: false });
  } catch (err) {
    console.error(
      `[WebGL2] Vertex shader compile failed for '${name}':`,
      (err as Error).message,
      `\n${formatNumberedSource(vsSource)}`,
    );
    shaderPrograms.set(shaderId, fallbackProgramEntry);
  }
}

function deleteShaderProgram(shaderId: number): void {
  if (!gl) return;
  const entry = shaderPrograms.get(shaderId);
  if (!entry) return;
  shaderPrograms.delete(shaderId);
  if (!entry.isFallback) {
    if (boundProgram === entry.prog) {
      boundProgram = null;
    }
    gl.deleteProgram(entry.prog);
  }
}

function alignUp(value: number, alignment: number): number {
  return (value + alignment - 1) & ~(alignment - 1);
}

function ensureQuadEboCapacity(minQuads: number): void {
  if (!gl || minQuads <= quadEboCapacityQuads) return;
  let newQuads = Math.max(16384, quadEboCapacityQuads || 16384);
  while (newQuads < minQuads) newQuads *= 2;

  const indices = new Uint32Array(newQuads * 6);
  for (let q = 0; q < newQuads; q++) {
    const v = q * 4;
    const i = q * 6;
    indices[i] = v;
    indices[i + 1] = v + 1;
    indices[i + 2] = v + 3;
    indices[i + 3] = v + 2;
    indices[i + 4] = v + 3;
    indices[i + 5] = v + 1;
  }

  if (!quadEbo) {
    quadEbo = gl.createBuffer();
  }
  gl.bindVertexArray(null);
  boundVao = null;
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, quadEbo);
  gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, indices, gl.STATIC_DRAW);
  quadEboCapacityQuads = newQuads;
}

function registerVertexLayout(layoutId: number, stride: number, attributes: RenderVertexAttribute[]): void {
  if (!gl) return;
  const existing = vaos.get(layoutId);
  if (existing) {
    if (boundVao === existing) {
      boundVao = null;
    }
    gl.deleteVertexArray(existing);
  }
  const newVao = gl.createVertexArray();
  if (!newVao) return;
  gl.bindVertexArray(newVao);
  gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, quadEbo);
  for (const attr of attributes) {
    gl.enableVertexAttribArray(attr.location);
    gl.vertexAttribPointer(attr.location, attr.count, attr.glType, attr.normalized, stride, attr.offset);
  }
  gl.bindVertexArray(null);
  boundVao = null;
  vaos.set(layoutId, newVao);
  vaoStrides.set(layoutId, stride);
}

function resetGlStateCaches(): void {
  boundProgram = null;
  boundVao = null;
  boundGlobalUboOffset = -1;
  boundGlobalUboSize = -1;
  boundCustomUboBufs.clear();
  glScissorEnabled = null;
  glBlendDisabled = null;
  glBlendSrcC = -1;
  glBlendDstC = -1;
  glBlendSrcA = -1;
  glBlendDstA = -1;
  glBlendRgbEq = -1;
  glBlendAlphaEq = -1;
  glMaskR = null;
  glMaskG = null;
  glMaskB = null;
  glMaskA = null;
  glDepthTest = null;
  glDepthWrite = null;
  glDepthFunc = -1;
  glStencilTest = null;
  glStencilFunc = -1;
  glStencilRef = -1;
  glStencilMask = -1;
  glStencilFail = -1;
  glStencilZFail = -1;
  glStencilPass = -1;
}

export function initWebGL(width: number, height: number): void {
  if (!canvas) canvas = document.getElementById('gameCanvas') as HTMLCanvasElement | null;
  if (!canvas) throw new Error('Canvas #gameCanvas not found.');

  gl = canvas.getContext('webgl2', {
    alpha: false,
    antialias: false,
    depth: true,
    stencil: true,
    desynchronized: false,
    powerPreference: 'high-performance',
  });
  if (!gl) throw new Error('WebGL 2 is not available.');

  hasColorBufferFloat = Boolean(
    gl.getExtension('EXT_color_buffer_float') || gl.getExtension('EXT_color_buffer_half_float'),
  );
  resetGlStateCaches();
  shaderPrograms.clear();
  namedUbos.clear();
  vaos.clear();
  vaoStrides.clear();
  vaoStrides.set(0, 60);
  textureFormats.clear();
  fallbackProgramEntry = buildFallbackProgram(gl);

  uboAlign = Math.max(256, Number(gl.getParameter(gl.UNIFORM_BUFFER_OFFSET_ALIGNMENT)) || 256);
  globalUboCapacity = 1024 * 1024;
  globalUboWriteOffset = 0;
  currentGlobalUboOffset = 0;
  currentGlobalUboRange = Math.max(512, uboAlign);
  globalUbo = gl.createBuffer();
  gl.bindBuffer(gl.UNIFORM_BUFFER, globalUbo);
  gl.bufferData(gl.UNIFORM_BUFFER, globalUboCapacity, gl.STREAM_DRAW);
  gl.bindBufferRange(gl.UNIFORM_BUFFER, 0, globalUbo, 0, currentGlobalUboRange);
  boundGlobalUboOffset = 0;
  boundGlobalUboSize = currentGlobalUboRange;

  customUbo = gl.createBuffer();
  gl.bindBuffer(gl.UNIFORM_BUFFER, customUbo);
  gl.bufferData(gl.UNIFORM_BUFFER, customUboCapacity, gl.DYNAMIC_DRAW);
  gl.bindBufferBase(gl.UNIFORM_BUFFER, 1, customUbo);

  quadEbo = null;
  quadEboCapacityQuads = 0;
  ensureQuadEboCapacity(16384);

  vao = gl.createVertexArray();
  gl.bindVertexArray(vao);

  vboByteCapacity = 4 * 1024 * 1024;
  vboWriteOffset = 0;
  vbo = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
  gl.bufferData(gl.ARRAY_BUFFER, vboByteCapacity, gl.STREAM_DRAW);
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, quadEbo);

  const stride = 60; // TexturedVertex2D = 15 floats
  gl.enableVertexAttribArray(0);
  gl.vertexAttribPointer(0, 2, gl.FLOAT, false, stride, 0);
  gl.enableVertexAttribArray(1);
  gl.vertexAttribPointer(1, 4, gl.FLOAT, false, stride, 8);
  gl.enableVertexAttribArray(2);
  gl.vertexAttribPointer(2, 2, gl.FLOAT, false, stride, 24);
  gl.enableVertexAttribArray(3);
  gl.vertexAttribPointer(3, 4, gl.FLOAT, false, stride, 32);
  gl.enableVertexAttribArray(4);
  gl.vertexAttribPointer(4, 2, gl.FLOAT, false, stride, 48);
  gl.enableVertexAttribArray(5);
  gl.vertexAttribPointer(5, 1, gl.FLOAT, false, stride, 56);

  gl.bindVertexArray(null);
  boundVao = null;
  resizeWebGL(width, height);
}

export function resizeWebGL(width: number, height: number): void {
  if (!canvas || !gl) return;
  const newW = Math.max(320, width);
  const newH = Math.max(240, height);
  if (canvas.width !== newW || canvas.height !== newH) {
    canvas.width = newW;
    canvas.height = newH;
  }
  if (activeFboId === 0) {
    lastViewport = { x: 0, y: 0, w: canvas.width, h: canvas.height };
    applyViewport();
  }
}

export function clear(
  r: number,
  g: number,
  b: number,
  a: number,
  depth: number,
  stencil: number,
  clearDepth: boolean,
  clearStencil: boolean,
): void {
  if (!gl) return;
  let mask = gl.COLOR_BUFFER_BIT;
  gl.clearColor(r, g, b, a);
  if (clearDepth) {
    gl.clearDepth(depth);
    mask |= gl.DEPTH_BUFFER_BIT;
  }
  if (clearStencil) {
    gl.clearStencil(stencil);
    mask |= gl.STENCIL_BUFFER_BIT;
  }
  gl.clear(mask);
}

export function setViewport(x: number, y: number, width: number, height: number): void {
  if (!gl) return;
  lastViewport = { x, y, w: Math.max(1, width), h: Math.max(1, height) };
  applyViewport();
}

export function setScissorState(enabled: boolean): void {
  if (!gl || glScissorEnabled === enabled) return;
  glScissorEnabled = enabled;
  if (enabled) gl.enable(gl.SCISSOR_TEST);
  else gl.disable(gl.SCISSOR_TEST);
}

export function setScissor(x: number, y: number, width: number, height: number): void {
  if (!gl) return;
  const w = Math.max(0, width);
  const h = Math.max(0, height);
  if (lastScissor.x === x && lastScissor.y === y && lastScissor.w === w && lastScissor.h === h) return;
  lastScissor = { x, y, w, h };
  applyScissor();
}

export function setBlend(
  blendingDisabled: boolean,
  srcColor: number,
  dstColor: number,
  srcAlpha: number,
  dstAlpha: number,
  rgbEq: number,
  alphaEq: number,
): void {
  if (!gl) return;
  if (glBlendDisabled !== blendingDisabled) {
    glBlendDisabled = blendingDisabled;
    if (blendingDisabled) {
      gl.disable(gl.BLEND);
      return;
    }
    gl.enable(gl.BLEND);
  } else if (blendingDisabled) {
    return;
  }

  if (glBlendSrcC !== srcColor || glBlendDstC !== dstColor || glBlendSrcA !== srcAlpha || glBlendDstA !== dstAlpha) {
    glBlendSrcC = srcColor;
    glBlendDstC = dstColor;
    glBlendSrcA = srcAlpha;
    glBlendDstA = dstAlpha;
    gl.blendFuncSeparate(srcColor, dstColor, srcAlpha, dstAlpha);
  }
  if (glBlendRgbEq !== rgbEq || glBlendAlphaEq !== alphaEq) {
    glBlendRgbEq = rgbEq;
    glBlendAlphaEq = alphaEq;
    gl.blendEquationSeparate(rgbEq, alphaEq);
  }
}

export function setBlendMask(r: boolean, g: boolean, b: boolean, a: boolean): void {
  if (!gl) return;
  if (glMaskR === r && glMaskG === g && glMaskB === b && glMaskA === a) return;
  glMaskR = r;
  glMaskG = g;
  glMaskB = b;
  glMaskA = a;
  gl.colorMask(r, g, b, a);
}

function resolveTextureFormat(context: WebGL2RenderingContext, pixelFormat: number): {
  internalFormat: number;
  format: number;
  type: number;
} {
  if (pixelFormat === 1) {
    if (hasColorBufferFloat) {
      return { internalFormat: context.R16F, format: context.RED, type: context.HALF_FLOAT };
    }
    return { internalFormat: context.R8, format: context.RED, type: context.UNSIGNED_BYTE };
  }
  if (pixelFormat === 2) {
    return { internalFormat: context.R8, format: context.RED, type: context.UNSIGNED_BYTE };
  }
  return { internalFormat: context.RGBA8, format: context.RGBA, type: context.UNSIGNED_BYTE };
}

function createTextureWithId(id: number, width: number, height: number, filteringMode: number, pixelFormat = 0): number {
  if (!gl || id <= 0) return 0;
  if (id >= nextTextureId) nextTextureId = id + 1;
  const tex = gl.createTexture();
  if (!tex) return 0;
  const clampedW = Math.max(1, width);
  const clampedH = Math.max(1, height);
  textures.set(id, tex);
  textureFormats.set(id, pixelFormat);
  textureDimensions.set(id, { width: clampedW, height: clampedH });
  bumpTextureLifecycle(id);

  const fmt = resolveTextureFormat(gl, pixelFormat);
  gl.activeTexture(gl.TEXTURE0);
  gl.bindTexture(gl.TEXTURE_2D, tex);
  const filter = filteringMode === 1 ? gl.NEAREST : gl.LINEAR;
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, filter);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, filter);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  gl.texImage2D(gl.TEXTURE_2D, 0, fmt.internalFormat, clampedW, clampedH, 0, fmt.format, fmt.type, null);
  syncTextureUnit(0);
  return id;
}

export function createTexture(width: number, height: number, filteringMode: number): number {
  if (!gl) return 0;
  return createTextureWithId(nextTextureId++, width, height, filteringMode, 0);
}

export function resizeTexture(textureId: number, width: number, height: number): void {
  if (!gl) return;
  const tex = textures.get(textureId);
  if (!tex) return;
  const clampedW = Math.max(1, width);
  const clampedH = Math.max(1, height);
  textureDimensions.set(textureId, { width: clampedW, height: clampedH });
  bumpTextureLifecycle(textureId);
  const fmt = resolveTextureFormat(gl, textureFormats.get(textureId) || 0);
  gl.activeTexture(gl.TEXTURE0);
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.texImage2D(gl.TEXTURE_2D, 0, fmt.internalFormat, clampedW, clampedH, 0, fmt.format, fmt.type, null);
  syncTextureUnit(0);
}

function uploadTextureSlice(textureId: number, x: number, y: number, width: number, height: number, u8Slice: Uint8Array): void {
  if (!gl) return;
  const tex = textures.get(textureId);
  if (!tex) return;
  const dims = textureDimensions.get(textureId);
  const isFullOverwrite = dims != null && x === 0 && y === 0 && width >= dims.width && height >= dims.height;
  if (isFullOverwrite) {
    bumpTextureLifecycle(textureId);
  } else {
    bumpTextureRegion(textureId, `${x}:${y}:${width}:${height}`);
  }
  const pixelFormat = textureFormats.get(textureId) ?? 0;
  const bytesPerPixel = pixelFormat === 2 ? 1 : 4;
  const expectedBytes = width * height * bytesPerPixel;
  if (u8Slice.byteLength < expectedBytes) {
    console.warn(`[WebGL2 uploadTexture] buffer too small: got ${u8Slice.byteLength}, expected ${expectedBytes}`);
    return;
  }
  const slice = u8Slice.byteLength === expectedBytes ? u8Slice : u8Slice.subarray(0, expectedBytes);
  const glFormat = pixelFormat === 2 ? gl.RED : gl.RGBA;

  gl.activeTexture(gl.TEXTURE0);
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
  gl.texSubImage2D(gl.TEXTURE_2D, 0, x, y, width, height, glFormat, gl.UNSIGNED_BYTE, slice);
  syncTextureUnit(0);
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
  if (!gl || encodedSlice.byteLength === 0 || x < 0 || y < 0) return;
  const targetTex = textures.get(textureId);
  if (!targetTex) return;

  const dims = textureDimensions.get(textureId);
  const isFullOverwrite =
    dims != null &&
    x === 0 &&
    y === 0 &&
    (width <= 0 || width >= dims.width) &&
    (height <= 0 || height >= dims.height);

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
      if (!gl || gl.isContextLost()) return;
      if (textures.get(textureId) !== targetTex) return;
      if (textureLifecycleGenerations.get(textureId) !== expectedLifecycleGen) return;
      if (regionKey !== null) {
        if (textureRegionGenerations.get(textureId)?.get(regionKey) !== expectedRegionGen) return;
        clearTextureRegionIfCurrent(textureId, regionKey, expectedRegionGen);
      }

      const currentDims = textureDimensions.get(textureId);
      const maxW = currentDims ? Math.max(0, currentDims.width - x) : bitmap.width;
      const maxH = currentDims ? Math.max(0, currentDims.height - y) : bitmap.height;
      const reqW = width > 0 ? width : bitmap.width;
      const reqH = height > 0 ? height : bitmap.height;
      const uploadW = Math.min(bitmap.width, reqW, maxW);
      const uploadH = Math.min(bitmap.height, reqH, maxH);
      if (uploadW <= 0 || uploadH <= 0) return;

      gl.activeTexture(gl.TEXTURE0);
      gl.bindTexture(gl.TEXTURE_2D, targetTex);
      gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
      gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, 0);
      gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, 0);
      gl.pixelStorei(gl.UNPACK_COLORSPACE_CONVERSION_WEBGL, gl.NONE);
      gl.texSubImage2D(gl.TEXTURE_2D, 0, x, y, uploadW, uploadH, gl.RGBA, gl.UNSIGNED_BYTE, bitmap);
      syncTextureUnit(0);
    },
    'WebGL2',
    textureId,
  );
}

export function uploadTexture(textureId: number, x: number, y: number, width: number, height: number, rgbaBytes: WasmMemoryView): void {
  if (!gl) return;
  const tmp = new Uint8Array(rgbaBytes.byteLength);
  rgbaBytes.copyTo(tmp);
  uploadTextureSlice(textureId, x, y, width, height, tmp);
}

function uploadVideoTextureFrame(textureId: number, videoId: number): void {
  if (!gl || gl.isContextLost()) return;
  const tex = textures.get(textureId);
  if (!tex) {
    if (!webglVideoSkipWarned.has(videoId)) {
      webglVideoSkipWarned.add(videoId);
      console.warn(`[OsuWasm.Video] WebGL2 upload skipped for tex=${textureId} video=${videoId}: missing GL texture.`);
    }
    return;
  }

  const videoEl = getVideoElementForUpload(videoId);
  if (!videoEl) {
    if (!webglVideoSkipWarned.has(videoId)) {
      webglVideoSkipWarned.add(videoId);
      console.warn(`[OsuWasm.Video] WebGL2 upload skipped for tex=${textureId} video=${videoId}: video element not ready for upload.`);
    }
    return;
  }

  const vw = videoEl.videoWidth;
  const vh = videoEl.videoHeight;
  if (vw <= 0 || vh <= 0) return;

  bumpTextureLifecycle(textureId);
  const dims = textureDimensions.get(textureId);
  const sameSize = dims && dims.width === vw && dims.height === vh && (textureFormats.get(textureId) ?? 0) === 0;

  gl.activeTexture(gl.TEXTURE0);
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
  gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, 0);
  gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, 0);
  gl.pixelStorei(gl.UNPACK_COLORSPACE_CONVERSION_WEBGL, gl.NONE);

  let uploaded = false;
  try {
    if (sameSize) {
      gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, gl.RGBA, gl.UNSIGNED_BYTE, videoEl);
    } else {
      textureFormats.set(textureId, 0);
      textureDimensions.set(textureId, { width: vw, height: vh });
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, videoEl);
    }
    uploaded = true;
  } catch (err) {
    if (!webglVideoScratchWarned) {
      webglVideoScratchWarned = true;
      console.warn('[OsuWasm.Video] WebGL2 direct video upload failed; falling back to 2D canvas drawImage.', err);
    }
    const scratch = drawVideoToScratchCanvas(videoEl, vw, vh);
    if (scratch) {
      textureFormats.set(textureId, 0);
      textureDimensions.set(textureId, { width: vw, height: vh });
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, scratch);
      uploaded = true;
    }
  }

  if (uploaded) {
    markVideoFrameUploaded(videoId, 'WebGL2');
  }

  syncTextureUnit(0);
}

export function bindTexture(textureId: number, unit: number): void {
  if (!gl) return;
  if (unit >= 0 && unit < boundTextureIds.length) {
    boundTextureIds[unit] = textureId;
  }
  syncTextureUnit(unit);
}

export function deleteTexture(textureId: number): void {
  if (!gl) return;
  for (let u = 0; u < boundTextureIds.length; u++) {
    if (boundTextureIds[u] === textureId) {
      boundTextureIds[u] = 0;
    }
  }
  textureFormats.delete(textureId);
  textureDimensions.delete(textureId);
  textureLifecycleGenerations.delete(textureId);
  textureRegionGenerations.delete(textureId);
  const tex = textures.get(textureId);
  if (tex) {
    gl.deleteTexture(tex);
    textures.delete(textureId);
  }
}

function createFrameBufferWithId(id: number, textureId: number, withDepthStencil: boolean): number {
  if (!gl || id <= 0) return 0;
  const tex = textures.get(textureId);
  if (!tex) return 0;
  if (id >= nextFboId) nextFboId = id + 1;

  const fbo = gl.createFramebuffer();
  if (!fbo) return 0;
  gl.bindFramebuffer(gl.FRAMEBUFFER, fbo);
  gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex, 0);

  let rbo: WebGLRenderbuffer | null = null;
  if (withDepthStencil) {
    rbo = gl.createRenderbuffer();
    gl.bindRenderbuffer(gl.RENDERBUFFER, rbo);
    gl.renderbufferStorage(gl.RENDERBUFFER, gl.DEPTH24_STENCIL8, 1, 1);
    gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.DEPTH_STENCIL_ATTACHMENT, gl.RENDERBUFFER, rbo);
  }

  let fbStatus = gl.checkFramebufferStatus(gl.FRAMEBUFFER);
  if (fbStatus !== gl.FRAMEBUFFER_COMPLETE && (textureFormats.get(textureId) || 0) === 1) {
    console.warn(`[WebGL2] R16F framebuffer incomplete (0x${fbStatus.toString(16)}); downgrading texId=${textureId} to R8.`);
    textureFormats.set(textureId, 2);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.R8, 1, 1, 0, gl.RED, gl.UNSIGNED_BYTE, null);
    syncTextureUnit(0);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex, 0);
    fbStatus = gl.checkFramebufferStatus(gl.FRAMEBUFFER);
    if (fbStatus !== gl.FRAMEBUFFER_COMPLETE) {
      console.warn(`[WebGL2] Downgraded R8 framebuffer still incomplete: 0x${fbStatus.toString(16)}`);
    }
  }

  gl.bindFramebuffer(gl.FRAMEBUFFER, activeFboId ? (frameBuffers.get(activeFboId)?.fbo || null) : null);
  frameBuffers.set(id, { fbo, rbo, texId: textureId, width: 1, height: 1 });
  return id;
}

export function createFrameBuffer(textureId: number, withDepthStencil: boolean): number {
  if (!gl) return 0;
  return createFrameBufferWithId(nextFboId++, textureId, withDepthStencil);
}

export function resizeFrameBuffer(fboId: number, _textureId: number, width: number, height: number, withDepthStencil: boolean): void {
  if (!gl) return;
  const entry = frameBuffers.get(fboId);
  if (!entry) return;
  const w = Math.max(1, width);
  const h = Math.max(1, height);
  entry.width = w;
  entry.height = h;
  if (withDepthStencil && entry.rbo) {
    gl.bindRenderbuffer(gl.RENDERBUFFER, entry.rbo);
    gl.renderbufferStorage(gl.RENDERBUFFER, gl.DEPTH24_STENCIL8, w, h);
  }
  if (activeFboId === fboId) {
    applyViewport();
    applyScissor();
  }
}

export function bindFrameBuffer(fboId: number): void {
  if (!gl) return;
  const prevFboTexId = getActiveFboTexId();
  activeFboId = fboId;
  if (fboId === 0) {
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
  } else {
    const entry = frameBuffers.get(fboId);
    gl.bindFramebuffer(gl.FRAMEBUFFER, entry ? entry.fbo : null);
  }
  const newFboTexId = getActiveFboTexId();
  if (prevFboTexId !== newFboTexId) {
    for (let u = 0; u < boundTextureIds.length; u++) {
      const tid = boundTextureIds[u];
      if (tid !== 0 && (tid === prevFboTexId || tid === newFboTexId)) {
        syncTextureUnit(u);
      }
    }
    gl.activeTexture(gl.TEXTURE0);
  }
  applyViewport();
  applyScissor();
}

export function deleteFrameBuffer(fboId: number): void {
  if (!gl) return;
  const entry = frameBuffers.get(fboId);
  if (!entry) return;
  if (activeFboId === fboId) {
    activeFboId = 0;
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    syncAllTextureUnits();
    applyViewport();
    applyScissor();
  }
  if (entry.rbo) gl.deleteRenderbuffer(entry.rbo);
  gl.deleteFramebuffer(entry.fbo);
  frameBuffers.delete(fboId);
}

export function useShader(shaderId: number): void {
  activeShaderId = shaderId;
}

function setDepthInfo(depthTest: boolean, writeDepth: boolean, glFunc: number): void {
  if (!gl) return;
  if (glDepthTest !== depthTest) {
    glDepthTest = depthTest;
    if (depthTest) {
      gl.enable(gl.DEPTH_TEST);
    } else {
      gl.disable(gl.DEPTH_TEST);
    }
  }
  if (depthTest && glDepthFunc !== glFunc) {
    glDepthFunc = glFunc;
    gl.depthFunc(glFunc);
  }
  if (glDepthWrite !== writeDepth) {
    glDepthWrite = writeDepth;
    gl.depthMask(writeDepth);
  }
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
  if (!gl) return;
  if (glStencilTest !== stencilTest) {
    glStencilTest = stencilTest;
    if (stencilTest) {
      gl.enable(gl.STENCIL_TEST);
    } else {
      gl.disable(gl.STENCIL_TEST);
    }
  }
  if (stencilTest) {
    if (glStencilFunc !== glFunc || glStencilRef !== testValue || glStencilMask !== mask) {
      glStencilFunc = glFunc;
      glStencilRef = testValue;
      glStencilMask = mask;
      gl.stencilFunc(glFunc, testValue, mask);
    }
    if (glStencilFail !== failOp || glStencilZFail !== zFailOp || glStencilPass !== passOp) {
      glStencilFail = failOp;
      glStencilZFail = zFailOp;
      glStencilPass = passOp;
      gl.stencilOp(failOp, zFailOp, passOp);
    }
  }
}

function ensureNamedUbo(blockId: number, minCapacity = 256): NamedUboEntry {
  if (!gl) throw new Error('WebGL2 is not initialized');
  let entry = namedUbos.get(blockId);
  if (!entry) {
    const cap = Math.max(256, minCapacity);
    const buf = gl.createBuffer();
    if (!buf) throw new Error('Unable to allocate WebGLBuffer');
    gl.bindBuffer(gl.UNIFORM_BUFFER, buf);
    gl.bufferData(gl.UNIFORM_BUFFER, cap, gl.DYNAMIC_DRAW);
    entry = { buf, capacity: cap };
    namedUbos.set(blockId, entry);
  } else if (minCapacity > entry.capacity) {
    let newCap = entry.capacity;
    while (newCap < minCapacity) newCap *= 2;
    gl.bindBuffer(gl.UNIFORM_BUFFER, entry.buf);
    gl.bufferData(gl.UNIFORM_BUFFER, newCap, gl.DYNAMIC_DRAW);
    entry.capacity = newCap;
  }
  return entry;
}

function updateGlobalUniformsSlice(u8Slice: Uint8Array): void {
  if (!gl) return;
  const len = u8Slice.byteLength;
  const rangeSize = Math.max(512, alignUp(len, uboAlign));
  if (rangeSize > globalUboCapacity) {
    while (globalUboCapacity < rangeSize) globalUboCapacity *= 2;
    gl.bindBuffer(gl.UNIFORM_BUFFER, globalUbo);
    gl.bufferData(gl.UNIFORM_BUFFER, globalUboCapacity, gl.STREAM_DRAW);
    globalUboWriteOffset = 0;
  } else if (globalUboWriteOffset + rangeSize > globalUboCapacity) {
    gl.bindBuffer(gl.UNIFORM_BUFFER, globalUbo);
    gl.bufferData(gl.UNIFORM_BUFFER, globalUboCapacity, gl.STREAM_DRAW);
    globalUboWriteOffset = 0;
  }

  const offset = globalUboWriteOffset;
  gl.bindBuffer(gl.UNIFORM_BUFFER, globalUbo);
  gl.bufferSubData(gl.UNIFORM_BUFFER, offset, u8Slice);
  currentGlobalUboOffset = offset;
  currentGlobalUboRange = rangeSize;
  globalUboWriteOffset += rangeSize;
}

function updateNamedUniformsSlice(blockId: number, u8Slice: Uint8Array): void {
  if (!gl) return;
  if (blockId === 0) {
    updateGlobalUniformsSlice(u8Slice);
    return;
  }
  const entry = ensureNamedUbo(blockId, u8Slice.byteLength);
  gl.bindBuffer(gl.UNIFORM_BUFFER, entry.buf);
  gl.bufferSubData(gl.UNIFORM_BUFFER, 0, u8Slice);
}

export function updateGlobalUniforms(std140Bytes: WasmMemoryView): void {
  if (!gl) return;
  const len = std140Bytes.byteLength;
  if (len > globalUboScratch.byteLength) {
    globalUboScratch = new Uint8Array(len);
  }
  std140Bytes.copyTo(globalUboScratch);
  updateGlobalUniformsSlice(globalUboScratch.subarray(0, len));
}

function updateCustomUniformsSlice(u8Slice: Uint8Array): void {
  if (!gl) return;
  const len = u8Slice.byteLength;
  if (len > customUboCapacity) {
    customUboCapacity = len;
    customUboScratch = new Uint8Array(len);
    gl.bindBuffer(gl.UNIFORM_BUFFER, customUbo);
    gl.bufferData(gl.UNIFORM_BUFFER, len, gl.DYNAMIC_DRAW);
  }
  gl.bindBuffer(gl.UNIFORM_BUFFER, customUbo);
  gl.bufferSubData(gl.UNIFORM_BUFFER, 0, u8Slice);
}

export function updateCustomUniforms(std140Bytes: WasmMemoryView): void {
  if (!gl) return;
  const len = std140Bytes.byteLength;
  if (len > customUboCapacity) {
    customUboCapacity = len;
    customUboScratch = new Uint8Array(len);
    gl.bindBuffer(gl.UNIFORM_BUFFER, customUbo);
    gl.bufferData(gl.UNIFORM_BUFFER, len, gl.DYNAMIC_DRAW);
  }
  std140Bytes.copyTo(customUboScratch);
  updateCustomUniformsSlice(customUboScratch.subarray(0, len));
}

function bindProgramAndUniforms(layoutId: number): void {
  if (!gl) return;
  const progEntry = shaderPrograms.get(activeShaderId) || fallbackProgramEntry;
  if (!progEntry) return;

  if (boundProgram !== progEntry.prog) {
    gl.useProgram(progEntry.prog);
    boundProgram = progEntry.prog;
  }

  if (boundGlobalUboOffset !== currentGlobalUboOffset || boundGlobalUboSize !== currentGlobalUboRange) {
    gl.bindBufferRange(gl.UNIFORM_BUFFER, 0, globalUbo, currentGlobalUboOffset, currentGlobalUboRange);
    boundGlobalUboOffset = currentGlobalUboOffset;
    boundGlobalUboSize = currentGlobalUboRange;
  }

  for (const ubo of progEntry.customUbos) {
    const uboEntry = ensureNamedUbo(ubo.blockId, 256);
    if (boundCustomUboBufs.get(ubo.slot) !== uboEntry.buf) {
      gl.bindBufferBase(gl.UNIFORM_BUFFER, ubo.slot, uboEntry.buf);
      boundCustomUboBufs.set(ubo.slot, uboEntry.buf);
    }
  }

  const targetVao = vaos.get(layoutId) || vao;
  if (boundVao !== targetVao) {
    gl.bindVertexArray(targetVao);
    boundVao = targetVao;
  }
}

function drawVerticesSlice(layoutId: number, u8Slice: Uint8Array, vertexCount: number, topology: number): void {
  if (!gl || vertexCount <= 0) return;

  const stride = vaoStrides.get(layoutId) ?? 60;
  const neededBytes = u8Slice.byteLength;

  const rem = vboWriteOffset % stride;
  if (rem !== 0) {
    vboWriteOffset += stride - rem;
  }

  gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
  if (neededBytes > vboByteCapacity) {
    while (vboByteCapacity < neededBytes) vboByteCapacity *= 2;
    gl.bufferData(gl.ARRAY_BUFFER, vboByteCapacity, gl.STREAM_DRAW);
    vboWriteOffset = 0;
  } else if (vboWriteOffset + neededBytes > vboByteCapacity) {
    gl.bufferData(gl.ARRAY_BUFFER, vboByteCapacity, gl.STREAM_DRAW);
    vboWriteOffset = 0;
  }

  const firstVertex = vboWriteOffset / stride;
  gl.bufferSubData(gl.ARRAY_BUFFER, vboWriteOffset, u8Slice);
  vboWriteOffset += neededBytes;

  bindProgramAndUniforms(layoutId);

  // osu.Framework.Graphics.Rendering.PrimitiveTopology:
  // 0 = Points, 1 = Lines, 2 = LineStrip, 3 = Triangles, 4 = TriangleStrip
  let mode: number = gl.TRIANGLES;
  if (topology === 0) mode = gl.POINTS;
  else if (topology === 1) mode = gl.LINES;
  else if (topology === 2) mode = gl.LINE_STRIP;
  else if (topology === 4) mode = gl.TRIANGLE_STRIP;

  gl.drawArrays(mode, firstVertex, vertexCount);
}

function drawIndexedQuadsSlice(layoutId: number, u8Slice: Uint8Array, quadCount: number): void {
  if (!gl || quadCount <= 0) return;

  const stride = vaoStrides.get(layoutId) ?? 60;
  const quadStride = stride * 4;
  const neededBytes = u8Slice.byteLength;

  const rem = vboWriteOffset % quadStride;
  if (rem !== 0) {
    vboWriteOffset += quadStride - rem;
  }

  if (neededBytes > vboByteCapacity) {
    while (vboByteCapacity < neededBytes) vboByteCapacity *= 2;
    gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
    gl.bufferData(gl.ARRAY_BUFFER, vboByteCapacity, gl.STREAM_DRAW);
    vboWriteOffset = 0;
  } else if (vboWriteOffset + neededBytes > vboByteCapacity) {
    gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
    gl.bufferData(gl.ARRAY_BUFFER, vboByteCapacity, gl.STREAM_DRAW);
    vboWriteOffset = 0;
  }

  const quadOffset = vboWriteOffset / quadStride;
  ensureQuadEboCapacity(quadOffset + quadCount);

  gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
  gl.bufferSubData(gl.ARRAY_BUFFER, vboWriteOffset, u8Slice);
  vboWriteOffset += neededBytes;

  bindProgramAndUniforms(layoutId);
  gl.drawElements(gl.TRIANGLES, quadCount * 6, gl.UNSIGNED_INT, quadOffset * 24);
}

export function drawVertices(vertexBytes: WasmMemoryView, vertexCount: number, topology: number): void {
  if (!gl || vertexCount <= 0) return;

  const neededBytes = vertexBytes.byteLength;
  if (neededBytes > stagingU8.byteLength) {
    let newCap = stagingU8.byteLength;
    while (newCap < neededBytes) newCap *= 2;
    stagingU8 = new Uint8Array(newCap);
  }

  vertexBytes.copyTo(stagingU8);
  drawVerticesSlice(0, stagingU8.subarray(0, neededBytes), vertexCount, topology);
}

const webglSink: RenderCommandSink = {
  resizeSurface: resizeWebGL,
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
  if (!gl) return;
  if (vbo && vboWriteOffset > 0) {
    gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
    gl.bufferData(gl.ARRAY_BUFFER, vboByteCapacity, gl.STREAM_DRAW);
    vboWriteOffset = 0;
  }
  executeRenderCommandStream(cmdBytes, webglSink, 'WebGL2');
}
