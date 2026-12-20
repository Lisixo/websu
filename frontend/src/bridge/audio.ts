import type { WasmMemoryView } from './types.ts';

interface AudioBufferEntry {
  id: number;
  audioBuffer: AudioBuffer | null;
  reversedBuffer: AudioBuffer | null;
  durationSec: number;
  sampleRate: number;
  channels: number;
  decodedSampleRate: number;
  decodedChannels: number;
  bitrateKbps: number;
  decoded: boolean;
}

interface AudioChannelState {
  id: number;
  bufferId: number;
  isPlaying: boolean;
  hasEnded: boolean;
  loop: boolean;
  volume: number;
  pan: number;
  rate: number;
  reverse: boolean;
  offsetSec: number;
  anchorCtxTime: number;
  loopCount: number;
  anchorLoopBase: number;
  sourceNode: AudioBufferSourceNode | null;
  gainNode: GainNode | null;
  pannerNode: StereoPannerNode | null;
  analyserNode: AnalyserNode | null;
  timeDomainBuf: Float32Array<ArrayBuffer> | null;
  freqBuf: Float32Array<ArrayBuffer> | null;
}

let audioCtx: AudioContext | null = null;
let masterGain: GainNode | null = null;
const audioBuffers = new Map<number, AudioBufferEntry>();
const audioChannels = new Map<number, AudioChannelState>();
let nextAudioBufferId = 1;

const infoF64 = new Float64Array(4);
const infoU8 = new Uint8Array(infoF64.buffer);
const pollF64 = new Float64Array(6);
const pollU8 = new Uint8Array(pollF64.buffer);
const clockF64 = new Float64Array(4);
const clockU8 = new Uint8Array(clockF64.buffer);
const levelF32 = new Float32Array(2);
const levelU8 = new Uint8Array(levelF32.buffer);
let fftScratchF32 = new Float32Array(512);
let fftScratchU8 = new Uint8Array(fftScratchF32.buffer);
let pcmScratchF32 = new Float32Array(16384);

export function initAudio(): boolean {
  try {
    if (!audioCtx) {
      const w = window as Window & { webkitAudioContext?: typeof AudioContext };
      const Ctx = window.AudioContext || w.webkitAudioContext;
      if (!Ctx) return false;
      audioCtx = new Ctx({ latencyHint: 'interactive' });
      masterGain = audioCtx.createGain();
      masterGain.gain.value = 1.0;
      masterGain.connect(audioCtx.destination);
    }
    if (audioCtx.state === 'suspended') {
      audioCtx.resume().catch(() => {});
    }
    return true;
  } catch {
    return false;
  }
}

export function suspendAudio(): void {
  try {
    if (audioCtx && audioCtx.state === 'running') {
      audioCtx.suspend().catch(() => {});
    }
  } catch {
    // Ignore audio context suspension failures during crash cleanup.
  }
}

