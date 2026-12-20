import type { EmscriptenFS, EmscriptenFsNode, EmscriptenFsStream, WasmMemoryView } from './types.ts';

interface OpfsWritable {
  write(data: Uint8Array<ArrayBuffer>): Promise<void>;
  close(): Promise<void>;
  abort(): Promise<void>;
}

interface OpfsFileHandle {
  kind: 'file';
  getFile(): Promise<File>;
  createWritable?: () => Promise<OpfsWritable>;
}

interface OpfsDirHandle {
  kind: 'directory';
  entries(): AsyncIterable<[string, OpfsDirHandle | OpfsFileHandle]>;
  getDirectoryHandle(name: string, options?: { create?: boolean }): Promise<OpfsDirHandle>;
  getFileHandle(name: string, options?: { create?: boolean }): Promise<OpfsFileHandle>;
  removeEntry(name: string, options?: { recursive?: boolean }): Promise<void>;
}

interface PendingPersistEntry {
  path: string;
  type: 'write' | 'delete' | 'mkdir' | 'rmdir';
  bytes: Uint8Array<ArrayBuffer> | null;
  cancelled: boolean;
}

interface IndexedDbFileRecord {
  path: string;
  isDir?: boolean;
  bytes?: Uint8Array<ArrayBuffer> | ArrayBuffer;
  mtime?: number;
}

let persistRootPrefix = '/wasm-storage';
let persistenceBackend = 'MemoryOnly';
let storagePersisted = false;
let vfsMounted = false;
let opfsRootHandle: OpfsDirHandle | null = null;
let idbDatabase: IDBDatabase | null = null;
const hydratedFiles: Array<{ path: string; bytes: Uint8Array<ArrayBuffer> }> = [];
let hydratedFileCount = 0;
const opfsDirHandleCache = new Map<string, OpfsDirHandle>();

let suppressPersist = false;
const pendingBatch: PendingPersistEntry[] = [];
const pendingFileIndex = new Map<string, PendingPersistEntry>();
let flushDebounceTimer: ReturnType<typeof setTimeout> | null = null;
const FLUSH_DEBOUNCE_MS = 50;
let activeFlushPromise: Promise<void> = Promise.resolve();
let inFlightPersistOps = 0;

