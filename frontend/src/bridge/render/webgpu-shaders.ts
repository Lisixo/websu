type NagaModule = typeof import('naga-wasm');

let nagaMod: NagaModule | null = null;
let nagaInitPromise: Promise<void> | null = null;
const wgslCache = new Map<string, string>();

export const FALLBACK_VS_WGSL = /* wgsl */ `
struct GlobalUniforms {
  g_BackbufferDraw: u32,
  g_IsDepthRangeZeroToOne: u32,
  g_IsClipSpaceYInverted: u32,
  g_IsUvOriginTopLeft: u32,
  g_ProjMatrix: mat4x4<f32>,
  g_ToMaskingSpace: mat3x3<f32>,
  g_IsMasking: u32,
  g_CornerRadius: f32,
  g_CornerExponent: f32,
  g_MaskingRect: vec4<f32>,
  g_BorderThickness: f32,
  g_BorderColour: mat4x4<f32>,
  g_MaskingBlendRange: f32,
  g_AlphaExponent: f32,
  g_EdgeOffset: vec2<f32>,
  g_DiscardInner: u32,
  g_InnerCornerRadius: f32,
  g_WrapModeS: i32,
  g_WrapModeT: i32,
}

@group(0) @binding(0) var<uniform> global: GlobalUniforms;

struct VertexInput {
  @location(0) m_Position: vec2<f32>,
  @location(1) m_Colour: vec4<f32>,
  @location(2) m_TexCoord: vec2<f32>,
  @location(3) m_TexRect: vec4<f32>,
  @location(4) m_BlendRange: vec2<f32>,
  @location(5) m_BackbufferDrawDepth: f32,
}

struct VertexOutput {
  @location(0) v_MaskingPosition: vec2<f32>,
  @location(1) v_Colour: vec4<f32>,
  @location(2) v_TexCoord: vec2<f32>,
  @location(3) v_TexRect: vec4<f32>,
  @location(4) v_BlendRange: vec2<f32>,
  @builtin(position) gl_Position: vec4<f32>,
}

@vertex
fn main(in: VertexInput) -> VertexOutput {
  var out: VertexOutput;
  let mp = global.g_ToMaskingSpace * vec3<f32>(in.m_Position, 1.0);
  out.v_MaskingPosition = select(in.m_Position, mp.xy / mp.z, abs(mp.z) > 0.00001);
  out.v_Colour = in.m_Colour;
  out.v_TexCoord = in.m_TexCoord;
  out.v_TexRect = in.m_TexRect;
  out.v_BlendRange = in.m_BlendRange;
  var pos = global.g_ProjMatrix * vec4<f32>(in.m_Position, 1.0, 1.0);
  if (global.g_BackbufferDraw != 0u) {
    pos.z = in.m_BackbufferDrawDepth;
  }
  if (global.g_IsDepthRangeZeroToOne != 0u) {
    pos.z = pos.z * 0.5 + 0.5;
  }
  out.gl_Position = pos;
  return out;
}
`;

export const FALLBACK_FS_WGSL = /* wgsl */ `
@group(2) @binding(0) var m_Texture: texture_2d<f32>;
@group(2) @binding(1) var m_Sampler: sampler;

struct FragmentInput {
  @location(0) v_MaskingPosition: vec2<f32>,
  @location(1) v_Colour: vec4<f32>,
  @location(2) v_TexCoord: vec2<f32>,
  @location(3) v_TexRect: vec4<f32>,
  @location(4) v_BlendRange: vec2<f32>,
}

@fragment
fn main(in: FragmentInput) -> @location(0) vec4<f32> {
  return in.v_Colour * textureSample(m_Texture, m_Sampler, in.v_TexCoord);
}
`;

export async function ensureWebGPUShaderCompiler(): Promise<void> {
  if (nagaMod) return;
  if (!nagaInitPromise) {
    nagaInitPromise = (async () => {
      const [mod, wasmUrlMod] = await Promise.all([
        import('naga-wasm'),
        import('naga-wasm/naga_bg.wasm?url'),
      ]);
      await mod.init(wasmUrlMod.default);
      nagaMod = mod;
    })();
  }
  await nagaInitPromise;
}

export function compileGlsl450ToWgsl(stage: 'vertex' | 'fragment', glsl450: string): string {
  if (!glsl450) {
    return stage === 'vertex' ? FALLBACK_VS_WGSL : FALLBACK_FS_WGSL;
  }

  const key = `${stage}:${glsl450}`;
  const cached = wgslCache.get(key);
  if (cached) return cached;

  if (!nagaMod) {
    throw new Error('naga-wasm shader compiler has not been initialized.');
  }

  const translated = nagaMod.translate({
    from: 'glsl',
    source: glsl450,
    parse: { stage },
    to: 'wgsl',
  });
  const wgsl = stage === 'fragment' ? `diagnostic(off, derivative_uniformity);\n${translated}` : translated;
  wgslCache.set(key, wgsl);
  return wgsl;
}