function tryParseWavSync(raw: Uint8Array): {
  audioBuffer: AudioBuffer;
  durationSec: number;
  sampleRate: number;
  channels: number;
  bitrateKbps: number;
} | null {
  if (raw.byteLength < 44) return null;
  const dv = new DataView(raw.buffer, raw.byteOffset, raw.byteLength);
  if (dv.getUint32(0, false) !== 0x52494646 || dv.getUint32(8, false) !== 0x57415645) {
    return null;
  }

  let audioFormat = 0;
  let channels = 0;
  let sampleRate = 0;
  let bitsPerSample = 0;
  let dataOffset = -1;
  let dataSize = 0;

  let offset = 12;
  while (offset + 8 <= raw.byteLength) {
    const chunkId = dv.getUint32(offset, false);
    const chunkSize = dv.getUint32(offset + 4, true);
    const bodyOffset = offset + 8;

    if (chunkId === 0x666d7420 && bodyOffset + 16 <= raw.byteLength) {
      audioFormat = dv.getUint16(bodyOffset, true);
      channels = dv.getUint16(bodyOffset + 2, true);
      sampleRate = dv.getUint32(bodyOffset + 4, true);
      bitsPerSample = dv.getUint16(bodyOffset + 14, true);
      if (audioFormat === 0xfffe && chunkSize >= 40 && bodyOffset + 26 <= raw.byteLength) {
        audioFormat = dv.getUint16(bodyOffset + 24, true);
      }
    } else if (chunkId === 0x64617461) {
      dataOffset = bodyOffset;
      dataSize = Math.min(chunkSize, raw.byteLength - bodyOffset);
      break;
    }

    offset = bodyOffset + chunkSize + (chunkSize & 1);
  }

  if (dataOffset < 0 || channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0) return null;
  if (audioFormat !== 1 && audioFormat !== 3) return null;

  const bytesPerSample = bitsPerSample >> 3;
  const frameStride = bytesPerSample * channels;
  if (frameStride <= 0) return null;

  const frameCount = Math.floor(dataSize / frameStride);
  if (frameCount <= 0) return null;

  initAudio();
  if (!audioCtx) return null;

  let audioBuffer: AudioBuffer;
  try {
    audioBuffer = audioCtx.createBuffer(channels, frameCount, sampleRate);
  } catch {
    return null;
  }
  const chArrays: Float32Array[] = [];
  for (let c = 0; c < channels; c++) chArrays.push(audioBuffer.getChannelData(c));

  let ptr = dataOffset;
  if (audioFormat === 1 && bitsPerSample === 16) {
    const scale = 1.0 / 32768.0;
    for (let i = 0; i < frameCount; i++) {
      for (let c = 0; c < channels; c++) {
        chArrays[c][i] = dv.getInt16(ptr, true) * scale;
        ptr += 2;
      }
    }
  } else if (audioFormat === 1 && bitsPerSample === 8) {
    const scale = 1.0 / 128.0;
    for (let i = 0; i < frameCount; i++) {
      for (let c = 0; c < channels; c++) {
        chArrays[c][i] = (raw[ptr++] - 128) * scale;
      }
    }
  } else if (audioFormat === 1 && bitsPerSample === 24) {
    const scale = 1.0 / 8388608.0;
    for (let i = 0; i < frameCount; i++) {
      for (let c = 0; c < channels; c++) {
        let s = raw[ptr] | (raw[ptr + 1] << 8) | (raw[ptr + 2] << 16);
        if (s & 0x800000) s |= ~0xffffff;
        chArrays[c][i] = s * scale;
        ptr += 3;
      }
    }
  } else if (audioFormat === 1 && bitsPerSample === 32) {
    const scale = 1.0 / 2147483648.0;
    for (let i = 0; i < frameCount; i++) {
      for (let c = 0; c < channels; c++) {
        chArrays[c][i] = dv.getInt32(ptr, true) * scale;
        ptr += 4;
      }
    }
  } else if (audioFormat === 3 && bitsPerSample === 32) {
    for (let i = 0; i < frameCount; i++) {
      for (let c = 0; c < channels; c++) {
        chArrays[c][i] = dv.getFloat32(ptr, true);
        ptr += 4;
      }
    }
  } else {
    return null;
  }

  return {
    audioBuffer,
    durationSec: audioBuffer.duration,
    sampleRate,
    channels,
    bitrateKbps: (sampleRate * channels * bitsPerSample) / 1000.0,
  };
}