const SAFE_WRITE_TEMP_RE = /^_.+_[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function normalizePersistPath(fullPath: string): string {
  if (!fullPath) return '';
  let p = String(fullPath).replace(/\\/g, '/');
  while (p.includes('//')) p = p.replace('//', '/');
  if (p.length > 1 && p.endsWith('/')) p = p.slice(0, -1);
  return p;
}

function getParentPersistPath(normPath: string): string {
  const idx = normPath.lastIndexOf('/');
  return idx > 0 ? normPath.slice(0, idx) : '/';
}

function getPersistBasename(normPath: string): string {
  const idx = normPath.lastIndexOf('/');
  return idx >= 0 ? normPath.slice(idx + 1) : normPath;
}

function shouldPersistPath(fullPath: string): boolean {
  const norm = normalizePersistPath(fullPath);
  const prefix = `${persistRootPrefix}/`;
  if (!norm.startsWith(prefix)) return false;

  const lower = norm.toLowerCase();
  if (lower.includes('/cache/') || lower.endsWith('/cache')) return false;
  if (lower.includes('/logs/') || lower.endsWith('/logs')) return false;

  const base = getPersistBasename(lower);
  if (!base || base === '.persist_probe') return false;
  if (base.endsWith('.tmp') || base.endsWith('.lock') || base.endsWith('.note') || base.endsWith('.management')) return false;
  if (SAFE_WRITE_TEMP_RE.test(base)) return false;

  return true;
}

function getRelativePersistSegments(fullPath: string): string[] | null {
  const norm = normalizePersistPath(fullPath);
  const prefix = `${persistRootPrefix}/`;
  if (!norm.startsWith(prefix)) return null;
  const rel = norm.slice(prefix.length);
  if (!rel) return null;
  const parts = rel.split('/').filter((s) => s.length > 0);
  if (parts.length === 0 || parts.some((s) => s === '.' || s === '..')) return null;
  return parts;
}

function getPendingPersistCount(): number {
  let queued = 0;
  for (let i = 0; i < pendingBatch.length; i++) {
    if (!pendingBatch[i].cancelled) queued++;
  }
  return queued + inFlightPersistOps;
}

function scheduleDrain(): void {
  if (persistenceBackend === 'MemoryOnly') {
    pendingBatch.length = 0;
    pendingFileIndex.clear();
    return;
  }
  if (flushDebounceTimer !== null) return;
  flushDebounceTimer = setTimeout(() => {
    flushDebounceTimer = null;
    drainPendingBatch();
  }, FLUSH_DEBOUNCE_MS);
}

function scheduleWrite(fullPath: string, bytesCopy: Uint8Array<ArrayBuffer>): void {
  const norm = normalizePersistPath(fullPath);
  if (!shouldPersistPath(norm)) return;

  if (persistenceBackend === 'MemoryOnly') return;

  const existing = pendingFileIndex.get(norm);
  if (existing && !existing.cancelled) {
    existing.type = 'write';
    existing.bytes = bytesCopy;
  } else {
    const entry: PendingPersistEntry = { path: norm, type: 'write', bytes: bytesCopy, cancelled: false };
    pendingBatch.push(entry);
    pendingFileIndex.set(norm, entry);
  }
  scheduleDrain();
}

function scheduleDelete(fullPath: string): void {
  const norm = normalizePersistPath(fullPath);
  if (!shouldPersistPath(norm)) return;

  if (persistenceBackend === 'MemoryOnly') return;

  const existing = pendingFileIndex.get(norm);
  if (existing && !existing.cancelled) {
    existing.type = 'delete';
    existing.bytes = null;
  } else {
    const entry: PendingPersistEntry = { path: norm, type: 'delete', bytes: null, cancelled: false };
    pendingBatch.push(entry);
    pendingFileIndex.set(norm, entry);
  }
  scheduleDrain();
}

function scheduleMkdir(fullPath: string): void {
  const norm = normalizePersistPath(fullPath);
  if (!shouldPersistPath(norm)) return;
  if (persistenceBackend === 'MemoryOnly') return;

  const prefix = `${norm}/`;
  for (const key of Array.from(pendingFileIndex.keys())) {
    if (key === norm || key.startsWith(prefix)) {
      pendingFileIndex.delete(key);
    }
  }
  pendingBatch.push({ path: norm, type: 'mkdir', bytes: null, cancelled: false });
  scheduleDrain();
}

function scheduleRmdir(fullPath: string): void {
  const norm = normalizePersistPath(fullPath);
  if (!shouldPersistPath(norm)) return;

  const prefix = `${norm}/`;
  if (persistenceBackend === 'MemoryOnly') return;

  for (let i = 0; i < pendingBatch.length; i++) {
    const e = pendingBatch[i];
    if (!e.cancelled && (e.path === norm || e.path.startsWith(prefix))) {
      e.cancelled = true;
    }
  }
  for (const key of Array.from(pendingFileIndex.keys())) {
    if (key === norm || key.startsWith(prefix)) {
      pendingFileIndex.delete(key);
    }
  }

  pendingBatch.push({ path: norm, type: 'rmdir', bytes: null, cancelled: false });
  scheduleDrain();
}

function copyNodeBytes(node: EmscriptenFsNode | undefined): Uint8Array<ArrayBuffer> {
  if (!node || !node.contents || !node.usedBytes) {
    return new Uint8Array(0);
  }
  const len = node.usedBytes >>> 0;
  const copy = new Uint8Array(len); // Fresh ArrayBuffer (never SharedArrayBuffer)
  if (node.contents.subarray) {
    copy.set(node.contents.subarray(0, len));
  } else {
    for (let i = 0; i < len; i++) copy[i] = node.contents[i];
  }
  return copy;
}

async function getOpfsDirHandle(segments: string[], create: boolean): Promise<OpfsDirHandle | null> {
  if (!opfsRootHandle) return null;
  let dir: OpfsDirHandle = opfsRootHandle;
  let rel = '';
  for (let i = 0; i < segments.length; i++) {
    const seg = segments[i];
    rel = rel ? `${rel}/${seg}` : seg;
    let cached = opfsDirHandleCache.get(rel);
    if (!cached) {
      cached = await dir.getDirectoryHandle(seg, { create });
      opfsDirHandleCache.set(rel, cached);
    }
    dir = cached;
  }
  return dir;
}

function invalidateOpfsDirCache(segments: string[]): void {
  const rel = segments.join('/');
  const prefix = `${rel}/`;
  for (const key of Array.from(opfsDirHandleCache.keys())) {
    if (key === rel || key.startsWith(prefix)) {
      opfsDirHandleCache.delete(key);
    }
  }
}

async function executeOpfsEntry(entry: PendingPersistEntry): Promise<void> {
  const segments = getRelativePersistSegments(entry.path);
  if (!segments) return;

  if (entry.type === 'mkdir') {
    await getOpfsDirHandle(segments, true);
    return;
  }

  if (entry.type === 'rmdir') {
    invalidateOpfsDirCache(segments);
    try {
      const parentDir = await getOpfsDirHandle(segments.slice(0, -1), false);
      if (parentDir) {
        await parentDir.removeEntry(segments[segments.length - 1], { recursive: true });
      }
    } catch (err) {
      const name = (err as { name?: string } | null)?.name;
      if (name !== 'NotFoundError' && name !== 'TypeMismatchError') {
        console.warn('[Persistence] OPFS rmdir error:', entry.path, err);
      }
    }
    return;
  }

  if (entry.type === 'delete') {
    try {
      const parentDir = await getOpfsDirHandle(segments.slice(0, -1), false);
      if (parentDir) {
        await parentDir.removeEntry(segments[segments.length - 1]);
      }
    } catch (err) {
      const name = (err as { name?: string } | null)?.name;
      if (name !== 'NotFoundError') {
        console.warn('[Persistence] OPFS delete error:', entry.path, err);
      }
    }
    return;
  }

  if (entry.type === 'write' && entry.bytes) {
    const bytes = entry.bytes;
    const writeOnce = async () => {
      const parentDir = await getOpfsDirHandle(segments.slice(0, -1), true);
      if (!parentDir) return;
      const fileHandle = await parentDir.getFileHandle(segments[segments.length - 1], { create: true });
      if (!fileHandle.createWritable) {
        throw new Error('FileSystemFileHandle.createWritable is unavailable');
      }
      const writable = await fileHandle.createWritable();
      try {
        await writable.write(bytes);
        await writable.close();
      } catch (err) {
        try {
          await writable.abort();
        } catch {
          // Ignore abort failures.
        }
        throw err;
      }
    };

    try {
      await writeOnce();
    } catch (err) {
      const name = (err as { name?: string } | null)?.name;
      if (name === 'NoModificationAllowedError' || name === 'InvalidStateError') {
        await new Promise((r) => setTimeout(r, 50));
        try {
          await writeOnce();
          return;
        } catch (retryErr) {
          console.warn('[Persistence] OPFS write retry failed:', entry.path, retryErr);
          return;
        }
      }
      console.warn('[Persistence] OPFS write error:', entry.path, err);
    }
  }
}

function runIdbTransaction(mode: IDBTransactionMode, work: (store: IDBObjectStore) => void): Promise<void> {
  return new Promise((resolve, reject) => {
    if (!idbDatabase) {
      resolve();
      return;
    }
    const tx = idbDatabase.transaction('files', mode);
    const store = tx.objectStore('files');
    work(store);
    tx.oncomplete = () => resolve();
    tx.onerror = () => reject(tx.error || new Error('IndexedDB transaction failed'));
  });
}

async function executeIdbBatch(batch: PendingPersistEntry[]): Promise<void> {
  if (!idbDatabase || batch.length === 0) return;

  await runIdbTransaction('readwrite', (store) => {
    for (let i = 0; i < batch.length; i++) {
      const entry = batch[i];
      if (entry.type === 'write') {
        store.put({ path: entry.path, bytes: entry.bytes, mtime: Date.now() });
      } else if (entry.type === 'mkdir') {
        store.put({ path: entry.path, isDir: true, mtime: Date.now() });
      } else if (entry.type === 'delete') {
        store.delete(entry.path);
      } else if (entry.type === 'rmdir') {
        const norm = entry.path;
        const prefix = `${norm}/`;
        store.delete(norm);
        const range = IDBKeyRange.bound(prefix, `${prefix}\uffff`, false, false);
        const cursorReq = store.openCursor(range);
        cursorReq.onsuccess = () => {
          const cursor = cursorReq.result;
          if (!cursor) return;
          cursor.delete();
          cursor.continue();
        };
      }
    }
  });
}

function drainPendingBatch(): Promise<void> {
  if (pendingBatch.length === 0) return activeFlushPromise;

  const raw = pendingBatch.splice(0, pendingBatch.length);
  pendingFileIndex.clear();

  const batch: PendingPersistEntry[] = [];
  for (let i = 0; i < raw.length; i++) {
    if (!raw[i].cancelled) batch.push(raw[i]);
  }
  if (batch.length === 0) return activeFlushPromise;

  inFlightPersistOps += batch.length;

  activeFlushPromise = activeFlushPromise.then(
    async () => {
      try {
        if (persistenceBackend === 'OPFS' && opfsRootHandle) {
          for (let i = 0; i < batch.length; i++) {
            await executeOpfsEntry(batch[i]);
          }
        } else if (persistenceBackend === 'IndexedDB' && idbDatabase) {
          await executeIdbBatch(batch);
        }
      } catch (err) {
        console.warn('[Persistence] Flush batch error:', err);
      } finally {
        inFlightPersistOps = Math.max(0, inFlightPersistOps - batch.length);
      }
    },
    async () => {
      inFlightPersistOps = Math.max(0, inFlightPersistOps - batch.length);
    },
  );

  return activeFlushPromise;
}

export function persistFlushNow(): void {
  if (flushDebounceTimer !== null) {
    clearTimeout(flushDebounceTimer);
    flushDebounceTimer = null;
  }
  void drainPendingBatch();
}

export async function flushPersistence(): Promise<void> {
  while (pendingBatch.length > 0 || flushDebounceTimer !== null) {
    persistFlushNow();
    await activeFlushPromise;
  }
  await activeFlushPromise;
}

export function hasPendingPersistOps(): boolean {
  return getPendingPersistCount() > 0;
}

export function persistIsVfsMounted(): boolean {
  return Boolean(vfsMounted);
}

function buildPersistFs(FS: EmscriptenFS): unknown {
  const MEMFS = FS.filesystems!.MEMFS!;

  function queueDirectorySubtree(dirNode: EmscriptenFsNode): void {
    if (!dirNode || !dirNode.contents) return;
    const dirPath = FS.getPath(dirNode);
    if (shouldPersistPath(dirPath)) {
      scheduleMkdir(dirPath);
    }
    const entries = Object.values(dirNode.contents as unknown as Record<string, EmscriptenFsNode>);
    for (let i = 0; i < entries.length; i++) {
      const child = entries[i];
      if (FS.isDir(child.mode)) {
        queueDirectorySubtree(child);
      } else if (FS.isFile(child.mode)) {
        const childPath = FS.getPath(child);
        if (shouldPersistPath(childPath)) {
          scheduleWrite(childPath, copyNodeBytes(child));
        }
        child._persistDirty = false;
      }
    }
  }

  const persistDirNodeOps = {
    getattr: MEMFS.node_ops.getattr,
    setattr: MEMFS.node_ops.setattr,
    lookup: MEMFS.node_ops.lookup,
    readdir: MEMFS.node_ops.readdir,
    symlink: MEMFS.node_ops.symlink,
    mknod(parent: EmscriptenFsNode, name: string, mode: number, dev: number) {
      const node = PERSISTFS.createNode(parent, name, mode, dev);
      if (!suppressPersist) {
        if (FS.isDir(node.mode)) {
          const p = FS.getPath(node);
          if (shouldPersistPath(p)) scheduleMkdir(p);
        } else if (FS.isFile(node.mode)) {
          node._persistDirty = true;
        }
      }
      return node;
    },
    rename(oldNode: EmscriptenFsNode, newDir: EmscriptenFsNode, newName: string) {
      const oldPath = FS.getPath(oldNode);
      const isDir = FS.isDir(oldNode.mode);
      MEMFS.node_ops.rename(oldNode, newDir, newName);
      if (suppressPersist) return;

      const newPath = FS.getPath(oldNode);
      if (isDir) {
        if (shouldPersistPath(oldPath)) scheduleRmdir(oldPath);
        queueDirectorySubtree(oldNode);
      } else if (FS.isFile(oldNode.mode)) {
        if (shouldPersistPath(oldPath)) scheduleDelete(oldPath);
        if (shouldPersistPath(newPath)) scheduleWrite(newPath, copyNodeBytes(oldNode));
        oldNode._persistDirty = false;
      }
    },
    unlink(parent: EmscriptenFsNode, name: string) {
      let fullPath: string | null = null;
      if (!suppressPersist) {
        try {
          const pPath = FS.getPath(parent);
          fullPath = pPath === '/' ? `/${name}` : `${pPath}/${name}`;
        } catch {
          // Ignore path lookup errors.
        }
      }
      MEMFS.node_ops.unlink(parent, name);
      if (!suppressPersist && fullPath && shouldPersistPath(fullPath)) {
        scheduleDelete(fullPath);
      }
    },
    rmdir(parent: EmscriptenFsNode, name: string) {
      let fullPath: string | null = null;
      if (!suppressPersist) {
        try {
          const pPath = FS.getPath(parent);
          fullPath = pPath === '/' ? `/${name}` : `${pPath}/${name}`;
        } catch {
          // Ignore path lookup errors.
        }
      }
      MEMFS.node_ops.rmdir(parent, name);
      if (!suppressPersist && fullPath && shouldPersistPath(fullPath)) {
        scheduleRmdir(fullPath);
      }
    },
  };

  const persistFileNodeOps = {
    getattr: MEMFS.node_ops.getattr,
    setattr(node: EmscriptenFsNode, attr: { size?: number } | null | undefined) {
      MEMFS.node_ops.setattr(node, attr);
      if (!suppressPersist && attr && attr.size !== undefined) {
        node._persistDirty = true;
        const linked = Boolean(node.parent && node.parent.contents && node.parent.contents[node.name] === node);
        if (linked) {
          const p = FS.getPath(node);
          if (shouldPersistPath(p)) {
            scheduleWrite(p, copyNodeBytes(node));
            node._persistDirty = false;
          }
        }
      }
    },
  };

  const persistFileStreamOps = {
    llseek: MEMFS.stream_ops.llseek,
    read: MEMFS.stream_ops.read,
    mmap: MEMFS.stream_ops.mmap,
    msync: MEMFS.stream_ops.msync,
    write(stream: EmscriptenFsStream, buffer: unknown, offset: number, length: number, position: number, canOwn: boolean) {
      const written = MEMFS.stream_ops.write(stream, buffer, offset, length, position, canOwn);
      if (!suppressPersist && stream && stream.node) {
        stream.node._persistDirty = true;
        stream._persistWrote = true;
      }
      return written;
    },
    allocate(stream: EmscriptenFsStream, offset: number, length: number) {
      MEMFS.stream_ops.allocate(stream, offset, length);
      if (!suppressPersist && stream && stream.node) {
        stream.node._persistDirty = true;
        stream._persistWrote = true;
      }
    },
    close(stream: EmscriptenFsStream) {
      if (!suppressPersist && stream && stream.node && (stream.node._persistDirty || stream._persistWrote)) {
        const node = stream.node;
        node._persistDirty = false;
        stream._persistWrote = false;
        const linked = Boolean(node.parent && node.parent.contents && node.parent.contents[node.name] === node);
        if (linked) {
          const p = FS.getPath(node);
          if (shouldPersistPath(p)) {
            scheduleWrite(p, copyNodeBytes(node));
          }
        }
      }
    },
  };

  const PERSISTFS = {
    mount() {
      return PERSISTFS.createNode(null, '/', 16384 | 511, 0);
    },
    createNode(parent: EmscriptenFsNode | null, name: string, mode: number, dev: number) {
      const node = MEMFS.createNode(parent, name, mode, dev);
      if (FS.isDir(node.mode)) {
        node.node_ops = persistDirNodeOps;
      } else if (FS.isFile(node.mode)) {
        node.node_ops = persistFileNodeOps;
        node.stream_ops = persistFileStreamOps;
        node._persistDirty = false;
      }
      return node;
    },
    syncfs(_mount: unknown, populate: boolean, callback: (err: unknown) => void) {
      if (populate) {
        callback(null);
        return;
      }
      flushPersistence().then(
        () => callback(null),
        (err) => callback(err),
      );
    },
  };

  return PERSISTFS;
}

async function walkOpfsDirectory(dirHandle: OpfsDirHandle, relPrefix: string, emscriptenFS: EmscriptenFS | null): Promise<void> {
  for await (const [name, handle] of dirHandle.entries()) {
    const rel = relPrefix ? `${relPrefix}/${name}` : name;
    const fullPath = `${persistRootPrefix}/${rel}`;
    if (handle.kind === 'directory') {
      if (emscriptenFS && shouldPersistPath(fullPath)) {
        try {
          emscriptenFS.mkdirTree(fullPath);
        } catch {
          // Directory may already exist.
        }
      }
      opfsDirHandleCache.set(rel, handle);
      await walkOpfsDirectory(handle, rel, emscriptenFS);
    } else if (handle.kind === 'file') {
      if (!shouldPersistPath(fullPath)) continue;
      try {
        const file = await handle.getFile();
        const buf = new Uint8Array(await file.arrayBuffer());
        if (emscriptenFS) {
          const parentDir = getParentPersistPath(fullPath);
          if (parentDir && parentDir !== '/') {
            try {
              emscriptenFS.mkdirTree(parentDir);
            } catch {
              // Ignore existing parent directories.
            }
          }
          emscriptenFS.writeFile(fullPath, buf, { canOwn: true });
          try {
            emscriptenFS.utime(fullPath, file.lastModified, file.lastModified);
          } catch {
            // Ignore mtime errors.
          }
        } else {
          hydratedFiles.push({ path: fullPath, bytes: buf });
        }
        hydratedFileCount++;
      } catch (err) {
        console.warn('[Persistence] OPFS read failed:', rel, err);
      }
    }
  }
}

async function openIndexedDbStorage(): Promise<IDBDatabase> {
  return await new Promise((resolve, reject) => {
    if (typeof indexedDB === 'undefined') {
      reject(new Error('IndexedDB unavailable'));
      return;
    }
    const req = indexedDB.open('OsuWasmFS', 1);
    req.onupgradeneeded = () => {
      const db = req.result;
      if (!db.objectStoreNames.contains('files')) {
        db.createObjectStore('files', { keyPath: 'path' });
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error || new Error('IndexedDB open failed'));
  });
}

async function loadAllIndexedDbFiles(db: IDBDatabase): Promise<IndexedDbFileRecord[]> {
  return await new Promise((resolve, reject) => {
    const tx = db.transaction('files', 'readonly');
    const store = tx.objectStore('files');
    const req = store.getAll();
    req.onsuccess = () => resolve((req.result as IndexedDbFileRecord[]) || []);
    req.onerror = () => reject(req.error || new Error('IndexedDB getAll failed'));
  });
}

async function probeOpfsWritable(dirHandle: OpfsDirHandle): Promise<void> {
  const probeName = '.persist_probe';
  const fileHandle = await dirHandle.getFileHandle(probeName, { create: true });
  if (typeof fileHandle.createWritable !== 'function') {
    throw new Error('FileSystemFileHandle.createWritable is not supported');
  }
  const writable = await fileHandle.createWritable();
  await writable.close();
  try {
    await dirHandle.removeEntry(probeName);
  } catch {
    // Ignore cleanup errors.
  }
}

export async function initPersistence(rootPrefix = '/wasm-storage', emscriptenFS: EmscriptenFS | null = null): Promise<string> {
  persistRootPrefix = normalizePersistPath(rootPrefix) || '/wasm-storage';
  hydratedFiles.length = 0;
  hydratedFileCount = 0;
  opfsDirHandleCache.clear();
  pendingBatch.length = 0;
  pendingFileIndex.clear();
  vfsMounted = false;

  if (navigator.storage && typeof navigator.storage.persist === 'function') {
    try {
      storagePersisted = Boolean(await navigator.storage.persist());
    } catch {
      storagePersisted = false;
    }
  }

  const canMountVfs = Boolean(emscriptenFS && emscriptenFS.filesystems && emscriptenFS.filesystems.MEMFS);
  if (canMountVfs && emscriptenFS) {
    try {
      emscriptenFS.mkdirTree(persistRootPrefix);
      const PERSISTFS = buildPersistFs(emscriptenFS);
      emscriptenFS.mount(PERSISTFS, {}, persistRootPrefix);
      vfsMounted = true;
    } catch (err) {
      console.warn('[Persistence] Failed to mount PERSISTFS, falling back to C# hooks:', err);
      vfsMounted = false;
    }
  }

  const fsForHydration = vfsMounted ? emscriptenFS : null;

  suppressPersist = true;
  try {
    try {
      if (navigator.storage && typeof navigator.storage.getDirectory === 'function') {
        const storageRoot = (await navigator.storage.getDirectory()) as unknown as OpfsDirHandle;
        const candidateHandle = await storageRoot.getDirectoryHandle('osu-wasm-fs', { create: true });
        await probeOpfsWritable(candidateHandle);
        opfsRootHandle = candidateHandle;
        await walkOpfsDirectory(opfsRootHandle, '', fsForHydration);
        persistenceBackend = 'OPFS';
        console.log(`[Persistence] Initialized OPFS (persisted=${storagePersisted}, vfsMounted=${vfsMounted}, files=${hydratedFileCount})`);
        return persistenceBackend;
      }
    } catch (err) {
      console.warn('[Persistence] OPFS unavailable, falling back to IndexedDB:', err);
      opfsRootHandle = null;
      opfsDirHandleCache.clear();
    }

    try {
      idbDatabase = await openIndexedDbStorage();
      const records = await loadAllIndexedDbFiles(idbDatabase);
      if (fsForHydration) {
        for (const rec of records) {
          if (!rec || !rec.path || !rec.isDir) continue;
          const norm = normalizePersistPath(rec.path);
          if (!shouldPersistPath(norm)) continue;
          try {
            fsForHydration.mkdirTree(norm);
          } catch {
            // Directory may already exist.
          }
        }
      }
      for (const rec of records) {
        if (!rec || !rec.path || rec.isDir || !rec.bytes) continue;
        const norm = normalizePersistPath(rec.path);
        if (!shouldPersistPath(norm)) continue;
        const buf = rec.bytes instanceof Uint8Array ? rec.bytes : new Uint8Array(rec.bytes);
        if (fsForHydration) {
          const parentDir = getParentPersistPath(norm);
          if (parentDir && parentDir !== '/') {
            try {
              fsForHydration.mkdirTree(parentDir);
            } catch {
              // Ignore existing parent directories.
            }
          }
          fsForHydration.writeFile(norm, buf, { canOwn: true });
          if (typeof rec.mtime === 'number') {
            try {
              fsForHydration.utime(norm, rec.mtime, rec.mtime);
            } catch {
              // Ignore mtime errors.
            }
          }
        } else {
          hydratedFiles.push({ path: norm, bytes: buf });
        }
        hydratedFileCount++;
      }
      persistenceBackend = 'IndexedDB';
      console.log(
        `[Persistence] Initialized IndexedDB (persisted=${storagePersisted}, vfsMounted=${vfsMounted}, files=${hydratedFileCount})`,
      );
      return persistenceBackend;
    } catch (err) {
      console.warn('[Persistence] IndexedDB unavailable, using MemoryOnly:', err);
      idbDatabase = null;
    }

    persistenceBackend = 'MemoryOnly';
    console.log(`[Persistence] Initialized MemoryOnly (vfsMounted=${vfsMounted})`);
    return persistenceBackend;
  } finally {
    suppressPersist = false;
  }
}

export function persistGetHydratedCount(): number {
  return hydratedFileCount;
}

export function persistGetHydratedPath(index: number): string {
  return index >= 0 && index < hydratedFiles.length ? hydratedFiles[index].path : '';
}

export function persistGetHydratedSize(index: number): number {
  return index >= 0 && index < hydratedFiles.length ? hydratedFiles[index].bytes.byteLength : 0;
}

export function persistCopyHydratedBytes(index: number, dstMemoryView: WasmMemoryView): number {
  if (index < 0 || index >= hydratedFiles.length) return 0;
  const bytes = hydratedFiles[index].bytes;
  dstMemoryView.set(bytes);
  return bytes.byteLength;
}

export function persistClearHydratedCache(): void {
  hydratedFiles.length = 0;
}

export function persistWriteFile(fullPath: string, dataBytes: WasmMemoryView): void {
  const norm = normalizePersistPath(fullPath);
  if (!shouldPersistPath(norm)) return;

  // Copy synchronously while WASM MemoryView span is valid.
  const copy = new Uint8Array(dataBytes.byteLength);
  if (dataBytes.byteLength > 0) {
    dataBytes.copyTo(copy);
  }

  scheduleWrite(norm, copy);
}

export function persistDeleteFile(fullPath: string): void {
  scheduleDelete(fullPath);
}

export function persistDeleteDirectory(fullPath: string): void {
  scheduleRmdir(fullPath);
}
