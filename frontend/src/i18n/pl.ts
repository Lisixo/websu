import type { Messages } from './en.ts';

export const pl: Messages = {
  loader: {
    title: 'Ładowanie gry',
    startupFailedTitle: 'Uruchamianie nie powiodło się',
    startupFailedSubtitle: 'Środowisko uruchomieniowe .NET WebAssembly nie mogło dokończyć startu.',
    defaultDetail: 'Poczekaj, trwa przygotowywanie websu do uruchomienia...',
    downloadingPackages: 'Pobieranie pakietów .NET WASM: {loaded} / {total} MB',
    phaseInit: 'Inicjalizacja...',
    phaseDownload: 'Pobieranie środowiska uruchomieniowego .NET WASM i bibliotek...',
    phaseStorage: 'Inicjalizacja pamięci przeglądarki...',
    phaseRuntime: 'Uruchamianie środowiska .NET...',
    phaseBridge: 'Ładowanie mostka hosta...',
    phaseStartGame: 'Uruchamianie websu ({width}x{height})...',
    rendererAuto: 'Renderer: Auto',
    rendererPending: 'Renderer: ...',
    threadsPending: 'Wątki: ...',
    threadsMt: 'Wątki: MT (SAB)',
    threadsSt: 'Wątki: ST',
    reload: 'Odśwież',
    downloadLogs: 'Pobierz logi',
    logsDownloaded: 'Pobrano logi',
  },
  crash: {
    title: 'Aplikacja właśnie uległa awarii :(((',
    subtitle: 'Gra lub środowisko uruchomieniowe .NET WebAssembly napotkało błąd krytyczny i musiało się zatrzymać.',
    reasonLabel: 'Powód i stos wywołań',
    restart: 'Restart',
    restarting: 'Restartowanie...',
    downloadLogs: 'Pobierz logi',
    logsDownloaded: 'Pobrano logi',
    hangSource: 'Brak odpowiedzi środowiska (zawieszenie)',
    hangSummary:
      'HostBridge.TickFrameAsync() nie zakończyło się przez {seconds}s (wątek .NET wygląda na zablokowany).',
    recentLogsHeader: 'Ostatnie logi:',
  },
  dropOverlay: {
    prefix: 'Upuść pliki',
    extensions: '.osz / .olz / .osk / .osr',
    suffix: 'tutaj, aby zaimportować',
  },
};
