// Dedicated Web Worker host for Hypera.Wasm (.NET 10 browser-wasm runtime).
// Keeps all VM stepping, Zstd bytecode/HEP decompression, and Skia rendering off the UI thread.

const textDecoder = new TextDecoder('utf-8');
const chunkHandles = new Map();
let nextChunkHandleId = 1;
let scratchChunkBuffer = new Uint8Array(256 * 1024);
let sharedFileReaderSync = null;

let wasmRuntime = null;
let wasmExports = null;
let initPromise = null;
const oskDictLoadPromises = new Map();

function normalizeOskLanguageInfo(language) {
  const raw = String(language || 'zh').trim().toLowerCase();
  if (raw === 'ja' || raw === 'ja-jp' || raw === 'japanesekana') {
    return { key: 'ja', fileName: 'ja_kana.hime' };
  }
  return { key: 'zh', fileName: 'zh_pinyin.hime' };
}

async function ensureOskDictionaryLoaded(exp, language) {
  const { key, fileName } = normalizeOskLanguageInfo(language);
  if (exp.HasOskDictionary(key)) {
    return true;
  }

  let pending = oskDictLoadPromises.get(key);
  if (!pending) {
    pending = (async () => {
      try {
        const url = new URL(`./ime/${fileName}`, import.meta.url).href;
        const resp = await fetch(url, { credentials: 'same-origin' });
        if (!resp.ok) {
          return false;
        }
        const bytes = new Uint8Array(await resp.arrayBuffer());
        return Boolean(exp.LoadOskDictionary(key, bytes));
      } catch {
        return false;
      } finally {
        if (!exp.HasOskDictionary(key)) {
          oskDictLoadPromises.delete(key);
        }
      }
    })();
    oskDictLoadPromises.set(key, pending);
  }

  return await pending;
}

function ensureScratchBuffer(minBytes) {
  if (scratchChunkBuffer.byteLength < minBytes) {
    scratchChunkBuffer = new Uint8Array(minBytes);
  }
  return scratchChunkBuffer;
}

function registerChunkHandle(entry) {
  const id = nextChunkHandleId++;
  chunkHandles.set(id, entry);
  return id;
}

function closeChunkHandle(handleId) {
  const entry = chunkHandles.get(handleId);
  if (!entry) {
    return;
  }
  chunkHandles.delete(handleId);
  if (entry.kind === 'opfs' && entry.syncHandle) {
    try {
      entry.syncHandle.close();
    } catch {
      // Ignore close errors during teardown.
    }
  }
}