function sniffEncodedHeader(raw: Uint8Array, fallbackSampleRate: number): {
  durationSec: number;
  sampleRate: number;
  channels: number;
  bitrateKbps: number;
} {
  // OGG Vorbis
  if (raw.byteLength >= 64 && raw[0] === 0x4f && raw[1] === 0x67 && raw[2] === 0x67 && raw[3] === 0x53) {
    const segCount = raw[26];
    const headerOffset = 27 + segCount;
    if (
      headerOffset + 30 <= raw.byteLength &&
      raw[headerOffset] === 0x01 &&
      raw[headerOffset + 1] === 0x76 &&
      raw[headerOffset + 2] === 0x6f &&
      raw[headerOffset + 3] === 0x72
    ) {
      const dv = new DataView(raw.buffer, raw.byteOffset, raw.byteLength);
      const channels = Math.max(1, raw[headerOffset + 11]);
      const sampleRate = Math.max(8000, dv.getUint32(headerOffset + 12, true));
      const bitrateNom = dv.getInt32(headerOffset + 20, true);
      const bitrateKbps = bitrateNom > 0 ? bitrateNom / 1000.0 : 192.0;

      let durationSec = (raw.byteLength * 8.0) / (bitrateKbps * 1000.0);
      const scanStart = Math.max(0, raw.byteLength - 65536);
      for (let i = raw.byteLength - 14; i >= scanStart; i--) {
        if (raw[i] === 0x4f && raw[i + 1] === 0x67 && raw[i + 2] === 0x67 && raw[i + 3] === 0x53 && raw[i + 4] === 0x00) {
          const low = dv.getUint32(i + 6, true);
          const high = dv.getUint32(i + 10, true);
          const granule = low + high * 4294967296.0;
          if (granule > 0) {
            durationSec = granule / sampleRate;
            break;
          }
        }
      }
      return { durationSec: Math.max(0.05, durationSec), sampleRate, channels, bitrateKbps };
    }
  }

  // MP3 (optional ID3v2 skip)
  let pos = 0;
  if (raw.byteLength >= 10 && raw[0] === 0x49 && raw[1] === 0x44 && raw[2] === 0x33) {
    const tagSize = ((raw[6] & 0x7f) << 21) | ((raw[7] & 0x7f) << 14) | ((raw[8] & 0x7f) << 7) | (raw[9] & 0x7f);
    pos = Math.min(raw.byteLength - 4, 10 + tagSize);
  }

  const bitrateTableV1L3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
  const bitrateTableV2L3 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
  const srTableV1 = [44100, 48000, 32000, 0];
  const srTableV2 = [22050, 24000, 16000, 0];
  const srTableV25 = [11025, 12000, 8000, 0];

  const searchLimit = Math.min(raw.byteLength - 4, pos + 16384);
  for (let i = pos; i < searchLimit; i++) {
    if (raw[i] === 0xff && (raw[i + 1] & 0xe0) === 0xe0) {
      const b1 = raw[i + 1];
      const b2 = raw[i + 2];
      const b3 = raw[i + 3];
      const versionId = (b1 >> 3) & 0x03;
      const layer = (b1 >> 1) & 0x03;
      const brIdx = (b2 >> 4) & 0x0f;
      const srIdx = (b2 >> 2) & 0x03;
      const chanMode = (b3 >> 6) & 0x03;
      if (versionId === 1 || layer === 0 || brIdx === 0 || brIdx === 15 || srIdx === 3) continue;

      const isV1 = versionId === 3;
      const sampleRate = isV1 ? srTableV1[srIdx] : versionId === 2 ? srTableV2[srIdx] : srTableV25[srIdx];
      const bitrateKbps = (isV1 ? bitrateTableV1L3[brIdx] : bitrateTableV2L3[brIdx]) || 192;
      const channels = chanMode === 3 ? 1 : 2;
      const audioBytes = Math.max(1, raw.byteLength - pos);
      let durationSec = (audioBytes * 8.0) / (bitrateKbps * 1000.0);

      const sideInfoSize = isV1 ? (channels === 1 ? 17 : 32) : channels === 1 ? 9 : 17;
      const xingPos = i + 4 + sideInfoSize;
      if (xingPos + 12 <= raw.byteLength) {
        const tag = String.fromCharCode(raw[xingPos], raw[xingPos + 1], raw[xingPos + 2], raw[xingPos + 3]);
        if (tag === 'Xing' || tag === 'Info') {
          const dv = new DataView(raw.buffer, raw.byteOffset, raw.byteLength);
          const flags = dv.getUint32(xingPos + 4, false);
          if ((flags & 1) !== 0) {
            const frames = dv.getUint32(xingPos + 8, false);
            const samplesPerFrame = isV1 ? 1152 : 576;
            if (frames > 0 && sampleRate > 0) {
              durationSec = (frames * samplesPerFrame) / sampleRate;
            }
          }
        }
      }

      return { durationSec: Math.max(0.05, durationSec), sampleRate, channels, bitrateKbps };
    }
  }

  const sr = fallbackSampleRate || 44100;
  return {
    durationSec: Math.max(0.05, raw.byteLength / 16000.0),
    sampleRate: sr,
    channels: 2,
    bitrateKbps: 128.0,
  };
}

