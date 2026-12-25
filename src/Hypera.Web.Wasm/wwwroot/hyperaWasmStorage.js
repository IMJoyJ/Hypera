// IndexedDB + native browser file picker bridge for Hypera.Web.Wasm offline PWA host.

const DB_NAME = 'hypera-web-wasm-v1';
const DB_VERSION = 1;
let dbPromise = null;

function openDb() {
  if (!dbPromise) {
    dbPromise = new Promise((resolve, reject) => {
      const req = indexedDB.open(DB_NAME, DB_VERSION);
      req.onupgradeneeded = () => {
        const db = req.result;
        if (!db.objectStoreNames.contains('kv')) {
          db.createObjectStore('kv', { keyPath: 'key' });
        }
        if (!db.objectStoreNames.contains('packages')) {
          db.createObjectStore('packages', { keyPath: 'key' });
        }
        if (!db.objectStoreNames.contains('saves')) {
          const store = db.createObjectStore('saves', { keyPath: ['appId', 'relativePath'] });
          store.createIndex('byApp', 'appId', { unique: false });
        }
        if (!db.objectStoreNames.contains('savestates')) {
          const store = db.createObjectStore('savestates', { keyPath: ['userId', 'appId', 'slotIndex'] });
          store.createIndex('byUserApp', ['userId', 'appId'], { unique: false });
        }
      };
      req.onsuccess = () => resolve(req.result);
      req.onerror = () => reject(req.error);
    });
  }
  return dbPromise;
}

