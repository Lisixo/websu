export interface Messages {
  loader: {
    title: string;
    startupFailedTitle: string;
    startupFailedSubtitle: string;
    defaultDetail: string;
    downloadingPackages: string;
    phaseInit: string;
    phaseDownload: string;
    phaseStorage: string;
    phaseRuntime: string;
    phaseBridge: string;
    phaseStartGame: string;
    rendererAuto: string;
    rendererPending: string;
    threadsPending: string;
    threadsMt: string;
    threadsSt: string;
    reload: string;
    downloadLogs: string;
    logsDownloaded: string;
  };
  crash: {
    title: string;
    subtitle: string;
    reasonLabel: string;
    restart: string;
    restarting: string;
    downloadLogs: string;
    logsDownloaded: string;
    hangSource: string;
    hangSummary: string;
    recentLogsHeader: string;
  };
  dropOverlay: {
    prefix: string;
    extensions: string;
    suffix: string;
  };
}

export const en: Messages = {
  loader: {
    title: 'Loading game',
    startupFailedTitle: 'Startup failed',
    startupFailedSubtitle: 'The .NET WebAssembly runtime could not complete startup.',
    defaultDetail: 'Please wait while websu prepares to launch...',
    downloadingPackages: 'Downloading .NET WASM packages: {loaded} / {total} MB',
    phaseInit: 'Initializing...',
    phaseDownload: 'Downloading .NET WASM runtime and assemblies...',
    phaseStorage: 'Initializing browser storage...',
    phaseRuntime: 'Starting .NET runtime...',
    phaseBridge: 'Loading host bridge...',
    phaseStartGame: 'Starting websu ({width}x{height})...',
    rendererAuto: 'Renderer: Auto',
    rendererPending: 'Renderer: ...',
    threadsPending: 'Threads: ...',
    threadsMt: 'Threads: MT (SAB)',
    threadsSt: 'Threads: ST',
    reload: 'Reload',
    downloadLogs: 'Download logs',
    logsDownloaded: 'Logs downloaded',
  },
  crash: {
    title: 'The app just crashed :(((',
    subtitle: 'The game or .NET WebAssembly runtime encountered a fatal error and had to stop.',
    reasonLabel: 'Reason & stack trace',
    restart: 'Restart',
    restarting: 'Restarting...',
    downloadLogs: 'Download logs',
    logsDownloaded: 'Logs downloaded',
    hangSource: 'Runtime unresponsive (hang)',
    hangSummary:
      'HostBridge.TickFrameAsync() did not complete for {seconds}s (the .NET runtime thread appears deadlocked or blocked).',
    recentLogsHeader: 'Recent logs:',
  },
  dropOverlay: {
    prefix: 'Drop',
    extensions: '.osz / .olz / .osk / .osr',
    suffix: 'files here to import',
  },
};
