import type {
  RenderCommandSink,
  RenderTextureBinding,
  RenderUboBinding,
  RenderVertexAttribute,
  WasmMemoryView,
} from '../types.ts';

export const RenderOp = {
  ResizeSurface: 1,
  Clear: 2,
  SetViewport: 3,
  SetScissorState: 4,
  SetScissor: 5,
  SetBlend: 6,
  SetBlendMask: 7,
  CreateTexture: 8,
  ResizeTexture: 9,
  UploadTexture: 10,
  BindTexture: 11,
  DeleteTexture: 12,
  CreateFrameBuffer: 13,
  ResizeFrameBuffer: 14,
  BindFrameBuffer: 15,
  DeleteFrameBuffer: 16,
  UseShader: 17,
  UpdateGlobalUniforms: 18,
  UpdateNamedUniforms: 19,
  DrawVertices: 20,
  CreateShader: 21,
  DeleteShader: 22,
  RegisterVertexLayout: 23,
  SetDepthInfo: 24,
  SetStencilInfo: 25,
  DrawIndexedQuads: 26,
  UploadEncodedTexture: 27,
  UploadVideoTexture: 28,
} as const;

const textDecoder = new TextDecoder('utf-8');
let cmdScratchU8 = new Uint8Array(262144);
let cmdScratchView = new DataView(cmdScratchU8.buffer);