function getOrCreateReversedBuffer(bufEntry: AudioBufferEntry): AudioBuffer | null {
  if (bufEntry.reversedBuffer) return bufEntry.reversedBuffer;
  const src = bufEntry.audioBuffer;
  if (!src || !audioCtx) return null;
  const rev = audioCtx.createBuffer(src.numberOfChannels, src.length, src.sampleRate);
  for (let c = 0; c < src.numberOfChannels; c++) {
    const srcData = src.getChannelData(c);
    const dstData = rev.getChannelData(c);
    const last = srcData.length - 1;
    for (let i = 0; i <= last; i++) {
      dstData[i] = srcData[last - i];
    }
  }
  bufEntry.reversedBuffer = rev;
  return rev;
}

function stopSourceNode(ch: AudioChannelState): void {
  const src = ch.sourceNode;
  if (!src) return;
  ch.sourceNode = null;
  src.onended = null;
  try {
    src.stop();
  } catch {
    // Already stopped.
  }
  try {
    src.disconnect();
  } catch {
    // Already disconnected.
  }
}

function computeChannelPositionSec(ch: AudioChannelState): number {
  const bufEntry = audioBuffers.get(ch.bufferId);
  const duration = bufEntry ? bufEntry.durationSec : 0.0;
  if (!ch.isPlaying || !audioCtx) {
    return duration > 0 ? Math.min(Math.max(0.0, ch.offsetSec), duration) : Math.max(0.0, ch.offsetSec);
  }

  const elapsed = Math.max(0.0, audioCtx.currentTime - ch.anchorCtxTime);
  const dir = ch.reverse ? -1.0 : 1.0;
  const rawPos = ch.offsetSec + dir * elapsed * ch.rate;

  if (duration > 0) {
    if (ch.loop) {
      let wraps = 0;
      if (!ch.reverse) {
        wraps = Math.max(0, Math.floor(rawPos / duration));
      } else if (rawPos <= 0 && elapsed > 0) {
        wraps = Math.floor(-rawPos / duration) + (ch.offsetSec > 0 ? 1 : 0);
      }
      ch.loopCount = ch.anchorLoopBase + wraps;
      return ((rawPos % duration) + duration) % duration;
    }

    if (!ch.reverse && rawPos >= duration) {
      ch.isPlaying = false;
      ch.hasEnded = true;
      ch.offsetSec = duration;
      stopSourceNode(ch);
      return duration;
    }

    if (ch.reverse && rawPos <= 0) {
      ch.isPlaying = false;
      ch.hasEnded = true;
      ch.offsetSec = 0.0;
      stopSourceNode(ch);
      return 0.0;
    }
  }

  return Math.max(0.0, rawPos);
}