function reqPromise(req) {
  return new Promise((resolve, reject) => {
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

function txDone(tx) {
  return new Promise((resolve, reject) => {
    tx.oncomplete = () => resolve();
    tx.onerror = () => reject(tx.error);
    tx.onabort = () => reject(tx.error || new Error('IndexedDB transaction aborted.'));
  });
}

export async function kvGet(key) {
  const db = await openDb();
  const tx = db.transaction('kv', 'readonly');
  const rec = await reqPromise(tx.objectStore('kv').get(key));
  return rec ? rec.value : null;
}

export async function kvSet(key, value) {
  const db = await openDb();
  const tx = db.transaction('kv', 'readwrite');
  tx.objectStore('kv').put({ key, value, updatedAtUtc: new Date().toISOString() });
  await txDone(tx);
}

export async function kvDelete(key) {
  const db = await openDb();
  const tx = db.transaction('kv', 'readwrite');
  tx.objectStore('kv').delete(key);
  await txDone(tx);
}

function normalizeOpfsKey(key) {
  return String(key || '')
    .replace(/\\/g, '/')
    .split('/')
    .filter((s) => s && s !== '.' && s !== '..');
}

async function opfsGetParentDir(segments, create) {
  if (!navigator.storage || typeof navigator.storage.getDirectory !== 'function') {
    return null;
  }
  let dir = await navigator.storage.getDirectory();
  dir = await dir.getDirectoryHandle('hypera-pwa-packages', { create });
  for (let i = 0; i < segments.length - 1; i++) {
    dir = await dir.getDirectoryHandle(segments[i], { create });
  }
  return dir;
}

async function tryOpfsPutStreamOrBytes(key, dataOrBlob) {
  const segments = normalizeOpfsKey(key);
  if (segments.length === 0) return null;
  try {
    const dir = await opfsGetParentDir(segments, true);
    if (!dir) return null;
    const handle = await dir.getFileHandle(segments[segments.length - 1], { create: true });
    if (typeof handle.createWritable !== 'function') return null;
    const writable = await handle.createWritable();
    let written = 0;
    try {
      if (dataOrBlob instanceof Blob && typeof dataOrBlob.stream === 'function') {
        const reader = dataOrBlob.stream().getReader();
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          await writable.write(value);
          written += value.byteLength;
        }
      } else {
        const u8 = dataOrBlob instanceof Uint8Array ? dataOrBlob : new Uint8Array(dataOrBlob);
        await writable.write(u8);
        written = u8.byteLength;
      }
      await writable.close();
      return written;
    } catch (err) {
      await writable.abort().catch(() => {});
      throw err;
    }
  } catch {
    return null;
  }
}

async function tryOpfsGetBytes(key) {
  const segments = normalizeOpfsKey(key);
  if (segments.length === 0) return null;
  try {
    const dir = await opfsGetParentDir(segments, false);
    if (!dir) return null;
    const handle = await dir.getFileHandle(segments[segments.length - 1], { create: false });
    const file = await handle.getFile();
    return new Uint8Array(await file.arrayBuffer());
  } catch {
    return null;
  }
}

async function tryOpfsDelete(key) {
  const segments = normalizeOpfsKey(key);
  if (segments.length === 0) return;
  try {
    const dir = await opfsGetParentDir(segments, false);
    if (!dir) return;
    await dir.removeEntry(segments[segments.length - 1]);
  } catch {
    // Ignore missing entry
  }
}

export async function putPackageBytes(key, fileName, bytes) {
  const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
  const opfsWritten = await tryOpfsPutStreamOrBytes(key, u8);
  if (opfsWritten !== null) {
    return opfsWritten;
  }
  const copy = u8.slice();
  const db = await openDb();
  const tx = db.transaction('packages', 'readwrite');
  tx.objectStore('packages').put({
    key,
    fileName: fileName || key,
    byteSize: copy.byteLength,
    data: copy.buffer,
    updatedAtUtc: new Date().toISOString(),
  });
  await txDone(tx);
  return copy.byteLength;
}

export async function getPackageBytes(key) {
  const opfsBytes = await tryOpfsGetBytes(key);
  if (opfsBytes !== null) {
    return opfsBytes;
  }
  const db = await openDb();
  const tx = db.transaction('packages', 'readonly');
  const rec = await reqPromise(tx.objectStore('packages').get(key));
  if (!rec || !rec.data) {
    return null;
  }
  return new Uint8Array(rec.data);
}

export async function deletePackageBytes(key) {
  await tryOpfsDelete(key);
  const db = await openDb();
  const tx = db.transaction('packages', 'readwrite');
  tx.objectStore('packages').delete(key);
  await txDone(tx);
}

export function pickLocalPackageFile() {
  return new Promise((resolve, reject) => {
    const input = document.createElement('input');
    input.type = 'file';
    input.accept = '.hep,.zip';
    input.style.display = 'none';
    document.body.appendChild(input);

    let settled = false;
    const cleanup = () => {
      if (input.parentNode) {
        input.parentNode.removeChild(input);
      }
      window.removeEventListener('focus', onWindowFocus);
    };

    const onWindowFocus = () => {
      setTimeout(() => {
        if (!settled && (!input.files || input.files.length === 0)) {
          settled = true;
          cleanup();
          resolve(null);
        }
      }, 350);
    };

    input.addEventListener('cancel', () => {
      if (!settled) {
        settled = true;
        cleanup();
        resolve(null);
      }
    });

    input.addEventListener('change', async () => {
      if (settled) return;
      settled = true;
      const file = input.files && input.files[0];
      cleanup();
      if (!file) {
        resolve(null);
        return;
      }
      try {
        const key = `staged/${crypto.randomUUID()}/${file.name}`;
        const opfsWritten = await tryOpfsPutStreamOrBytes(key, file);
        if (opfsWritten === null) {
          const buf = await file.arrayBuffer();
          const db = await openDb();
          const tx = db.transaction('packages', 'readwrite');
          tx.objectStore('packages').put({
            key,
            fileName: file.name,
            byteSize: buf.byteLength,
            data: buf,
            updatedAtUtc: new Date().toISOString(),
          });
          await txDone(tx);
        }
        resolve({
          fullPath: key,
          fileName: file.name,
          byteSize: file.size,
        });
      } catch (err) {
        reject(err);
      }
    });

    window.addEventListener('focus', onWindowFocus);
    input.click();
  });
}

export async function listSaveFiles(appId) {
  const db = await openDb();
  const tx = db.transaction('saves', 'readonly');
  const index = tx.objectStore('saves').index('byApp');
  const rows = await reqPromise(index.getAll(IDBKeyRange.only(appId)));
  return (rows || []).map((r) => ({
    relativePath: r.relativePath,
    byteSize: r.byteSize || (r.data ? r.data.byteLength : 0),
    lastModifiedUtc: r.lastModifiedUtc || new Date().toISOString(),
  }));
}

export async function getSaveFileBytes(appId, relativePath) {
  const db = await openDb();
  const tx = db.transaction('saves', 'readonly');
  const rec = await reqPromise(tx.objectStore('saves').get([appId, relativePath]));
  if (!rec || !rec.data) {
    return null;
  }
  return new Uint8Array(rec.data);
}

export async function putSaveFileBytes(appId, relativePath, bytes) {
  const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
  const copy = u8.slice();
  const now = new Date().toISOString();
  const db = await openDb();
  const tx = db.transaction('saves', 'readwrite');
  tx.objectStore('saves').put({
    appId,
    relativePath,
    byteSize: copy.byteLength,
    data: copy.buffer,
    lastModifiedUtc: now,
  });
  await txDone(tx);
  return {
    relativePath,
    byteSize: copy.byteLength,
    lastModifiedUtc: now,
  };
}

export async function deleteSaveFile(appId, relativePath) {
  const db = await openDb();
  const tx = db.transaction('saves', 'readwrite');
  tx.objectStore('saves').delete([appId, relativePath]);
  await txDone(tx);
}

export async function clearAppSaves(appId) {
  const db = await openDb();
  const tx = db.transaction('saves', 'readwrite');
  const store = tx.objectStore('saves');
  const index = store.index('byApp');
  const req = index.openKeyCursor(IDBKeyRange.only(appId));
  await new Promise((resolve, reject) => {
    req.onsuccess = () => {
      const cursor = req.result;
      if (cursor) {
        store.delete(cursor.primaryKey);
        cursor.continue();
      } else {
        resolve();
      }
    };
    req.onerror = () => reject(req.error);
  });
  await txDone(tx);
}

export async function listSaveStateSlots(userId, appId) {
  const db = await openDb();
  const tx = db.transaction('savestates', 'readonly');
  const index = tx.objectStore('savestates').index('byUserApp');
  const rows = await reqPromise(index.getAll(IDBKeyRange.only([userId, appId])));
  return (rows || []).map((r) => ({
    slotIndex: r.slotIndex,
    exists: true,
    savedAtUtc: r.savedAtUtc || null,
    summary: r.summary || null,
    storedBytes: r.storedBytes || (r.hssBytes ? r.hssBytes.byteLength : 0),
    gameKey: r.gameKey || null,
    moduleFingerprint: r.moduleFingerprint || null,
  }));
}

export async function putSaveStateSlot(userId, appId, slotIndex, hssBytes, meta) {
  const u8 = hssBytes instanceof Uint8Array ? hssBytes : new Uint8Array(hssBytes);
  const copy = u8.slice();
  const db = await openDb();
  const tx = db.transaction('savestates', 'readwrite');
  tx.objectStore('savestates').put({
    userId,
    appId,
    slotIndex,
    hssBytes: copy.buffer,
    savedAtUtc: meta.savedAtUtc || new Date().toISOString(),
    summary: meta.summary || '',
    storedBytes: copy.byteLength,
    gameKey: meta.gameKey || '',
    moduleFingerprint: meta.moduleFingerprint || '',
  });
  await txDone(tx);
}

export async function getSaveStateSlotBytes(userId, appId, slotIndex) {
  const db = await openDb();
  const tx = db.transaction('savestates', 'readonly');
  const rec = await reqPromise(tx.objectStore('savestates').get([userId, appId, slotIndex]));
  if (!rec || !rec.hssBytes) {
    return null;
  }
  return new Uint8Array(rec.hssBytes);
}

export async function deleteSaveStateSlot(userId, appId, slotIndex) {
  const db = await openDb();
  const tx = db.transaction('savestates', 'readwrite');
  const store = tx.objectStore('savestates');
  const existing = await reqPromise(store.get([userId, appId, slotIndex]));
  if (!existing) {
    return false;
  }
  store.delete([userId, appId, slotIndex]);
  await txDone(tx);
  return true;
}

let pwaGlyphCanvas = null;
let pwaGlyphCtx = null;

function buildPwaCssFont(fontFamily, fontSize, styleFlags) {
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

if (typeof globalThis.__hyperaRasterizeGlyphRun !== 'function') {
  globalThis.__hyperaRasterizeGlyphRun = function rasterizeGlyphRun(
    cellsJoined,
    offsets,
    fontFamily,
    fontSize,
    styleFlags,
    outlineWidth
  ) {
    if (!cellsJoined || !offsets || offsets.length < 2 || fontSize <= 0) {
      return null;
    }

    try {
      const cells = cellsJoined.split('\0');
      if (cells.length === 0 || offsets.length < cells.length + 1) {
        return null;
      }

      if (!pwaGlyphCanvas) {
        if (typeof OffscreenCanvas !== 'undefined') {
          pwaGlyphCanvas = new OffscreenCanvas(256, 64);
        } else if (typeof document !== 'undefined') {
          pwaGlyphCanvas = document.createElement('canvas');
          pwaGlyphCanvas.width = 256;
          pwaGlyphCanvas.height = 64;
        }
        pwaGlyphCtx = pwaGlyphCanvas ? pwaGlyphCanvas.getContext('2d', { willReadFrequently: true }) : null;
      }
      if (!pwaGlyphCtx) {
        return null;
      }

      const ctx = pwaGlyphCtx;
      const cssFont = buildPwaCssFont(fontFamily, fontSize, styleFlags | 0);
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
        if (/\S/.test(text)) hasNonWhitespace = true;
        const m = ctx.measureText(text);
        if (Number.isFinite(m.actualBoundingBoxAscent) && m.actualBoundingBoxAscent > maxAscent) {
          maxAscent = Math.ceil(m.actualBoundingBoxAscent);
        }
        if (Number.isFinite(m.actualBoundingBoxDescent) && m.actualBoundingBoxDescent > maxDescent) {
          maxDescent = Math.ceil(m.actualBoundingBoxDescent);
        }
        const cellRight = (Number(offsets[i]) || 0) + Math.max(m.width || 0, m.actualBoundingBoxRight || 0);
        if (cellRight > maxRight) maxRight = cellRight;
      }

      const width = Math.max(1, Math.ceil(maxRight + pad * 2));
      const height = Math.max(1, Math.ceil(maxAscent + maxDescent + pad * 2));
      if (width * height > 4_000_000) return null;

      if (pwaGlyphCanvas.width < width || pwaGlyphCanvas.height < height) {
        pwaGlyphCanvas.width = Math.max(pwaGlyphCanvas.width, width);
        pwaGlyphCanvas.height = Math.max(pwaGlyphCanvas.height, height);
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
        if (a > 0) anyInk = true;
      }

      if (hasNonWhitespace && !anyInk) return null;
      return packed;
    } catch {
      return null;
    }
  };
}