export function executeRenderCommandStream(cmdBytes: WasmMemoryView | null | undefined, sink: RenderCommandSink, backendTag: string): void {
  if (!cmdBytes) return;
  const len = cmdBytes.byteLength;
  if (len <= 0) return;

  if (len > cmdScratchU8.byteLength) {
    let newCap = cmdScratchU8.byteLength;
    while (newCap < len) newCap *= 2;
    cmdScratchU8 = new Uint8Array(newCap);
    cmdScratchView = new DataView(cmdScratchU8.buffer);
  }

  cmdBytes.copyTo(cmdScratchU8);
  const dv = cmdScratchView;
  const u8 = cmdScratchU8;
  let pos = 0;

  while (pos < len) {
    const op = u8[pos++];
    switch (op) {
      case RenderOp.ResizeSurface: {
        const w = dv.getInt32(pos, true);
        const h = dv.getInt32(pos + 4, true);
        pos += 8;
        sink.resizeSurface(w, h);
        break;
      }
      case RenderOp.Clear: {
        const r = dv.getFloat32(pos, true);
        const g = dv.getFloat32(pos + 4, true);
        const b = dv.getFloat32(pos + 8, true);
        const a = dv.getFloat32(pos + 12, true);
        const depth = dv.getFloat32(pos + 16, true);
        const stencil = dv.getInt32(pos + 20, true);
        const clearDepth = u8[pos + 24] !== 0;
        const clearStencil = u8[pos + 25] !== 0;
        pos += 26;
        sink.clear(r, g, b, a, depth, stencil, clearDepth, clearStencil);
        break;
      }
      case RenderOp.SetViewport: {
        const x = dv.getInt32(pos, true);
        const y = dv.getInt32(pos + 4, true);
        const w = dv.getInt32(pos + 8, true);
        const h = dv.getInt32(pos + 12, true);
        pos += 16;
        sink.setViewport(x, y, w, h);
        break;
      }
      case RenderOp.SetScissorState: {
        const enabled = u8[pos++] !== 0;
        sink.setScissorState(enabled);
        break;
      }
      case RenderOp.SetScissor: {
        const x = dv.getInt32(pos, true);
        const y = dv.getInt32(pos + 4, true);
        const w = dv.getInt32(pos + 8, true);
        const h = dv.getInt32(pos + 12, true);
        pos += 16;
        sink.setScissor(x, y, w, h);
        break;
      }
      case RenderOp.SetBlend: {
        const disabled = u8[pos] !== 0;
        const srcC = dv.getInt32(pos + 1, true);
        const dstC = dv.getInt32(pos + 5, true);
        const srcA = dv.getInt32(pos + 9, true);
        const dstA = dv.getInt32(pos + 13, true);
        const rgbEq = dv.getInt32(pos + 17, true);
        const alphaEq = dv.getInt32(pos + 21, true);
        pos += 25;
        sink.setBlend(disabled, srcC, dstC, srcA, dstA, rgbEq, alphaEq);
        break;
      }
      case RenderOp.SetBlendMask: {
        const r = u8[pos] !== 0;
        const g = u8[pos + 1] !== 0;
        const b = u8[pos + 2] !== 0;
        const a = u8[pos + 3] !== 0;
        pos += 4;
        sink.setBlendMask(r, g, b, a);
        break;
      }
      case RenderOp.CreateTexture: {
        const texId = dv.getInt32(pos, true);
        const w = dv.getInt32(pos + 4, true);
        const h = dv.getInt32(pos + 8, true);
        const filter = dv.getInt32(pos + 12, true);
        const pixelFormat = dv.getInt32(pos + 16, true);
        pos += 20;
        sink.createTextureWithId(texId, w, h, filter, pixelFormat);
        break;
      }
      case RenderOp.ResizeTexture: {
        const texId = dv.getInt32(pos, true);
        const w = dv.getInt32(pos + 4, true);
        const h = dv.getInt32(pos + 8, true);
        pos += 12;
        sink.resizeTexture(texId, w, h);
        break;
      }
      case RenderOp.UploadTexture: {
        const texId = dv.getInt32(pos, true);
        const x = dv.getInt32(pos + 4, true);
        const y = dv.getInt32(pos + 8, true);
        const w = dv.getInt32(pos + 12, true);
        const h = dv.getInt32(pos + 16, true);
        const byteLen = dv.getInt32(pos + 20, true);
        pos += 24;
        sink.uploadTextureSlice(texId, x, y, w, h, u8.subarray(pos, pos + byteLen));
        pos += byteLen;
        break;
      }
      case RenderOp.UploadEncodedTexture: {
        const texId = dv.getInt32(pos, true);
        const x = dv.getInt32(pos + 4, true);
        const y = dv.getInt32(pos + 8, true);
        const w = dv.getInt32(pos + 12, true);
        const h = dv.getInt32(pos + 16, true);
        const mimeId = u8[pos + 20];
        const byteLen = dv.getInt32(pos + 21, true);
        pos += 25;
        sink.uploadEncodedTextureSlice(texId, x, y, w, h, mimeId, u8.subarray(pos, pos + byteLen));
        pos += byteLen;
        break;
      }
      case RenderOp.UploadVideoTexture: {
        const texId = dv.getInt32(pos, true);
        const videoId = dv.getInt32(pos + 4, true);
        pos += 8;
        sink.uploadVideoTextureFrame(texId, videoId);
        break;
      }
      case RenderOp.BindTexture: {
        const texId = dv.getInt32(pos, true);
        const unit = dv.getInt32(pos + 4, true);
        pos += 8;
        sink.bindTexture(texId, unit);
        break;
      }
      case RenderOp.DeleteTexture: {
        const texId = dv.getInt32(pos, true);
        pos += 4;
        sink.deleteTexture(texId);
        break;
      }
      case RenderOp.CreateFrameBuffer: {
        const fboId = dv.getInt32(pos, true);
        const texId = dv.getInt32(pos + 4, true);
        const withDS = u8[pos + 8] !== 0;
        pos += 9;
        sink.createFrameBufferWithId(fboId, texId, withDS);
        break;
      }
      case RenderOp.ResizeFrameBuffer: {
        const fboId = dv.getInt32(pos, true);
        const texId = dv.getInt32(pos + 4, true);
        const w = dv.getInt32(pos + 8, true);
        const h = dv.getInt32(pos + 12, true);
        const withDS = u8[pos + 16] !== 0;
        pos += 17;
        sink.resizeFrameBuffer(fboId, texId, w, h, withDS);
        break;
      }
      case RenderOp.BindFrameBuffer: {
        const fboId = dv.getInt32(pos, true);
        pos += 4;
        sink.bindFrameBuffer(fboId);
        break;
      }
      case RenderOp.DeleteFrameBuffer: {
        const fboId = dv.getInt32(pos, true);
        pos += 4;
        sink.deleteFrameBuffer(fboId);
        break;
      }
      case RenderOp.UseShader: {
        const shaderId = dv.getInt32(pos, true);
        pos += 4;
        sink.useShader(shaderId);
        break;
      }
      case RenderOp.UpdateGlobalUniforms: {
        const byteLen = dv.getInt32(pos, true);
        pos += 4;
        sink.updateGlobalUniformsSlice(u8.subarray(pos, pos + byteLen));
        pos += byteLen;
        break;
      }
      case RenderOp.UpdateNamedUniforms: {
        const blockId = dv.getInt32(pos, true);
        const byteLen = dv.getInt32(pos + 4, true);
        pos += 8;
        sink.updateNamedUniformsSlice(blockId, u8.subarray(pos, pos + byteLen));
        pos += byteLen;
        break;
      }
      case RenderOp.DrawVertices: {
        const layoutId = dv.getInt32(pos, true);
        const vertexCount = dv.getInt32(pos + 4, true);
        const topology = dv.getInt32(pos + 8, true);
        const byteLen = dv.getInt32(pos + 12, true);
        pos += 16;
        sink.drawVerticesSlice(layoutId, u8.subarray(pos, pos + byteLen), vertexCount, topology);
        pos += byteLen;
        break;
      }
      case RenderOp.DrawIndexedQuads: {
        const layoutId = dv.getInt32(pos, true);
        const quadCount = dv.getInt32(pos + 4, true);
        const byteLen = dv.getInt32(pos + 8, true);
        pos += 12;
        sink.drawIndexedQuadsSlice(layoutId, u8.subarray(pos, pos + byteLen), quadCount);
        pos += byteLen;
        break;
      }
      case RenderOp.CreateShader: {
        const shaderId = dv.getInt32(pos, true);
        pos += 4;
        const readStr = (): string => {
          const sLen = dv.getInt32(pos, true);
          pos += 4;
          const str = sLen > 0 ? textDecoder.decode(u8.subarray(pos, pos + sLen)) : '';
          pos += sLen;
          return str;
        };
        const name = readStr();
        const vsSource = readStr();
        const fsSource = readStr();
        const texCount = dv.getInt32(pos, true);
        pos += 4;
        const textureBindings: RenderTextureBinding[] = [];
        for (let i = 0; i < texCount; i++) {
          const uniformName = readStr();
          const unit = dv.getInt32(pos, true);
          pos += 4;
          textureBindings.push({ uniformName, unit });
        }
        const uboCount = dv.getInt32(pos, true);
        pos += 4;
        const customUboBindings: RenderUboBinding[] = [];
        for (let i = 0; i < uboCount; i++) {
          const blockName = readStr();
          const blockId = dv.getInt32(pos, true);
          pos += 4;
          customUboBindings.push({ blockName, blockId });
        }
        sink.createShaderProgram(shaderId, name, vsSource, fsSource, textureBindings, customUboBindings);
        break;
      }
      case RenderOp.DeleteShader: {
        const shaderId = dv.getInt32(pos, true);
        pos += 4;
        sink.deleteShaderProgram(shaderId);
        break;
      }
      case RenderOp.RegisterVertexLayout: {
        const layoutId = dv.getInt32(pos, true);
        const stride = dv.getInt32(pos + 4, true);
        const attrCount = dv.getInt32(pos + 8, true);
        pos += 12;
        const attributes: RenderVertexAttribute[] = [];
        for (let i = 0; i < attrCount; i++) {
          const location = dv.getInt32(pos, true);
          const count = dv.getInt32(pos + 4, true);
          const glType = dv.getInt32(pos + 8, true);
          const normalized = u8[pos + 12] !== 0;
          const offset = dv.getInt32(pos + 13, true);
          pos += 17;
          attributes.push({ location, count, glType, normalized, offset });
        }
        sink.registerVertexLayout(layoutId, stride, attributes);
        break;
      }
      case RenderOp.SetDepthInfo: {
        const depthTest = u8[pos] !== 0;
        const writeDepth = u8[pos + 1] !== 0;
        const glFunc = dv.getInt32(pos + 2, true);
        pos += 6;
        sink.setDepthInfo(depthTest, writeDepth, glFunc);
        break;
      }
      case RenderOp.SetStencilInfo: {
        const stencilTest = u8[pos] !== 0;
        const glFunc = dv.getInt32(pos + 1, true);
        const testValue = dv.getInt32(pos + 5, true);
        const mask = dv.getInt32(pos + 9, true);
        const failOp = dv.getInt32(pos + 13, true);
        const zFailOp = dv.getInt32(pos + 17, true);
        const passOp = dv.getInt32(pos + 21, true);
        pos += 25;
        sink.setStencilInfo(stencilTest, glFunc, testValue, mask, failOp, zFailOp, passOp);
        break;
      }
      default:
        console.warn(`[${backendTag} executeRenderCommands] Unknown opcode ${op} at offset ${pos - 1}/${len}`);
        return;
    }
  }
}