function ensureChannelAudioGraph(ch: AudioChannelState): void {
  if (!audioCtx) return;
  if (!ch.gainNode) {
    ch.gainNode = audioCtx.createGain();
    ch.gainNode.gain.value = Math.min(Math.max(ch.volume, 0.0), 4.0);
    if (typeof audioCtx.createStereoPanner === 'function') {
      ch.pannerNode = audioCtx.createStereoPanner();
      ch.pannerNode.pan.value = Math.min(Math.max(ch.pan, -1.0), 1.0);
      ch.gainNode.connect(ch.pannerNode);
      ch.pannerNode.connect(masterGain || audioCtx.destination);
    } else {
      ch.gainNode.connect(masterGain || audioCtx.destination);
    }
  }
}

function startSourceNode(ch: AudioChannelState): void {
  initAudio();
  if (!audioCtx) return;
  const bufEntry = audioBuffers.get(ch.bufferId);
  if (!bufEntry || !bufEntry.audioBuffer) return;

  ensureChannelAudioGraph(ch);
  const playBuffer = ch.reverse ? getOrCreateReversedBuffer(bufEntry) : bufEntry.audioBuffer;
  if (!playBuffer || !ch.gainNode) return;

  const src = audioCtx.createBufferSource();
  src.buffer = playBuffer;
  src.loop = ch.loop;
  src.playbackRate.value = Math.min(Math.max(ch.rate, 0.05), 8.0);
  src.connect(ch.gainNode);

  ch.sourceNode = src;
  src.onended = () => {
    if (ch.sourceNode !== src) return;
    ch.sourceNode = null;
    if (!ch.loop && ch.isPlaying) {
      ch.isPlaying = false;
      ch.hasEnded = true;
      ch.offsetSec = ch.reverse ? 0.0 : bufEntry.durationSec;
    }
  };

  const maxStart = Math.max(0.0, bufEntry.durationSec - 0.0005);
  const startOffset = ch.reverse
    ? Math.min(Math.max(0.0, bufEntry.durationSec - ch.offsetSec), maxStart)
    : Math.min(Math.max(0.0, ch.offsetSec), maxStart);

  src.start(0, startOffset);
}

export function audioCreateBuffer(encodedBytes: WasmMemoryView, outInfoBytes: WasmMemoryView): number {
  initAudio();
  const raw = new Uint8Array(encodedBytes.byteLength);
  encodedBytes.copyTo(raw);

  const id = nextAudioBufferId++;
  const wav = tryParseWavSync(raw);
  if (wav) {
    const entry: AudioBufferEntry = {
      id,
      audioBuffer: wav.audioBuffer,
      reversedBuffer: null,
      durationSec: wav.durationSec,
      sampleRate: wav.sampleRate,
      channels: wav.channels,
      decodedSampleRate: wav.sampleRate,
      decodedChannels: wav.channels,
      bitrateKbps: wav.bitrateKbps,
      decoded: true,
    };
    audioBuffers.set(id, entry);
    infoF64[0] = entry.durationSec;
    infoF64[1] = entry.sampleRate;
    infoF64[2] = entry.channels;
    infoF64[3] = entry.bitrateKbps;
    outInfoBytes.set(infoU8);
    return id;
  }

  const meta = sniffEncodedHeader(raw, audioCtx ? audioCtx.sampleRate : 44100);
  const entry: AudioBufferEntry = {
    id,
    audioBuffer: null,
    reversedBuffer: null,
    durationSec: meta.durationSec,
    sampleRate: meta.sampleRate,
    channels: meta.channels,
    decodedSampleRate: meta.sampleRate,
    decodedChannels: meta.channels,
    bitrateKbps: meta.bitrateKbps,
    decoded: false,
  };
  audioBuffers.set(id, entry);

  if (audioCtx) {
    const ctx = audioCtx;
    ctx
      .decodeAudioData(raw.buffer.slice(0))
      .then((decoded) => {
        if (!audioBuffers.has(id)) return;
        entry.audioBuffer = decoded;
        entry.durationSec = decoded.duration;
        entry.decodedSampleRate = decoded.sampleRate;
        entry.decodedChannels = decoded.numberOfChannels;
        entry.decoded = true;

        for (const ch of audioChannels.values()) {
          if (ch.bufferId === id && ch.isPlaying && !ch.sourceNode) {
            const pos = computeChannelPositionSec(ch);
            if (!ch.isPlaying) continue;
            ch.offsetSec = pos;
            ch.anchorCtxTime = ctx.currentTime;
            ch.anchorLoopBase = ch.loopCount;
            startSourceNode(ch);
          }
        }
      })
      .catch((err) => {
        console.warn('[WebAudio] decodeAudioData failed:', err);
      });
  }

  infoF64[0] = entry.durationSec;
  infoF64[1] = entry.sampleRate;
  infoF64[2] = entry.channels;
  infoF64[3] = entry.bitrateKbps;
  outInfoBytes.set(infoU8);
  return id;
}

