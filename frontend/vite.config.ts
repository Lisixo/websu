import { createReadStream, statSync } from 'node:fs';
import type { IncomingMessage, ServerResponse } from 'node:http';
import { extname, join, resolve, sep } from 'node:path';
import solid from '@solidjs/vite-plugin';
import { defineConfig, type Plugin } from 'vite';
import tailwindcss from '@tailwindcss/vite'

const mimeTypes: Record<string, string> = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'application/javascript; charset=utf-8',
  '.mjs': 'application/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.map': 'application/json; charset=utf-8',
  '.wasm': 'application/wasm',
  '.webcil': 'application/octet-stream',
  '.dat': 'application/octet-stream',
  '.blat': 'application/octet-stream',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.ico': 'image/x-icon',
};

function setIsolationHeaders(res: ServerResponse): void {
  res.setHeader('Cross-Origin-Opener-Policy', 'same-origin');
  res.setHeader('Cross-Origin-Embedder-Policy', 'require-corp');
  res.setHeader('Cross-Origin-Resource-Policy', 'same-origin');
}

function isFile(p: string): boolean {
  try {
    return statSync(p).isFile();
  } catch {
    return false;
  }
}

function resolveFrameworkRoot(frontendDir: string): string {
  const explicitRoot = process.env.OSU_WASM_FRAMEWORK_ROOT?.trim();
  if (explicitRoot) {
    return resolve(explicitRoot);
  }

  const mode = (process.env.OSU_WASM_MODE || 'auto').toLowerCase();
  const outputDir = resolve(frontendDir, '..', 'build', 'output', 'wwwroot', '_framework');
  const hasOutput = isFile(join(outputDir, 'dotnet.js'));

  const preferred = process.env.OSU_WASM_CONFIG || 'Release';
  const candidates = [preferred, 'Release', 'Debug'];
  let buildDir: string | null = null;
  for (const cfg of candidates) {
    const dir = resolve(
      frontendDir,
      '..',
      'build',
      'bin',
      'OsuWasm.Host',
      cfg.toLowerCase(),
      'wwwroot',
      '_framework',
    );
    if (isFile(join(dir, 'dotnet.js'))) {
      buildDir = dir;
      break;
    }
  }
  const fallbackDir = resolve(
    frontendDir,
    '..',
    'build',
    'bin',
    'OsuWasm.Host',
    preferred.toLowerCase(),
    'wwwroot',
    '_framework',
  );

  if (mode === 'publish') {
    return outputDir;
  }
  if (mode === 'build') {
    return buildDir ?? fallbackDir;
  }

  if (hasOutput && buildDir) {
    const outputMtime = statSync(join(outputDir, 'dotnet.js')).mtimeMs;
    const buildMtime = statSync(join(buildDir, 'dotnet.js')).mtimeMs;
    return outputMtime >= buildMtime ? outputDir : buildDir;
  }

  if (hasOutput) {
    return outputDir;
  }
  if (buildDir) {
    return buildDir;
  }
  return fallbackDir;
}

function handleFrameworkRequest(
  req: IncomingMessage,
  res: ServerResponse,
  frameworkRoot: string,
  urlPath: string,
): boolean {
  let rel = '';
  try {
    rel = decodeURIComponent(urlPath.replace(/^\/+_framework\/?/i, ''));
  } catch {
    res.statusCode = 400;
    res.end('Bad request');
    return true;
  }
  if (!rel) return false;

  const base = resolve(frameworkRoot);
  const fullPath = resolve(base, rel);
  if (!fullPath.startsWith(base + sep) || !isFile(fullPath)) {
    return false;
  }

  setIsolationHeaders(res);
  const ext = extname(fullPath).toLowerCase();
  res.setHeader('Content-Type', mimeTypes[ext] ?? 'application/octet-stream');

  const immutable = ext === '.wasm' || ext === '.dat' || ext === '.webcil';
  res.setHeader('Cache-Control', immutable ? 'public, max-age=31536000, immutable' : 'no-store');

  const acceptEnc = typeof req.headers['accept-encoding'] === 'string' ? req.headers['accept-encoding'] : '';
  const brPath = `${fullPath}.br`;
  const gzPath = `${fullPath}.gz`;
  let servePath = fullPath;
  if (acceptEnc.includes('br') && isFile(brPath)) {
    res.setHeader('Content-Encoding', 'br');
    res.setHeader('Vary', 'Accept-Encoding');
    servePath = brPath;
  } else if (acceptEnc.includes('gzip') && isFile(gzPath)) {
    res.setHeader('Content-Encoding', 'gzip');
    res.setHeader('Vary', 'Accept-Encoding');
    servePath = gzPath;
  }

  res.statusCode = 200;
  createReadStream(servePath).pipe(res);
  return true;
}

function osuWasmHostPlugin(): Plugin {
  const frontendDir = import.meta.dirname;
  let lastLoggedRoot: string | null = null;
  const attachMiddleware = (middlewares: {
    use: (fn: (req: IncomingMessage, res: ServerResponse, next: () => void) => void) => void;
  }) => {
    middlewares.use((req, res, next) => {
      const rawUrl = req.url || '/';
      const url = new URL(rawUrl, 'http://localhost');
      const pathnameLower = url.pathname.toLowerCase();

      if (pathnameLower.startsWith('/_framework/')) {
        const frameworkRoot = resolveFrameworkRoot(frontendDir);
        if (frameworkRoot !== lastLoggedRoot) {
          lastLoggedRoot = frameworkRoot;
          console.log(`[osu-wasm-host] Serving /_framework from ${frameworkRoot}`);
        }
        if (handleFrameworkRequest(req, res, frameworkRoot, url.pathname)) {
          return;
        }

        res.statusCode = 404;
        res.setHeader('Content-Type', 'text/plain; charset=utf-8');
        res.setHeader('Cache-Control', 'no-store');
        res.end(`Not found: ${url.pathname}\n`);
        return;
      }

      next();
    });
  };

  return {
    name: 'osu-wasm-host-middleware',
    configureServer(server) {
      attachMiddleware(server.middlewares);
    },
    configurePreviewServer(server) {
      attachMiddleware(server.middlewares);
    },
  };
}

const isolationHeaders = {
  'Cross-Origin-Opener-Policy': 'same-origin',
  'Cross-Origin-Embedder-Policy': 'require-corp',
  'Cross-Origin-Resource-Policy': 'same-origin',
};

export default defineConfig({
  plugins: [solid(), tailwindcss(), osuWasmHostPlugin()],
  server: {
    headers: isolationHeaders,
  },
  preview: {
    headers: isolationHeaders,
  },
  build: {
    outDir: '../build/frontend',
    emptyOutDir: true,
    rolldownOptions: {
      output: {
        entryFileNames: 'main.js',
        chunkFileNames: 'assets/[name]-[hash].js',
        assetFileNames: 'assets/[name]-[hash][extname]',
      },
    },
  },
});