globalThis.__hyperaReadChunk = function readChunk(handleId, offset, memoryView) {
  const entry = chunkHandles.get(handleId);
  if (!entry) {
    throw new Error(`Unknown Hypera chunk handle: ${handleId}`);
  }

  const requested = memoryView.byteLength;
  if (requested <= 0 || offset >= entry.size) {
    return 0;
  }

  const clamped = Math.min(requested, entry.size - offset);
  if (clamped <= 0) {
    return 0;
  }

  if (entry.kind === 'opfs') {
    const scratch = ensureScratchBuffer(clamped);
    const view = scratch.subarray(0, clamped);
    const bytesRead = entry.syncHandle.read(view, { at: offset });
    if (bytesRead > 0) {
      memoryView.set(view.subarray(0, bytesRead), 0);
    }
    return bytesRead;
  }

  if (entry.kind === 'blob') {
    if (!sharedFileReaderSync) {
      sharedFileReaderSync = new FileReaderSync();
    }
    const slice = entry.blob.slice(offset, offset + clamped);
    const ab = sharedFileReaderSync.readAsArrayBuffer(slice);
    const bytes = new Uint8Array(ab);
    if (bytes.byteLength > 0) {
      memoryView.set(bytes, 0);
    }
    return bytes.byteLength;
  }

  if (entry.kind === 'http-range') {
    const end = offset + clamped - 1;
    const xhr = new XMLHttpRequest();
    xhr.open('GET', entry.url, false);
    xhr.responseType = 'arraybuffer';
    xhr.withCredentials = entry.credentials !== 'omit';
    xhr.setRequestHeader('Range', `bytes=${offset}-${end}`);
    if (entry.etag) {
      xhr.setRequestHeader('If-Range', entry.etag);
    }
    if (entry.headers) {
      for (const [k, v] of Object.entries(entry.headers)) {
        xhr.setRequestHeader(k, v);
      }
    }
    xhr.send(null);

    if (xhr.status === 206) {
      const bytes = new Uint8Array(xhr.response);
      const copyLen = Math.min(clamped, bytes.byteLength);
      if (copyLen > 0) {
        memoryView.set(bytes.subarray(0, copyLen), 0);
      }
      return copyLen;
    }

    if (xhr.status === 200) {
      // Server ignored Range and returned the full payload; promote handle to Blob to avoid re-fetching.
      const fullBlob = new Blob([xhr.response]);
      entry.kind = 'blob';
      entry.blob = fullBlob;
      entry.size = fullBlob.size;
      if (!sharedFileReaderSync) {
        sharedFileReaderSync = new FileReaderSync();
      }
      const actualClamped = Math.min(clamped, fullBlob.size - offset);
      if (actualClamped <= 0) {
        return 0;
      }
      const ab = sharedFileReaderSync.readAsArrayBuffer(fullBlob.slice(offset, offset + actualClamped));
      const sliceBytes = new Uint8Array(ab);
      memoryView.set(sliceBytes, 0);
      return sliceBytes.byteLength;
    }

    throw new Error(`HTTP Range read failed (${xhr.status} ${xhr.statusText}) for '${entry.url}' at bytes=${offset}-${end}.`);
  }

  throw new Error(`Unsupported chunk handle kind: ${entry.kind}`);
};

globalThis.__hyperaCloseChunkHandle = function closeHandle(handleId) {
  closeChunkHandle(handleId);
};

// Reusable Worker-local OffscreenCanvas backing Hypera.Core's IGlyphRasterizer for missing CJK/emoji/symbol glyphs.
let glyphCanvas = null;
let glyphCtx = null;