export function audioFreeBuffer(bufferId: number): void {
  audioBuffers.delete(bufferId);
}

export function audioCreateChannelWithId(channelId: number, bufferId: number): void {
  if (channelId <= 0) return;
  audioChannels.set(channelId, {
    id: channelId,
    bufferId,
    isPlaying: false,
    hasEnded: false,
    loop: false,
    volume: 1.0,
    pan: 0.0,
    rate: 1.0,
    reverse: false,
    offsetSec: 0.0,
    anchorCtxTime: 0.0,
    loopCount: 0,
    anchorLoopBase: 0,
    sourceNode: null,
    gainNode: null,
    pannerNode: null,
    analyserNode: null,
    timeDomainBuf: null,
    freqBuf: null,
  });
}

export function audioFreeChannel(channelId: number): void {
  const ch = audioChannels.get(channelId);
  if (!ch) return;
  stopSourceNode(ch);
  if (ch.analyserNode) {
    try {
      ch.analyserNode.disconnect();
    } catch {
      // Ignore disconnect errors.
    }
    ch.analyserNode = null;
  }
  if (ch.pannerNode) {
    try {
      ch.pannerNode.disconnect();
    } catch {
      // Ignore disconnect errors.
    }
    ch.pannerNode = null;
  }
  if (ch.gainNode) {
    try {
      ch.gainNode.disconnect();
    } catch {
      // Ignore disconnect errors.
    }
    ch.gainNode = null;
  }
  audioChannels.delete(channelId);
}

export function audioPlayChannel(
  channelId: number,
  offsetSec: number,
  loop: boolean,
  volume: number,
  pan: number,
  rate: number,
  reverse: boolean,
): void {
  const ch = audioChannels.get(channelId);
  if (!ch) return;
  initAudio();

  ch.loop = Boolean(loop);
  ch.volume = volume;
  ch.pan = pan;
  ch.rate = Math.min(Math.max(rate, 0.05), 8.0);
  ch.reverse = Boolean(reverse);
  ch.hasEnded = false;
  ch.offsetSec = Math.max(0.0, offsetSec);
  ch.anchorCtxTime = audioCtx ? audioCtx.currentTime : 0.0;
  ch.anchorLoopBase = ch.loopCount;
  ch.isPlaying = true;

  stopSourceNode(ch);
  startSourceNode(ch);
}

export function audioPauseChannel(channelId: number): number {
  const ch = audioChannels.get(channelId);
  if (!ch) return 0.0;
  const pos = computeChannelPositionSec(ch);
  ch.offsetSec = pos;
  ch.isPlaying = false;
  stopSourceNode(ch);
  return pos;
}

export function audioSeekChannel(channelId: number, posSec: number): void {
  const ch = audioChannels.get(channelId);
  if (!ch) return;
  const bufEntry = audioBuffers.get(ch.bufferId);
  const duration = bufEntry ? bufEntry.durationSec : 0.0;
  const clamped = duration > 0 ? Math.min(Math.max(0.0, posSec), duration) : Math.max(0.0, posSec);

  stopSourceNode(ch);
  ch.offsetSec = clamped;
  ch.hasEnded = false;
  if (ch.isPlaying) {
    ch.anchorCtxTime = audioCtx ? audioCtx.currentTime : 0.0;
    ch.anchorLoopBase = ch.loopCount;
    startSourceNode(ch);
  }
}

