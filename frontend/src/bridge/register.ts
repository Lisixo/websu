import * as audio from './audio.ts';
import * as features from './features.ts';
import * as filesystem from './filesystem.ts';
import * as renderInterop from './render/interop.ts';
import * as video from './video.ts';
import type { DotnetRuntime } from './types.ts';

export function registerWasmModules(runtime: DotnetRuntime): void {
  runtime.setModuleImports('bridge/render/interop.js', {
    initRenderer: renderInterop.initRenderer,
    executeRenderCommands: renderInterop.executeRenderCommands,
    queryCapabilities: renderInterop.queryCapabilities,
  });

  runtime.setModuleImports('bridge/audio.js', {
    initAudio: audio.initAudio,
    audioCreateBuffer: audio.audioCreateBuffer,
    audioFreeBuffer: audio.audioFreeBuffer,
    audioCreateChannelWithId: audio.audioCreateChannelWithId,
    audioFreeChannel: audio.audioFreeChannel,
    audioPlayChannel: audio.audioPlayChannel,
    audioPauseChannel: audio.audioPauseChannel,
    audioSeekChannel: audio.audioSeekChannel,
    audioSetChannelParams: audio.audioSetChannelParams,
    audioPollChannel: audio.audioPollChannel,
    audioSyncClock: audio.audioSyncClock,
    audioGetChannelLevel: audio.audioGetChannelLevel,
    audioGetChannelFft: audio.audioGetChannelFft,
    audioReadPcm: audio.audioReadPcm,
  });

  runtime.setModuleImports('bridge/filesystem.js', {
    persistGetHydratedCount: filesystem.persistGetHydratedCount,
    persistGetHydratedPath: filesystem.persistGetHydratedPath,
    persistGetHydratedSize: filesystem.persistGetHydratedSize,
    persistCopyHydratedBytes: filesystem.persistCopyHydratedBytes,
    persistClearHydratedCache: filesystem.persistClearHydratedCache,
    persistWriteFile: filesystem.persistWriteFile,
    persistDeleteFile: filesystem.persistDeleteFile,
    persistDeleteDirectory: filesystem.persistDeleteDirectory,
    persistIsVfsMounted: filesystem.persistIsVfsMounted,
    persistFlushNow: filesystem.persistFlushNow,
  });

  runtime.setModuleImports('bridge/features.js', {
    getPageOrigin: features.getPageOrigin,
    openUrl: features.openUrl,
    clipboardWriteText: features.clipboardWriteText,
    clipboardWriteImagePng: features.clipboardWriteImagePng,
    getSatelliteAssetUrls: features.getSatelliteAssetUrls,
    loadSatelliteCultures: features.loadSatelliteCultures,
    fetchAssetBytes: features.fetchAssetBytes,
    takeFetchedAssetBytes: features.takeFetchedAssetBytes,
    reloadApp: features.reloadApp,
    downloadFile: features.downloadFile,
    pickLocalFiles: features.pickLocalFiles,
    getPickedFileName: features.getPickedFileName,
    getPickedFileSize: features.getPickedFileSize,
    copyPickedFileBytes: features.copyPickedFileBytes,
    clearPickedFiles: features.clearPickedFiles,
    toggleFullscreen: features.toggleFullscreen,
    isFullscreen: features.isFullscreen,
  });

  runtime.setModuleImports('bridge/video.js', {
    videoCreate: video.videoCreate,
    videoSync: video.videoSync,
    videoSeek: video.videoSeek,
    videoDispose: video.videoDispose,
  });
}
