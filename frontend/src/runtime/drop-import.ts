import { flushPersistence } from '../bridge/filesystem.ts';
import type { HostBridgeExports, ImportSummary } from '../bridge/types.ts';
import type { DropOverlayController } from '../state/dropOverlay.ts';

const ALLOWED_EXTENSIONS = ['.osz', '.olz', '.osk', '.osr'];

export interface ImportDropOverlayOptions {
  isDisabled?: () => boolean;
}

export function attachImportDropOverlay(
  host: HostBridgeExports,
  overlay: DropOverlayController,
  options?: ImportDropOverlayOptions,
): void {
  const isDisabled = () => Boolean(options?.isDisabled?.());

  async function importBrowserFiles(fileList: FileList | null | undefined): Promise<void> {
    if (!fileList || fileList.length === 0) return;

    let staged = 0;
    for (const file of Array.from(fileList)) {
      const lower = file.name.toLowerCase();
      if (!ALLOWED_EXTENSIONS.some((ext) => lower.endsWith(ext))) {
        console.warn(`[OsuWasm.Host] Skipped unsupported file: ${file.name}`);
        continue;
      }

      const bytes = new Uint8Array(await file.arrayBuffer());
      const res = await host.StageImportFileAsync(file.name, bytes);
      if (res > 0) staged = res;
    }

    if (staged <= 0) {
      console.warn('[OsuWasm.Host] No supported .osz / .olz / .osk / .osr files to import.');
      return;
    }

    console.log(`[OsuWasm.Host] Importing ${staged} file${staged === 1 ? '' : 's'}...`);
    try {
      const rawJson = await host.CommitStagedImportsAsync();
      const summary = JSON.parse(rawJson) as ImportSummary;
      if (summary.ok) {
        await flushPersistence();
        const count = summary.count ?? staged;
        console.log(`[OsuWasm.Host] Imported ${count} file${count === 1 ? '' : 's'}.`, summary);
      } else {
        console.error(`[OsuWasm.Host] Import failed: ${summary.error || 'unknown error'}`);
      }
    } catch (err) {
      console.error('[OsuWasm.Host] CommitStagedImportsAsync failed:', err);
    }
  }

  let dragDepth = 0;

  window.addEventListener('dragenter', (ev) => {
    ev.preventDefault();
    if (isDisabled()) return;
    dragDepth++;
    overlay.show();
  });

  window.addEventListener('dragover', (ev) => {
    ev.preventDefault();
    if (isDisabled()) return;
    if (ev.dataTransfer) ev.dataTransfer.dropEffect = 'copy';
  });

  window.addEventListener('dragleave', () => {
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0) overlay.hide();
  });

  window.addEventListener('drop', (ev) => {
    ev.preventDefault();
    dragDepth = 0;
    overlay.hide();
    if (isDisabled()) return;
    if (ev.dataTransfer?.files && ev.dataTransfer.files.length > 0) {
      void importBrowserFiles(ev.dataTransfer.files);
    }
  });

  window.addEventListener('blur', () => {
    dragDepth = 0;
    overlay.hide();
  });
}