export function audioSetChannelParams(
  channelId: number,
  volume: number,
  pan: number,
  rate: number,
  loop: boolean,
  reverse: boolean,
): void {
  const ch = audioChannels.get(channelId);
  if (!ch) return;

  const clampedRate = Math.min(Math.max(rate, 0.05), 8.0);
  const newLoop = Boolean(loop);
  const newRev = Boolean(reverse);
  const rateChanged = Math.abs(ch.rate - clampedRate) > 1e-4;
  const revChanged = ch.reverse !== newRev;

  if (ch.isPlaying && (rateChanged || revChanged)) {
    ch.offsetSec = computeChannelPositionSec(ch);
    ch.anchorCtxTime = audioCtx ? audioCtx.currentTime : 0.0;
    ch.anchorLoopBase = ch.loopCount;
  }

  ch.volume = volume;
  ch.pan = pan;
  ch.rate = clampedRate;
  ch.loop = newLoop;
  ch.reverse = newRev;

  const now = audioCtx ? audioCtx.currentTime : 0.0;
  if (ch.gainNode) {
    ch.gainNode.gain.setValueAtTime(Math.min(Math.max(volume, 0.0), 4.0), now);
  }
  if (ch.pannerNode) {
    ch.pannerNode.pan.setValueAtTime(Math.min(Math.max(pan, -1.0), 1.0), now);
  }

  if (ch.isPlaying && revChanged) {
    stopSourceNode(ch);
    startSourceNode(ch);
  } else if (ch.sourceNode) {
    ch.sourceNode.loop = newLoop;
    if (rateChanged) {
      ch.sourceNode.playbackRate.setValueAtTime(clampedRate, now);
    }
  }
}

export function audioSyncClock(outClockBytes: WasmMemoryView): void {
  clockF64[0] = audioCtx ? audioCtx.currentTime : 0.0;
  clockF64[1] = !audioCtx ? 0 : audioCtx.state === 'running' ? 2 : audioCtx.state === 'suspended' ? 1 : 3;
  clockF64[2] = audioCtx ? ((audioCtx.baseLatency || 0) + (audioCtx.outputLatency || 0)) * 1000.0 : 0.0;
  clockF64[3] = 0;
  outClockBytes.set(clockU8);
}

export function audioPollChannel(channelId: number, outStateBytes: WasmMemoryView): boolean {
  const ch = audioChannels.get(channelId);
  if (!ch) return false;
  const bufEntry = audioBuffers.get(ch.bufferId);
  const posSec = computeChannelPositionSec(ch);

  pollF64[0] = posSec;
  pollF64[1] = bufEntry ? bufEntry.durationSec : 0.0;
  pollF64[2] = bufEntry ? bufEntry.decodedSampleRate || bufEntry.sampleRate : 44100.0;
  pollF64[3] = bufEntry ? bufEntry.decodedChannels || bufEntry.channels : 2.0;
  pollF64[4] = (ch.isPlaying ? 1 : 0) | (ch.hasEnded ? 2 : 0) | (bufEntry && bufEntry.decoded ? 4 : 0);
  pollF64[5] = ch.loopCount;
  outStateBytes.set(pollU8);
  return true;
}

function ensureChannelAnalyser(ch: AudioChannelState): AnalyserNode | null {
  if (!audioCtx || !ch.gainNode) return null;
  if (!ch.analyserNode) {
    const analyser = audioCtx.createAnalyser();
    analyser.fftSize = 1024;
    analyser.smoothingTimeConstant = 0.5;
    const tapFrom = ch.pannerNode || ch.gainNode;
    tapFrom.connect(analyser);
    ch.analyserNode = analyser;
    ch.timeDomainBuf = new Float32Array(analyser.fftSize);
    ch.freqBuf = new Float32Array(analyser.frequencyBinCount);
  }
  return ch.analyserNode;
}