function buildCssFont(fontFamily, fontSize, styleFlags) {
  const isBold = (styleFlags & 1) !== 0;
  const isItalic = (styleFlags & 2) !== 0;
  const families = [];
  if (fontFamily && typeof fontFamily === 'string') {
    const clean = fontFamily.trim().replace(/["\\]/g, '');
    if (clean) {
      families.push(`"${clean}"`);
    }
  }
  families.push('"Noto Sans CJK JP"', '"Noto Sans CJK SC"', '"Yu Gothic UI"', '"Meiryo"', '"Microsoft YaHei"', 'system-ui', 'sans-serif');
  return `${isItalic ? 'italic ' : ''}${isBold ? 'bold ' : ''}${fontSize}px ${families.join(', ')}`;
}

globalThis.__hyperaRasterizeGlyphRun = function rasterizeGlyphRun(
  cellsJoined,
  offsets,
  fontFamily,
  fontSize,
  styleFlags,
  outlineWidth
) {
  if (typeof OffscreenCanvas === 'undefined' || !cellsJoined || !offsets || offsets.length < 2 || fontSize <= 0) {
    return null;
  }

  try {
    const cells = cellsJoined.split('\0');
    if (cells.length === 0 || offsets.length < cells.length + 1) {
      return null;
    }

    if (!glyphCanvas) {
      glyphCanvas = new OffscreenCanvas(256, 64);
      glyphCtx = glyphCanvas.getContext('2d', { willReadFrequently: true });
    }
    if (!glyphCtx) {
      return null;
    }

    const ctx = glyphCtx;
    const cssFont = buildCssFont(fontFamily, fontSize, styleFlags | 0);
    ctx.font = cssFont;
    ctx.textBaseline = 'alphabetic';
    ctx.textAlign = 'left';

    const runEnd = Math.max(fontSize, Number(offsets[cells.length]) || 0);
    const pad = Math.ceil(Math.max(0, Number(outlineWidth) || 0) * 2) + 4;

    let maxAscent = Math.ceil(fontSize * 0.9);
    let maxDescent = Math.ceil(fontSize * 0.3);
    let maxRight = runEnd;
    let hasNonWhitespace = false;

    for (let i = 0; i < cells.length; i++) {
      const text = cells[i];
      if (!text) continue;
      if (/\S/.test(text)) {
        hasNonWhitespace = true;
      }
      const m = ctx.measureText(text);
      if (Number.isFinite(m.actualBoundingBoxAscent) && m.actualBoundingBoxAscent > maxAscent) {
        maxAscent = Math.ceil(m.actualBoundingBoxAscent);
      }
      if (Number.isFinite(m.actualBoundingBoxDescent) && m.actualBoundingBoxDescent > maxDescent) {
        maxDescent = Math.ceil(m.actualBoundingBoxDescent);
      }
      const cellRight = (Number(offsets[i]) || 0) + Math.max(m.width || 0, m.actualBoundingBoxRight || 0);
      if (cellRight > maxRight) {
        maxRight = cellRight;
      }
    }

    const width = Math.max(1, Math.ceil(maxRight + pad * 2));
    const height = Math.max(1, Math.ceil(maxAscent + maxDescent + pad * 2));
    if (width * height > 4_000_000) {
      return null;
    }

    if (glyphCanvas.width < width || glyphCanvas.height < height) {
      glyphCanvas.width = Math.max(glyphCanvas.width, width);
      glyphCanvas.height = Math.max(glyphCanvas.height, height);
    }

    ctx.clearRect(0, 0, width, height);
    ctx.font = cssFont;
    ctx.textBaseline = 'alphabetic';
    ctx.textAlign = 'left';
    ctx.fillStyle = '#ffffff';
    ctx.strokeStyle = '#ffffff';

    const originX = pad;
    const originY = maxAscent + pad;
    const stroke = Number(outlineWidth) || 0;
    if (stroke > 0) {
      ctx.lineJoin = 'round';
      ctx.lineCap = 'round';
      ctx.lineWidth = stroke * 2;
    }

    for (let i = 0; i < cells.length; i++) {
      const text = cells[i];
      if (!text) continue;
      const x = originX + (Number(offsets[i]) || 0);
      if (stroke > 0) {
        ctx.strokeText(text, x, originY);
      } else {
        ctx.fillText(text, x, originY);
      }
    }

    const rgba = ctx.getImageData(0, 0, width, height).data;
    const pixelCount = width * height;
    const packed = new Uint8Array(16 + pixelCount);
    const header = new DataView(packed.buffer, packed.byteOffset, 16);
    header.setInt32(0, width, true);
    header.setInt32(4, height, true);
    header.setInt32(8, originX, true);
    header.setInt32(12, originY, true);

    let anyInk = false;
    for (let p = 0; p < pixelCount; p++) {
      const a = rgba[(p << 2) + 3];
      packed[16 + p] = a;
      if (a > 0) {
        anyInk = true;
      }
    }

    if (hasNonWhitespace && !anyInk) {
      return null;
    }

    return packed;
  } catch {
    return null;
  }
};

async function openOpfsSyncHandle(opfsPath) {
  if (typeof opfsPath !== 'string' || !opfsPath.trim()) {
    throw new Error('OPFS path must be a non-empty string.');
  }
  if (!navigator.storage || typeof navigator.storage.getDirectory !== 'function') {
    throw new Error('Origin Private File System (OPFS) is not available in this browser context.');
  }

  const segments = opfsPath.replace(/\\/g, '/').split('/').filter(Boolean);
  if (segments.length === 0) {
    throw new Error(`Invalid OPFS path: '${opfsPath}'.`);
  }
  for (const seg of segments) {
    if (seg === '.' || seg === '..') {
      throw new Error(`Path traversal segment '${seg}' is forbidden in OPFS path '${opfsPath}'.`);
    }
  }

  let dir = await navigator.storage.getDirectory();
  for (let i = 0; i < segments.length - 1; i++) {
    dir = await dir.getDirectoryHandle(segments[i], { create: false });
  }
  const fileHandle = await dir.getFileHandle(segments[segments.length - 1], { create: false });
  if (typeof fileHandle.createSyncAccessHandle !== 'function') {
    throw new Error('FileSystemFileHandle.createSyncAccessHandle() is not supported in this worker.');
  }
  const syncHandle = await fileHandle.createSyncAccessHandle();
  const size = syncHandle.getSize();
  return { syncHandle, size };
}

async function tryOpenCachedOpfsSyncHandle(opfsPath, expectedSize) {
  if (!opfsPath || !navigator.storage || typeof navigator.storage.getDirectory !== 'function') {
    return null;
  }
  try {
    const opened = await openOpfsSyncHandle(opfsPath);
    if (expectedSize > 0 && opened.size !== expectedSize) {
      opened.syncHandle.close();
      return null;
    }
    return opened;
  } catch {
    return null;
  }
}

async function probeRemoteHepUrl(url, credentials = 'same-origin', headers = null) {
  const reqHeaders = new Headers(headers || undefined);
  let size = -1;
  let acceptRanges = false;
  let etag = null;

  try {
    const headResp = await fetch(url, {
      method: 'HEAD',
      credentials,
      headers: reqHeaders,
    });
    if (headResp.ok) {
      const lenHeader = headResp.headers.get('content-length');
      if (lenHeader && /^\d+$/.test(lenHeader)) {
        size = Number(lenHeader);
      }
      const ar = (headResp.headers.get('accept-ranges') || '').toLowerCase();
      acceptRanges = ar.includes('bytes');
      etag = headResp.headers.get('etag');
    } else if (headResp.status === 401 || headResp.status === 403 || headResp.status === 404) {
      throw new Error(`Failed to access remote .hep package (${headResp.status} ${headResp.statusText}).`);
    }
  } catch (err) {
    if (err instanceof Error && err.message.startsWith('Failed to access remote .hep')) {
      throw err;
    }
    // Fall through to 1-byte Range probe if HEAD is blocked by proxy.
  }

  if (size <= 0 || !acceptRanges) {
    const rangeHeaders = new Headers(headers || undefined);
    rangeHeaders.set('Range', 'bytes=0-0');
    const probeResp = await fetch(url, {
      method: 'GET',
      credentials,
      headers: rangeHeaders,
    });
    if (!probeResp.ok && probeResp.status !== 206) {
      throw new Error(`Failed to probe remote .hep package (${probeResp.status} ${probeResp.statusText}).`);
    }
    etag = etag || probeResp.headers.get('etag');
    if (probeResp.status === 206) {
      acceptRanges = true;
      const cr = probeResp.headers.get('content-range') || '';
      const match = /bytes\s+\d+-\d+\/(\d+)/i.exec(cr);
      if (match) {
        size = Number(match[1]);
      }
      await probeResp.body?.cancel().catch(() => {});
    } else {
      // Server returned 200 full body instead of 206; capture as Blob directly so we don't download twice.
      const blob = await probeResp.blob();
      return {
        size: blob.size,
        acceptRanges: false,
        etag,
        fallbackBlob: blob,
      };
    }
  }

  if (size <= 0) {
    const fullResp = await fetch(url, { method: 'GET', credentials, headers: reqHeaders });
    if (!fullResp.ok) {
      throw new Error(`Failed to download remote .hep package (${fullResp.status} ${fullResp.statusText}).`);
    }
    const blob = await fullResp.blob();
    return {
      size: blob.size,
      acceptRanges: false,
      etag: etag || fullResp.headers.get('etag'),
      fallbackBlob: blob,
    };
  }

  return { size, acceptRanges, etag, fallbackBlob: null };
}

function toOwnedUint8Array(value) {
  if (!value) {
    return null;
  }
  const u8 = value instanceof Uint8Array ? value : new Uint8Array(value);
  return u8.slice();
}

function unpackEnvelope(packed) {
  if (!packed || packed.byteLength < 4) {
    throw new Error(`Malformed Hypera binary envelope (${packed ? packed.byteLength : 0} bytes).`);
  }
  const view = new DataView(packed.buffer, packed.byteOffset, packed.byteLength);
  const metaLen = view.getUint32(0, true);
  if (4 + metaLen > packed.byteLength) {
    throw new Error(`Binary envelope header length (${metaLen}) exceeds payload size (${packed.byteLength - 4}).`);
  }
  const metaJson = metaLen > 0 ? textDecoder.decode(packed.subarray(4, 4 + metaLen)) : '';
  const meta = metaJson ? JSON.parse(metaJson) : null;
  const data = packed.slice(4 + metaLen);
  return { meta, data };
}

function parseJsonOrNull(json) {
  return json ? JSON.parse(json) : null;
}

function serializeOptions(options) {
  return options ? JSON.stringify(options) : null;
}

async function ensureInitialized(config = {}) {
  if (wasmExports) {
    return wasmExports;
  }
  if (!initPromise) {
    initPromise = (async () => {
      const dotnetUrl = config.dotnetUrl || new URL('./_framework/dotnet.js', import.meta.url).href;
      const mod = await import(dotnetUrl);
      const builder = mod.dotnet.withDiagnosticTracing(Boolean(config.diagnosticTracing));
      wasmRuntime = await builder.create();
      const runtimeConfig = wasmRuntime.getConfig();
      const assemblyExports = await wasmRuntime.getAssemblyExports(runtimeConfig.mainAssemblyName);
      const exportsObj = assemblyExports?.Hypera?.Wasm?.Interop?.HyperaWasmExports;
      if (!exportsObj) {
        throw new Error('Failed to locate Hypera.Wasm.Interop.HyperaWasmExports in loaded WebAssembly assembly.');
      }
      wasmExports = exportsObj;
      return wasmExports;
    })();
  }
  return initPromise;
}

async function dispatchRpc(method, params = {}) {
  if (method === 'init') {
    const exp = await ensureInitialized(params);
    return { result: JSON.parse(exp.GetRuntimeInfoJson()) };
  }

  const exp = await ensureInitialized();

  switch (method) {
    case 'getRuntimeInfo':
      return { result: JSON.parse(exp.GetRuntimeInfoJson()) };

    case 'mountHepBytes': {
      const bytes = params.bytes instanceof Uint8Array ? params.bytes : new Uint8Array(params.bytes);
      const res = JSON.parse(exp.MountHepBytes(bytes, serializeOptions(params.options)));
      return { result: res };
    }

    case 'mountHepFromFile': {
      const blob = params.file;
      if (!(blob instanceof Blob)) {
        throw new Error('mountHepFromFile requires a File or Blob instance.');
      }
      const handleId = registerChunkHandle({ kind: 'blob', blob, size: blob.size });
      try {
        const opts = { ...(params.options || {}) };
        if (!opts.fileName && typeof blob.name === 'string' && blob.name) {
          opts.fileName = blob.name;
        }
        const res = JSON.parse(
          exp.MountHepChunkHandle(
            handleId,
            blob.size,
            serializeOptions(opts),
            params.pageSize || 0,
            params.maxCachedPages || 0
          )
        );
        return { result: res };
      } catch (err) {
        closeChunkHandle(handleId);
        throw err;
      }
    }

    case 'mountHepFromOpfs': {
      const { syncHandle, size } = await openOpfsSyncHandle(params.path);
      const handleId = registerChunkHandle({ kind: 'opfs', syncHandle, size });
      try {
        const opts = { ...(params.options || {}) };
        if (!opts.fileName) {
          opts.fileName = params.path.split('/').pop() || 'opfs.hep';
        }
        const res = JSON.parse(
          exp.MountHepChunkHandle(
            handleId,
            size,
            serializeOptions(opts),
            params.pageSize || 0,
            params.maxCachedPages || 0
          )
        );
        return { result: { ...res, transport: 'opfs', byteLength: size } };
      } catch (err) {
        closeChunkHandle(handleId);
        throw err;
      }
    }

    case 'mountHepFromUrl': {
      const url = String(params.url || '');
      if (!url) {
        throw new Error('mountHepFromUrl requires a non-empty URL.');
      }
      const credentials = params.credentials || 'same-origin';
      const headers = params.headers || null;
      const expectedSize = Number(params.expectedByteSize || 0);

      // Fast path: if cached in OPFS with matching byte size, mount locally without network I/O.
      const cachedOpfs = await tryOpenCachedOpfsSyncHandle(params.opfsCachePath, expectedSize);
      if (cachedOpfs) {
        const handleId = registerChunkHandle({ kind: 'opfs', syncHandle: cachedOpfs.syncHandle, size: cachedOpfs.size });
        try {
          const opts = { ...(params.options || {}) };
          if (!opts.fileName) {
            opts.fileName = url.split('/').pop()?.split('?')[0] || 'remote.hep';
          }
          const res = JSON.parse(
            exp.MountHepChunkHandle(
              handleId,
              cachedOpfs.size,
              serializeOptions(opts),
              params.pageSize || 0,
              params.maxCachedPages || 0
            )
          );
          return { result: { ...res, transport: 'opfs-cache', byteLength: cachedOpfs.size } };
        } catch (err) {
          closeChunkHandle(handleId);
          throw err;
        }
      }

      const probe = await probeRemoteHepUrl(url, credentials, headers);
      let handleId;
      let transport;
      if (probe.fallbackBlob) {
        handleId = registerChunkHandle({ kind: 'blob', blob: probe.fallbackBlob, size: probe.size });
        transport = 'http-blob';
      } else {
        handleId = registerChunkHandle({
          kind: 'http-range',
          url,
          size: probe.size,
          credentials,
          headers,
          etag: params.etag || probe.etag || null,
        });
        transport = 'http-range';
      }

      try {
        const opts = { ...(params.options || {}) };
        if (!opts.fileName) {
          opts.fileName = url.split('/').pop()?.split('?')[0] || 'remote.hep';
        }
        const res = JSON.parse(
          exp.MountHepChunkHandle(
            handleId,
            probe.size,
            serializeOptions(opts),
            params.pageSize || 0,
            params.maxCachedPages || 0
          )
        );
        return { result: { ...res, transport, byteLength: probe.size, etag: probe.etag || params.etag || null } };
      } catch (err) {
        closeChunkHandle(handleId);
        throw err;
      }
    }

    case 'mountZipBytes': {
      const bytes = params.bytes instanceof Uint8Array ? params.bytes : new Uint8Array(params.bytes);
      const res = JSON.parse(exp.MountZipBytes(bytes, serializeOptions(params.options)));
      return { result: res };
    }

    case 'closeSession':
      return { result: Boolean(exp.CloseSession(params.sessionId)) };

    case 'getPluginReport':
      return {
        result: JSON.parse(
          exp.GetPluginReportJson(params.sessionId, params.languageCode ?? null)
        ),
      };

    case 'step':
      return { result: JSON.parse(exp.Step(params.sessionId, params.maxInstructions || 0)) };

    case 'submitInput':
      return {
        result: JSON.parse(exp.SubmitInputJson(params.sessionId, JSON.stringify(params.request || {}))),
      };

    case 'hitTestAndClick':
      return {
        result: JSON.parse(
          exp.HitTestAndClick(
            params.sessionId,
            Number(params.logicalX || 0),
            Number(params.logicalY || 0),
            params.mouseButton ?? 0,
            params.submitIfInteractive ?? true
          )
        ),
      };

    case 'undo':
      return { result: JSON.parse(exp.Undo(params.sessionId)) };

    case 'scroll':
      return {
        result: JSON.parse(
          exp.Scroll(params.sessionId, params.deltaLines || 0, Boolean(params.scrollToBottom))
        ),
      };

    case 'setScrollOffset':
      return { result: JSON.parse(exp.SetScrollOffset(params.sessionId, params.offset || 0)) };

    case 'setMessageSkip':
      return { result: JSON.parse(exp.SetMessageSkip(params.sessionId, Boolean(params.enabled))) };

    case 'captureRenderState':
      return {
        result: JSON.parse(
          exp.CaptureRenderStateJson(
            params.sessionId,
            Number(params.elapsedAnimationMs || 0),
            Number(params.afterAudioEventSequence || 0)
          )
        ),
      };

    case 'readAsset': {
      const packed = exp.ReadAssetEnvelope(
        params.sessionId,
        String(params.assetKey || ''),
        Number(params.elapsedAnimationMs || 0)
      );
      const { meta, data } = unpackEnvelope(packed);
      return {
        result: { meta, data },
        transfer: data.byteLength > 0 ? [data.buffer] : [],
      };
    }

    case 'renderFramePng': {
      const png = toOwnedUint8Array(
        exp.RenderFramePng(
          params.sessionId,
          params.physicalWidth || 0,
          params.physicalHeight || 0,
          Number(params.elapsedAnimationMs || 0)
        )
      );
      return {
        result: png,
        transfer: png && png.byteLength > 0 ? [png.buffer] : [],
      };
    }

    case 'renderFrameRgba': {
      const packed = exp.RenderFrameRgbaEnvelope(
        params.sessionId,
        params.physicalWidth || 0,
        params.physicalHeight || 0,
        Number(params.elapsedAnimationMs || 0)
      );
      const { meta, data } = unpackEnvelope(packed);
      return {
        result: { width: meta.width, height: meta.height, pixels: data },
        transfer: data.byteLength > 0 ? [data.buffer] : [],
      };
    }

    case 'exportSaveState': {
      const packed = exp.ExportSaveStateEnvelope(params.sessionId, params.summary ?? null);
      const { meta, data } = unpackEnvelope(packed);
      return {
        result: { meta, bytes: data },
        transfer: data.byteLength > 0 ? [data.buffer] : [],
      };
    }

    case 'importSaveState': {
      const bytes = params.bytes instanceof Uint8Array ? params.bytes : new Uint8Array(params.bytes);
      return {
        result: JSON.parse(exp.ImportSaveState(params.sessionId, bytes, params.pushUndo ?? true)),
      };
    }

    case 'listSaveFiles':
      return { result: JSON.parse(exp.ListSaveFilesJson(params.sessionId)) };

    case 'seedSaveFile': {
      const bytes = params.data instanceof Uint8Array ? params.data : new Uint8Array(params.data);
      exp.SeedSaveFile(params.sessionId, String(params.relativePath), bytes);
      return { result: true };
    }

    case 'writeSaveFile': {
      const bytes = params.data instanceof Uint8Array ? params.data : new Uint8Array(params.data);
      exp.WriteSaveFile(params.sessionId, String(params.relativePath), bytes);
      return { result: true };
    }

    case 'readSaveFile': {
      const raw = exp.ReadSaveFile(params.sessionId, String(params.relativePath));
      const data = toOwnedUint8Array(raw);
      return {
        result: data,
        transfer: data && data.byteLength > 0 ? [data.buffer] : [],
      };
    }

    case 'deleteSaveFile':
      return { result: Boolean(exp.DeleteSaveFile(params.sessionId, String(params.relativePath))) };

    case 'drainDirtySaveChanges': {
      const entries = JSON.parse(exp.DrainDirtySaveChangesJson(params.sessionId));
      const transfer = [];
      const changes = [];
      for (const entry of entries) {
        if (entry.deleted) {
          changes.push({ relativePath: entry.relativePath, deleted: true, data: null });
        } else {
          const data = toOwnedUint8Array(exp.ReadSaveFile(params.sessionId, entry.relativePath));
          if (data && data.byteLength > 0) {
            transfer.push(data.buffer);
          }
          changes.push({ relativePath: entry.relativePath, deleted: false, data });
        }
      }
      return { result: changes, transfer };
    }

    case 'getReplayStatus':
      return { result: JSON.parse(exp.GetReplayStatusJson(params.sessionId)) };

    case 'startReplayRecording':
      return {
        result: JSON.parse(
          exp.StartReplayRecordingJson(params.sessionId, params.keyframeInterval ?? 10)
        ),
      };

    case 'stopReplayRecording': {
      const packed = exp.StopReplayRecordingEnvelope(params.sessionId, params.saveTape ?? true);
      const { meta, data } = unpackEnvelope(packed);
      return {
        result: { meta, bytes: data },
        transfer: data.byteLength > 0 ? [data.buffer] : [],
      };
    }

    case 'exportMinimalRepro': {
      const packed = exp.ExportMinimalReproEnvelope(params.sessionId, params.maxTrailingInputs ?? 50);
      const { meta, data } = unpackEnvelope(packed);
      return {
        result: { meta, bytes: data },
        transfer: data.byteLength > 0 ? [data.buffer] : [],
      };
    }

    case 'startReplayPlayback': {
      const bytes = params.bytes instanceof Uint8Array ? params.bytes : new Uint8Array(params.bytes);
      return { result: JSON.parse(exp.StartReplayPlaybackJson(params.sessionId, bytes)) };
    }

    case 'stepReplay':
      return { result: JSON.parse(exp.StepReplayJson(params.sessionId, params.steps ?? 1)) };

    case 'seekReplay':
      return { result: JSON.parse(exp.SeekReplayJson(params.sessionId, params.targetInputIndex ?? 0)) };

    case 'stopReplayPlayback':
      return { result: JSON.parse(exp.StopReplayPlaybackJson(params.sessionId)) };

    case 'getCharacters':
      return { result: JSON.parse(exp.GetCharactersJson(params.sessionId)) };

    case 'listVariables':
      return {
        result: JSON.parse(
          exp.ListVariablesJson(params.sessionId, params.request ? JSON.stringify(params.request) : null)
        ),
      };

    case 'inspectVariable':
      return {
        result: parseJsonOrNull(
          exp.InspectVariableJson(params.sessionId, JSON.stringify(params.request || {}))
        ),
      };

    case 'setVariable':
      return {
        result: JSON.parse(exp.SetVariableJson(params.sessionId, JSON.stringify(params.request || {}))),
      };

    case 'scanVariables':
      return {
        result: JSON.parse(exp.ScanVariablesJson(params.sessionId, JSON.stringify(params.request || {}))),
      };

    case 'executeSideConsole':
      return {
        result: JSON.parse(
          exp.ExecuteSideConsoleJson(params.sessionId, JSON.stringify(params.request || {}))
        ),
      };

    case 'preloadOskDictionary': {
      const lang = String(params.language || 'zh');
      const loaded = await ensureOskDictionaryLoaded(exp, lang);
      return { result: loaded };
    }

    case 'queryOskCandidates': {
      const lang = String(params.language || 'zh');
      await ensureOskDictionaryLoaded(exp, lang);
      return {
        result: JSON.parse(
          exp.QueryOskCandidatesJson(
            lang,
            String(params.reading || ''),
            params.page ?? 0,
            params.pageSize ?? 8
          )
        ),
      };
    }

    case 'recordOskSelection':
      exp.RecordOskSelection(
        String(params.language || 'zh'),
        String(params.reading || ''),
        String(params.candidate || '')
      );
      return { result: true };

    default:
      throw new Error(`Unknown Hypera WASM RPC method: '${method}'.`);
  }
}

self.addEventListener('message', async (event) => {
  const { id, method, params } = event.data || {};
  if (id === undefined || !method) {
    return;
  }

  try {
    const response = await dispatchRpc(method, params);
    const transfer = response.transfer || [];
    self.postMessage({ id, ok: true, result: response.result }, transfer);
  } catch (err) {
    self.postMessage({
      id,
      ok: false,
      error: {
        name: err?.name || 'Error',
        message: err?.message || String(err),
        stack: err?.stack || undefined,
      },
    });
  }
});