export function audioGetChannelLevel(channelId: number, outStereoBytes: WasmMemoryView): boolean {
  const ch = audioChannels.get(channelId);
  if (!ch || !ch.isPlaying) {
    levelF32[0] = 0;
    levelF32[1] = 0;
    outStereoBytes.set(levelU8);
    return false;
  }

  const analyser = ensureChannelAnalyser(ch);
  if (!analyser || !ch.timeDomainBuf) {
    levelF32[0] = 0;
    levelF32[1] = 0;
    outStereoBytes.set(levelU8);
    return false;
  }

  analyser.getFloatTimeDomainData(ch.timeDomainBuf);
  let peak = 0;
  const td = ch.timeDomainBuf;
  for (let i = 0; i < td.length; i++) {
    const a = Math.abs(td[i]);
    if (a > peak) peak = a;
  }
  peak = Math.min(1.0, peak);
  const pan = Math.min(Math.max(ch.pan, -1.0), 1.0);
  levelF32[0] = peak * Math.min(1.0, 1.0 - pan);
  levelF32[1] = peak * Math.min(1.0, 1.0 + pan);
  outStereoBytes.set(levelU8);
  return true;
}

export function audioGetChannelFft(channelId: number, outBinsBytes: WasmMemoryView): number {
  const ch = audioChannels.get(channelId);
  if (!ch || !ch.isPlaying) return 0;

  const analyser = ensureChannelAnalyser(ch);
  if (!analyser || !ch.freqBuf) return 0;

  const requestedFloats = Math.floor(outBinsBytes.byteLength / 4);
  const count = Math.min(requestedFloats, ch.freqBuf.length);
  if (count <= 0) return 0;

  analyser.getFloatFrequencyData(ch.freqBuf);
  if (fftScratchF32.length < count) {
    fftScratchF32 = new Float32Array(count);
    fftScratchU8 = new Uint8Array(fftScratchF32.buffer);
  }

  const fb = ch.freqBuf;
  for (let i = 0; i < count; i++) {
    const db = fb[i];
    fftScratchF32[i] = db > -100.0 ? Math.pow(10.0, db / 20.0) : 0.0;
  }

  const byteCount = count * 4;
  outBinsBytes.set(fftScratchU8.subarray(0, byteCount));
  return byteCount;
}

export function audioReadPcm(bufferId: number, startFrame: number, outFloatBytes: WasmMemoryView): number {
  const bufEntry = audioBuffers.get(bufferId);
  if (!bufEntry || !bufEntry.audioBuffer) return 0;

  const ab = bufEntry.audioBuffer;
  const channels = ab.numberOfChannels;
  const totalFrames = ab.length;
  if (startFrame < 0 || startFrame >= totalFrames || channels <= 0) return 0;

  const maxFloats = Math.floor(outFloatBytes.byteLength / 4);
  const maxFrames = Math.floor(maxFloats / channels);
  const framesToRead = Math.min(maxFrames, totalFrames - startFrame);
  if (framesToRead <= 0) return 0;

  const floatsWritten = framesToRead * channels;
  if (pcmScratchF32.length < floatsWritten) {
    pcmScratchF32 = new Float32Array(floatsWritten);
  }

  const chData: Float32Array[] = [];
  for (let c = 0; c < channels; c++) chData.push(ab.getChannelData(c));

  let outIdx = 0;
  for (let f = 0; f < framesToRead; f++) {
    const frame = startFrame + f;
    for (let c = 0; c < channels; c++) {
      pcmScratchF32[outIdx++] = chData[c][frame];
    }
  }

  const byteCount = floatsWritten * 4;
  outFloatBytes.set(new Uint8Array(pcmScratchF32.buffer, 0, byteCount));
  return byteCount;
}
