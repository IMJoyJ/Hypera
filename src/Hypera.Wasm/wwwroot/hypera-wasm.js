// @hypera/wasm — Zero-dependency ES Module SDK for running Hypera in a browser Web Worker.

function normalizeBinary(input) {
  if (input instanceof Uint8Array) {
    return input;
  }
  if (input instanceof ArrayBuffer) {
    return new Uint8Array(input);
  }
  if (ArrayBuffer.isView(input)) {
    return new Uint8Array(input.buffer, input.byteOffset, input.byteLength);
  }
  throw new TypeError('Expected Uint8Array, ArrayBuffer, or TypedArray.');
}

function bytesToBase64(bytes) {
  const arr = normalizeBinary(bytes);
  let binary = '';
  const chunk = 0x8000;
  for (let i = 0; i < arr.length; i += chunk) {
    binary += String.fromCharCode(...arr.subarray(i, i + chunk));
  }
  return btoa(binary);
}

function normalizePluginMountOptions(mountOptions) {
  if (!mountOptions || !mountOptions.plugins) {
    return mountOptions;
  }
  const { plugins, ...rest } = mountOptions;
  const externalPlugins = Array.isArray(plugins)
    ? plugins.map((p, idx) => ({
        location: p.location || `plugin-${idx}.hpx`,
        base64Bytes: typeof p.base64Bytes === 'string' ? p.base64Bytes : bytesToBase64(p.bytes),
      }))
    : [];
  return { ...rest, externalPlugins };
}

function normalizeInitialSaveEntries(initialSaveFiles) {
  if (!initialSaveFiles) {
    return [];
  }
  if (initialSaveFiles instanceof Map) {
    return Array.from(initialSaveFiles.entries()).map(([relativePath, data]) => ({
      relativePath,
      data: normalizeBinary(data),
    }));
  }
  if (Array.isArray(initialSaveFiles)) {
    return initialSaveFiles.map((item) => ({
      relativePath: item.relativePath,
      data: normalizeBinary(item.data),
    }));
  }
  return Object.entries(initialSaveFiles).map(([relativePath, data]) => ({
    relativePath,
    data: normalizeBinary(data),
  }));
}

/**
 * Creates a Dedicated Web Worker hosting the Hypera WebAssembly runtime and resolves once booted.
 */
export async function createHyperaRuntime(options = {}) {
  const workerUrl = options.workerUrl || new URL('./hypera-worker.js', import.meta.url);
  const dotnetUrl = options.dotnetUrl || new URL('./_framework/dotnet.js', import.meta.url).href;
  const worker = new Worker(workerUrl, { type: 'module', name: options.workerName || 'hypera-wasm' });
  const runtime = new HyperaRuntime(worker);
  try {
    const info = await runtime._call('init', {
      dotnetUrl,
      diagnosticTracing: Boolean(options.diagnosticTracing),
    });
    runtime._lastInfo = info;
    return runtime;
  } catch (err) {
    runtime.dispose();
    throw err;
  }
}

export class HyperaRuntime {
  constructor(worker) {
    this._worker = worker;
    this._nextId = 1;
    this._pending = new Map();
    this._disposed = false;
    this._lastInfo = null;

    worker.addEventListener('message', (event) => {
      const msg = event.data;
      if (!msg || msg.id === undefined) {
        return;
      }
      const pending = this._pending.get(msg.id);
      if (!pending) {
        return;
      }
      this._pending.delete(msg.id);
      if (msg.ok) {
        pending.resolve(msg.result);
      } else {
        const err = new Error(msg.error?.message || 'Hypera WASM RPC error.');
        err.name = msg.error?.name || 'HyperaWasmError';
        if (msg.error?.stack) {
          err.remoteStack = msg.error.stack;
        }
        pending.reject(err);
      }
    });

    worker.addEventListener('error', (event) => {
      const err = new Error(event.message || 'Hypera WASM Worker crashed.');
      for (const pending of this._pending.values()) {
        pending.reject(err);
      }
      this._pending.clear();
    });
  }

  get disposed() {
    return this._disposed;
  }

  _call(method, params = {}, transfer = []) {
    if (this._disposed) {
      return Promise.reject(new Error('HyperaRuntime has been disposed.'));
    }
    const id = this._nextId++;
    return new Promise((resolve, reject) => {
      this._pending.set(id, { resolve, reject });
      this._worker.postMessage({ id, method, params }, transfer);
    });
  }

  async getInfo() {
    const info = await this._call('getRuntimeInfo');
    this._lastInfo = info;
    return info;
  }

  /**
   * Opens a `.hep` archive from a `File`, `Blob` (paged via FileReaderSync, bounded memory),
   * or `Uint8Array` / `ArrayBuffer`.
   */
  async openHep(source, options = {}) {
    const {
      initialSaveFiles,
      pageSize,
      maxCachedPages,
      transferBuffer = false,
      ...mountOptions
    } = options;

    const saveEntries = normalizeInitialSaveEntries(initialSaveFiles);
    const wantsAutoStart = mountOptions.autoStartSystemFlow !== false;
    const normalizedOpts = normalizePluginMountOptions(mountOptions);
    const effectiveMountOptions =
      saveEntries.length > 0 ? { ...normalizedOpts, autoStartSystemFlow: false } : normalizedOpts;

    let mountResult;
    if (source instanceof Blob) {
      mountResult = await this._call('mountHepFromFile', {
        file: source,
        options: effectiveMountOptions,
        pageSize,
        maxCachedPages,
      });
    } else {
      const bytes = normalizeBinary(source);
      const copyOrView =
        transferBuffer && bytes.byteOffset === 0 && bytes.byteLength === bytes.buffer.byteLength
          ? bytes
          : bytes.slice();
      mountResult = await this._call(
        'mountHepBytes',
        { bytes: copyOrView, options: effectiveMountOptions },
        [copyOrView.buffer]
      );
    }

    return this._hydrateAndWrapSession(mountResult, saveEntries, wantsAutoStart);
  }

  /**
   * Opens a `.hep` archive stored in the browser's Origin Private File System (OPFS)
   * using `FileSystemSyncAccessHandle` + `PagedReadOnlyStream` (bounded 16 MiB cache by default).
   */
  async openHepFromOpfs(opfsPath, options = {}) {
    const { initialSaveFiles, pageSize, maxCachedPages, ...mountOptions } = options;
    const saveEntries = normalizeInitialSaveEntries(initialSaveFiles);
    const wantsAutoStart = mountOptions.autoStartSystemFlow !== false;
    const normalizedOpts = normalizePluginMountOptions(mountOptions);
    const effectiveMountOptions =
      saveEntries.length > 0 ? { ...normalizedOpts, autoStartSystemFlow: false } : normalizedOpts;

    const mountResult = await this._call('mountHepFromOpfs', {
      path: opfsPath,
      options: effectiveMountOptions,
      pageSize,
      maxCachedPages,
    });

    return this._hydrateAndWrapSession(mountResult, saveEntries, wantsAutoStart);
  }

  /**
   * Opens a remote server-hosted `.hep` archive via HTTP `Range` (`206 Partial Content`)
   * backed by `PagedReadOnlyStream` (bounded 16 MiB LRU cache), optional OPFS cache-through,
   * and automatic fallback when range requests are unavailable.
   */
  async openHepFromUrl(url, options = {}) {
    const {
      initialSaveFiles,
      pageSize,
      maxCachedPages,
      credentials = 'same-origin',
      headers = null,
      etag = null,
      expectedByteSize = 0,
      opfsCachePath = null,
      ...mountOptions
    } = options;

    const saveEntries = normalizeInitialSaveEntries(initialSaveFiles);
    const wantsAutoStart = mountOptions.autoStartSystemFlow !== false;
    const normalizedOpts = normalizePluginMountOptions(mountOptions);
    const effectiveMountOptions =
      saveEntries.length > 0 ? { ...normalizedOpts, autoStartSystemFlow: false } : normalizedOpts;

    const mountResult = await this._call('mountHepFromUrl', {
      url,
      credentials,
      headers,
      etag,
      expectedByteSize,
      opfsCachePath,
      options: effectiveMountOptions,
      pageSize,
      maxCachedPages,
    });

    return this._hydrateAndWrapSession(mountResult, saveEntries, wantsAutoStart);
  }

  /**
   * Opens a `.zip` game package from a `Blob`, `File`, `Uint8Array`, or `ArrayBuffer`.
   */
  async openZip(source, options = {}) {
    const { initialSaveFiles, transferBuffer = false, ...mountOptions } = options;
    const saveEntries = normalizeInitialSaveEntries(initialSaveFiles);
    const wantsAutoStart = mountOptions.autoStartSystemFlow !== false;
    const normalizedOpts = normalizePluginMountOptions(mountOptions);
    const effectiveMountOptions =
      saveEntries.length > 0 ? { ...normalizedOpts, autoStartSystemFlow: false } : normalizedOpts;

    let bytes;
    if (source instanceof Blob) {
      bytes = new Uint8Array(await source.arrayBuffer());
      if (!effectiveMountOptions.fileName && typeof source.name === 'string' && source.name) {
        effectiveMountOptions.fileName = source.name;
      }
    } else {
      const raw = normalizeBinary(source);
      bytes =
        transferBuffer && raw.byteOffset === 0 && raw.byteLength === raw.buffer.byteLength
          ? raw
          : raw.slice();
    }

    const mountResult = await this._call(
      'mountZipBytes',
      { bytes, options: effectiveMountOptions },
      [bytes.buffer]
    );
    return this._hydrateAndWrapSession(mountResult, saveEntries, wantsAutoStart);
  }

  async _hydrateAndWrapSession(mountResult, saveEntries, wantsAutoStart) {
    const session = new HyperaSession(this, mountResult);
    try {
      for (const entry of saveEntries) {
        await session.seedSaveFile(entry.relativePath, entry.data);
      }
      if (saveEntries.length > 0 && wantsAutoStart) {
        await session.step();
      }
      return session;
    } catch (err) {
      await session.close().catch(() => {});
      throw err;
    }
  }

  preloadOskDictionary(language) {
    return this._call('preloadOskDictionary', { language });
  }

  queryOskCandidates(language, reading, page = 0, pageSize = 8) {
    return this._call('queryOskCandidates', { language, reading, page, pageSize });
  }

  recordOskSelection(language, reading, candidate) {
    return this._call('recordOskSelection', { language, reading, candidate });
  }

  dispose() {
    if (this._disposed) {
      return;
    }
    this._disposed = true;
    const err = new Error('HyperaRuntime was disposed.');
    for (const pending of this._pending.values()) {
      pending.reject(err);
    }
    this._pending.clear();
    this._worker.terminate();
  }
}

export class HyperaSession {
  constructor(runtime, mountResult) {
    this._runtime = runtime;
    this.sessionId = mountResult.sessionId;
    this.gameKey = mountResult.gameKey;
    this.gameTitle = mountResult.gameTitle;
    this.logicalWidth = mountResult.logicalWidth;
    this.logicalHeight = mountResult.logicalHeight;
    this.transport = mountResult.transport || 'memory';
    this.packageByteLength = mountResult.byteLength || 0;
    this.lastStatus = mountResult;
    this._closed = false;
  }

  get closed() {
    return this._closed;
  }

  async _callSession(method, params = {}, transfer = []) {
    if (this._closed) {
      throw new Error(`HyperaSession ${this.sessionId} has already been closed.`);
    }
    return this._runtime._call(method, { sessionId: this.sessionId, ...params }, transfer);
  }

  async step(maxInstructions = 0) {
    const res = await this._callSession('step', { maxInstructions });
    this.lastStatus = res;
    return res;
  }

  async submitInput(request) {
    const res = await this._callSession('submitInput', { request });
    this.lastStatus = res;
    return res;
  }

  async hitTestAndClick(logicalX, logicalY, mouseButton = 0, submitIfInteractive = true) {
    const res = await this._callSession('hitTestAndClick', {
      logicalX,
      logicalY,
      mouseButton,
      submitIfInteractive,
    });
    if (res?.step) {
      this.lastStatus = res.step;
    }
    return res;
  }

  async undo() {
    const res = await this._callSession('undo');
    this.lastStatus = res;
    return res;
  }

  async scroll(deltaLines, scrollToBottom = false) {
    const res = await this._callSession('scroll', { deltaLines, scrollToBottom });
    this.lastStatus = res;
    return res;
  }

  async setScrollOffset(offset) {
    const res = await this._callSession('setScrollOffset', { offset });
    this.lastStatus = res;
    return res;
  }

  async setMessageSkip(enabled) {
    const res = await this._callSession('setMessageSkip', { enabled: Boolean(enabled) });
    this.lastStatus = res;
    return res;
  }

  captureRenderState(options = {}) {
    return this._callSession('captureRenderState', {
      elapsedAnimationMs: options.elapsedAnimationMs || 0,
      afterAudioEventSequence: options.afterAudioEventSequence || 0,
    });
  }

  readAsset(assetKey, elapsedAnimationMs = 0) {
    return this._callSession('readAsset', { assetKey, elapsedAnimationMs });
  }

  renderFramePng(options = {}) {
    return this._callSession('renderFramePng', {
      physicalWidth: options.physicalWidth || 0,
      physicalHeight: options.physicalHeight || 0,
      elapsedAnimationMs: options.elapsedAnimationMs || 0,
    });
  }

  renderFrameRgba(options = {}) {
    return this._callSession('renderFrameRgba', {
      physicalWidth: options.physicalWidth || 0,
      physicalHeight: options.physicalHeight || 0,
      elapsedAnimationMs: options.elapsedAnimationMs || 0,
    });
  }

  /**
   * Renders the current Skia frame into an RGBA buffer in the Worker and blits it straight
   * onto a 2D HTMLCanvasElement via `putImageData` (zero PNG decode overhead).
   */
  async renderToCanvas(canvas, options = {}) {
    const frame = await this.renderFrameRgba(options);
    if (canvas.width !== frame.width) {
      canvas.width = frame.width;
    }
    if (canvas.height !== frame.height) {
      canvas.height = frame.height;
    }
    const ctx = canvas.getContext('2d');
    if (!ctx) {
      throw new Error('Failed to acquire 2D rendering context from canvas.');
    }
    const clamped = new Uint8ClampedArray(
      frame.pixels.buffer,
      frame.pixels.byteOffset,
      frame.pixels.byteLength
    );
    ctx.putImageData(new ImageData(clamped, frame.width, frame.height), 0, 0);
    return frame;
  }

  exportSaveState(summary = null) {
    return this._callSession('exportSaveState', { summary });
  }

  async importSaveState(hssBytes, pushUndo = true) {
    const bytes = normalizeBinary(hssBytes).slice();
    const res = await this._callSession('importSaveState', { bytes, pushUndo }, [bytes.buffer]);
    if (res?.step) {
      this.lastStatus = res.step;
    }
    return res;
  }

  listSaveFiles() {
    return this._callSession('listSaveFiles');
  }

  seedSaveFile(relativePath, data) {
    const copy = normalizeBinary(data).slice();
    return this._callSession('seedSaveFile', { relativePath, data: copy }, [copy.buffer]);
  }

  writeSaveFile(relativePath, data) {
    const copy = normalizeBinary(data).slice();
    return this._callSession('writeSaveFile', { relativePath, data: copy }, [copy.buffer]);
  }

  readSaveFile(relativePath) {
    return this._callSession('readSaveFile', { relativePath });
  }

  deleteSaveFile(relativePath) {
    return this._callSession('deleteSaveFile', { relativePath });
  }

  drainDirtySaveChanges() {
    return this._callSession('drainDirtySaveChanges');
  }

  getReplayStatus() {
    return this._callSession('getReplayStatus');
  }

  startReplayRecording(keyframeInterval = 10) {
    return this._callSession('startReplayRecording', { keyframeInterval });
  }

  stopReplayRecording(saveTape = true) {
    return this._callSession('stopReplayRecording', { saveTape });
  }

  exportMinimalRepro(maxTrailingInputs = 50) {
    return this._callSession('exportMinimalRepro', { maxTrailingInputs });
  }

  async startReplayPlayback(hrpBytes) {
    const bytes = normalizeBinary(hrpBytes).slice();
    const res = await this._callSession('startReplayPlayback', { bytes }, [bytes.buffer]);
    if (res?.step) {
      this.lastStatus = res.step;
    }
    return res;
  }

  async stepReplay(steps = 1) {
    const res = await this._callSession('stepReplay', { steps });
    if (res?.step) {
      this.lastStatus = res.step;
    }
    return res;
  }

  async seekReplay(targetInputIndex) {
    const res = await this._callSession('seekReplay', { targetInputIndex });
    if (res?.step) {
      this.lastStatus = res.step;
    }
    return res;
  }

  async stopReplayPlayback() {
    const res = await this._callSession('stopReplayPlayback');
    if (res?.step) {
      this.lastStatus = res.step;
    }
    return res;
  }

  getCharacters() {
    return this._callSession('getCharacters');
  }

  listVariables(request = null) {
    return this._callSession('listVariables', { request });
  }

  inspectVariable(request) {
    return this._callSession('inspectVariable', { request });
  }

  setVariable(request) {
    return this._callSession('setVariable', { request });
  }

  scanVariables(request) {
    return this._callSession('scanVariables', { request });
  }

  executeSideConsole(code, options = {}) {
    return this._callSession('executeSideConsole', {
      request: {
        code,
        maxInstructions: options.maxInstructions ?? 200000,
        captureUndoCheckpoint: options.captureUndoCheckpoint ?? true,
      },
    });
  }

  async close() {
    if (this._closed) {
      return false;
    }
    this._closed = true;
    return this._runtime._call('closeSession', { sessionId: this.sessionId });
  }

  async getPluginReport(languageCode = null) {
    return this._runtime._call('getPluginReport', {
      sessionId: this.sessionId,
      languageCode,
    });
  }
}

/**
 * Lightweight 1 BGM + 10 SE channel HTML5 Audio controller that consumes `renderState.audio`
 * snapshots and fetches audio assets on demand via `session.readAsset(...)`.
 */
export class HyperaWebAudioController {
  constructor(session, options = {}) {
    this._session = session;
    this._bgm = null;
    this._bgmAssetKey = null;
    this._seChannels = new Map();
    this._fadeTimers = new Map();
    this._urlCache = new Map();
    this._muted = Boolean(options.muted);
    this._bgmVolume = options.bgmVolume ?? 0.8;
    this._seVolume = options.seVolume ?? 0.9;
    this.lastEventSequence = 0;
  }

  setMuted(muted) {
    this._muted = Boolean(muted);
    if (this._bgm) {
      this._bgm.muted = this._muted;
    }
    for (const audio of this._seChannels.values()) {
      audio.muted = this._muted;
    }
  }

  setVolumes(bgmVolume, seVolume) {
    this._bgmVolume = Math.max(0, Math.min(1, bgmVolume));
    this._seVolume = Math.max(0, Math.min(1, seVolume));
    if (this._bgm) {
      this._bgm.volume = this._bgmVolume;
    }
    for (const audio of this._seChannels.values()) {
      audio.volume = this._seVolume;
    }
  }

  async _getAssetUrl(assetKey) {
    if (this._urlCache.has(assetKey)) {
      return this._urlCache.get(assetKey);
    }
    const { meta, data } = await this._session.readAsset(assetKey);
    if (!meta?.found || !data || data.byteLength === 0) {
      return null;
    }
    const blob = new Blob([data], { type: meta.mimeType || 'application/octet-stream' });
    const url = URL.createObjectURL(blob);
    this._urlCache.set(assetKey, url);
    return url;
  }

  async applySnapshot(audioSnapshot) {
    if (!audioSnapshot) {
      return;
    }
    if (typeof audioSnapshot.latestSequenceId === 'number') {
      this.lastEventSequence = Math.max(this.lastEventSequence, audioSnapshot.latestSequenceId);
    }

    const bgmState = audioSnapshot.bgm;
    const desiredBgm = bgmState?.isPlaying && bgmState.virtualPath ? bgmState.virtualPath : null;
    if (!desiredBgm) {
      this._cancelFade('bgm');
      if (this._bgm) {
        this._bgm.pause();
        this._bgm.currentTime = 0;
        this._bgm = null;
        this._bgmAssetKey = null;
      }
    } else if (desiredBgm !== this._bgmAssetKey) {
      this._cancelFade('bgm');
      if (this._bgm) {
        this._bgm.pause();
        this._bgm = null;
      }
      this._bgmAssetKey = desiredBgm;
      const url = await this._getAssetUrl(desiredBgm);
      if (url && this._bgmAssetKey === desiredBgm) {
        const audio = new Audio(url);
        audio.loop = bgmState.isLooping !== false;
        const gameVol = typeof bgmState.volume === 'number' ? Math.max(0, Math.min(1, bgmState.volume / 100)) : 1;
        audio.volume = this._bgmVolume * gameVol;
        audio.muted = this._muted;
        this._bgm = audio;
        audio.play().catch(() => {});
      }
    } else if (this._bgm && typeof bgmState.volume === 'number') {
      const bgmFadeEvent = (audioSnapshot.recentEvents || []).findLast?.((ev) => String(ev.kind || '') === 'SetBgmVolume');
      const durationMs = typeof bgmFadeEvent?.durationMs === 'number' ? bgmFadeEvent.durationMs : 0;
      const targetVol = this._bgmVolume * Math.max(0, Math.min(1, bgmState.volume / 100));
      this._applyChannelVolume('bgm', this._bgm, targetVol, durationMs);
    }

    const events = audioSnapshot.recentEvents || [];
    for (const ev of events) {
      const kind = String(ev.kind || '');
      if (kind === 'StopAllSoundEffects') {
        for (const [idx, ch] of this._seChannels.entries()) {
          this._cancelFade(`se:${idx}`);
          ch.pause();
        }
        this._seChannels.clear();
      } else if (kind === 'StopSoundEffect') {
        this._cancelFade(`se:${ev.channelIndex}`);
        const ch = this._seChannels.get(ev.channelIndex);
        if (ch) {
          ch.pause();
          this._seChannels.delete(ev.channelIndex);
        }
      } else if (kind === 'SetSoundEffectVolume') {
        const ch = this._seChannels.get(ev.channelIndex);
        if (ch && typeof ev.volume === 'number') {
          const targetVol = this._seVolume * Math.max(0, Math.min(1, ev.volume / 100));
          const durationMs = typeof ev.durationMs === 'number' ? ev.durationMs : 0;
          this._applyChannelVolume(`se:${ev.channelIndex}`, ch, targetVol, durationMs);
        }
      } else if (kind === 'PlaySoundEffect' && ev.virtualPath) {
        const url = await this._getAssetUrl(ev.virtualPath);
        if (url) {
          this._cancelFade(`se:${ev.channelIndex}`);
          const prev = this._seChannels.get(ev.channelIndex);
          if (prev) {
            prev.pause();
          }
          const audio = new Audio(url);
          audio.loop = Boolean(ev.isLooping);
          const gameVol = typeof ev.volume === 'number' ? Math.max(0, Math.min(1, ev.volume / 100)) : 1;
          audio.volume = this._seVolume * gameVol;
          audio.muted = this._muted;
          this._seChannels.set(ev.channelIndex, audio);
          audio.play().catch(() => {});
        }
      }
    }
  }

  _cancelFade(key) {
    const rafId = this._fadeTimers.get(key);
    if (rafId != null) {
      if (typeof cancelAnimationFrame === 'function') {
        cancelAnimationFrame(rafId);
      } else {
        clearTimeout(rafId);
      }
      this._fadeTimers.delete(key);
    }
  }

  _applyChannelVolume(key, audio, targetVol, durationMs) {
    this._cancelFade(key);
    const clampedTarget = Math.max(0, Math.min(1, targetVol));
    if (!durationMs || durationMs <= 0) {
      audio.volume = clampedTarget;
      return;
    }

    const startVol = audio.volume;
    const startMs = typeof performance !== 'undefined' ? performance.now() : Date.now();
    const tick = () => {
      const now = typeof performance !== 'undefined' ? performance.now() : Date.now();
      const t = Math.max(0, Math.min(1, (now - startMs) / durationMs));
      audio.volume = Math.max(0, Math.min(1, startVol + (clampedTarget - startVol) * t));
      if (t < 1) {
        const id = typeof requestAnimationFrame === 'function' ? requestAnimationFrame(tick) : setTimeout(tick, 16);
        this._fadeTimers.set(key, id);
      } else {
        audio.volume = clampedTarget;
        this._fadeTimers.delete(key);
      }
    };
    const id = typeof requestAnimationFrame === 'function' ? requestAnimationFrame(tick) : setTimeout(tick, 16);
    this._fadeTimers.set(key, id);
  }

  dispose() {
    for (const key of Array.from(this._fadeTimers.keys())) {
      this._cancelFade(key);
    }
    if (this._bgm) {
      this._bgm.pause();
      this._bgm = null;
    }
    for (const ch of this._seChannels.values()) {
      ch.pause();
    }
    this._seChannels.clear();
    for (const url of this._urlCache.values()) {
      URL.revokeObjectURL(url);
    }
    this._urlCache.clear();
  }
}

/**
 * Browser IndexedDB persistence helper for syncing `session.drainDirtySaveChanges()`
 * and restoring saved files on next open without server dependencies.
 */
export class HyperaIndexedDbSaveStore {
  constructor(dbName = 'hypera-wasm-saves') {
    this._dbName = dbName;
    this._dbPromise = null;
  }

  _open() {
    if (!this._dbPromise) {
      this._dbPromise = new Promise((resolve, reject) => {
        const req = indexedDB.open(this._dbName, 1);
        req.onupgradeneeded = () => {
          const db = req.result;
          if (!db.objectStoreNames.contains('files')) {
            const store = db.createObjectStore('files', { keyPath: ['gameKey', 'relativePath'] });
            store.createIndex('byGame', 'gameKey', { unique: false });
          }
        };
        req.onsuccess = () => resolve(req.result);
        req.onerror = () => reject(req.error);
      });
    }
    return this._dbPromise;
  }

  async loadGameSaves(gameKey) {
    const db = await this._open();
    return new Promise((resolve, reject) => {
      const tx = db.transaction('files', 'readonly');
      const index = tx.objectStore('files').index('byGame');
      const req = index.getAll(IDBKeyRange.only(gameKey));
      req.onsuccess = () => {
        const map = new Map();
        for (const rec of req.result || []) {
          map.set(rec.relativePath, new Uint8Array(rec.data));
        }
        resolve(map);
      };
      req.onerror = () => reject(req.error);
    });
  }

  async syncDirtyChanges(gameKey, dirtyChanges) {
    if (!dirtyChanges || dirtyChanges.length === 0) {
      return 0;
    }
    const db = await this._open();
    return new Promise((resolve, reject) => {
      const tx = db.transaction('files', 'readwrite');
      const store = tx.objectStore('files');
      for (const change of dirtyChanges) {
        if (change.deleted) {
          store.delete([gameKey, change.relativePath]);
        } else {
          const bytes = normalizeBinary(change.data);
          store.put({
            gameKey,
            relativePath: change.relativePath,
            data: bytes.slice().buffer,
            updatedAtUtc: new Date().toISOString(),
          });
        }
      }
      tx.oncomplete = () => resolve(dirtyChanges.length);
      tx.onerror = () => reject(tx.error);
    });
  }

  async clearGameSaves(gameKey) {
    const db = await this._open();
    return new Promise((resolve, reject) => {
      const tx = db.transaction('files', 'readwrite');
      const store = tx.objectStore('files');
      const index = store.index('byGame');
      const req = index.openKeyCursor(IDBKeyRange.only(gameKey));
      req.onsuccess = () => {
        const cursor = req.result;
        if (cursor) {
          store.delete(cursor.primaryKey);
          cursor.continue();
        }
      };
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error);
    });
  }
}

/**
 * Browser OPFS helper for importing large `.hep` packages into persistent origin-private storage.
 */
export const HyperaOpfsStore = {
  async writeFile(opfsPath, fileOrBlob, onProgress = null) {
    const segments = opfsPath.replace(/\\/g, '/').split('/').filter(Boolean);
    if (segments.length === 0) {
      throw new Error(`Invalid OPFS path: '${opfsPath}'.`);
    }
    let dir = await navigator.storage.getDirectory();
    for (let i = 0; i < segments.length - 1; i++) {
      dir = await dir.getDirectoryHandle(segments[i], { create: true });
    }
    const handle = await dir.getFileHandle(segments[segments.length - 1], { create: true });
    const writable = await handle.createWritable();
    const total = fileOrBlob.size || 0;
    let written = 0;
    try {
      if (typeof fileOrBlob.stream === 'function') {
        const reader = fileOrBlob.stream().getReader();
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          await writable.write(value);
          written += value.byteLength;
          if (onProgress) onProgress(written, total);
        }
      } else {
        const buf = await fileOrBlob.arrayBuffer();
        await writable.write(buf);
        written = buf.byteLength;
        if (onProgress) onProgress(written, total);
      }
      await writable.close();
      return { path: segments.join('/'), byteSize: written };
    } catch (err) {
      await writable.abort().catch(() => {});
      throw err;
    }
  },

  async deleteFile(opfsPath) {
    const segments = opfsPath.replace(/\\/g, '/').split('/').filter(Boolean);
    if (segments.length === 0) return false;
    let dir = await navigator.storage.getDirectory();
    for (let i = 0; i < segments.length - 1; i++) {
      dir = await dir.getDirectoryHandle(segments[i], { create: false });
    }
    await dir.removeEntry(segments[segments.length - 1]);
    return true;
  },
};

/**
 * Cloud integration helper connecting a client-side `HyperaRuntime` Web Worker directly
 * to `Hypera.Server` (`/api/wasm/*`) for HTTP Range `.hep` streaming and cloud save sync.
 */
export class HyperaServerCloudClient {
  constructor(options = {}) {
    this._baseUrl = (options.baseUrl || '').replace(/\/+$/, '');
    this._credentials = options.credentials || 'same-origin';
  }

  _url(path) {
    return `${this._baseUrl}${path}`;
  }

  async fetchCapabilities() {
    const resp = await fetch(this._url('/api/wasm/capabilities'), { credentials: this._credentials });
    if (!resp.ok) {
      throw new Error(`Failed to fetch server WASM capabilities (${resp.status}).`);
    }
    return resp.json();
  }

  async fetchLaunchManifest(appId, options = {}) {
    const qs = new URLSearchParams();
    if (options.versionId) qs.set('versionId', options.versionId);
    if (options.languageCode) qs.set('languageCode', options.languageCode);
    const suffix = qs.toString() ? `?${qs.toString()}` : '';
    const resp = await fetch(this._url(`/api/wasm/launch/${encodeURIComponent(appId)}${suffix}`), {
      credentials: this._credentials,
    });
    if (!resp.ok) {
      let detail = '';
      try {
        const body = await resp.json();
        detail = body?.errorMessage || body?.title || '';
      } catch {
        // Ignore parse failures
      }
      throw new Error(detail || `Failed to resolve launch target (${resp.status}).`);
    }
    return resp.json();
  }

  async listCloudSaves(appId) {
    const resp = await fetch(this._url(`/api/wasm/saves/${encodeURIComponent(appId)}`), {
      credentials: this._credentials,
    });
    if (!resp.ok) {
      throw new Error(`Failed to list cloud saves (${resp.status}).`);
    }
    return resp.json();
  }

  async downloadCloudSaves(appId) {
    const entries = await this.listCloudSaves(appId);
    const map = new Map();
    for (const entry of entries || []) {
      const resp = await fetch(
        this._url(`/api/wasm/saves/${encodeURIComponent(appId)}/file?path=${encodeURIComponent(entry.relativePath)}`),
        { credentials: this._credentials }
      );
      if (resp.ok) {
        map.set(entry.relativePath, new Uint8Array(await resp.arrayBuffer()));
      }
    }
    return map;
  }

  async syncDirtySaves(appId, dirtyChanges) {
    if (!dirtyChanges || dirtyChanges.length === 0) {
      return 0;
    }
    let synced = 0;
    for (const change of dirtyChanges) {
      const url = this._url(
        `/api/wasm/saves/${encodeURIComponent(appId)}/file?path=${encodeURIComponent(change.relativePath)}`
      );
      if (change.deleted) {
        const resp = await fetch(url, { method: 'DELETE', credentials: this._credentials });
        if (!resp.ok && resp.status !== 404) {
          throw new Error(`Cloud save delete failed (${resp.status}) for '${change.relativePath}'.`);
        }
      } else {
        const bytes = normalizeBinary(change.data);
        const resp = await fetch(url, {
          method: 'PUT',
          credentials: this._credentials,
          headers: { 'Content-Type': 'application/octet-stream' },
          body: bytes,
        });
        if (!resp.ok) {
          throw new Error(`Cloud save upload failed (${resp.status}) for '${change.relativePath}'.`);
        }
      }
      synced++;
    }
    return synced;
  }

  /**
   * Resolves a server-hosted game, fetches the authenticated user's cloud saves,
   * mounts the server's `.hep` via HTTP Range streaming in the browser Worker,
   * and returns `{ session, launch, syncSaves() }`.
   */
  async openServerGame(runtime, appId, options = {}) {
    const launch = await this.fetchLaunchManifest(appId, {
      versionId: options.versionId,
      languageCode: options.languageCode,
    });
    const cloudSaves = await this.downloadCloudSaves(appId);
    const hepUrl = launch.hepUrl.startsWith('http://') || launch.hepUrl.startsWith('https://')
      ? launch.hepUrl
      : this._url(launch.hepUrl);

    const session = await runtime.openHepFromUrl(hepUrl, {
      fileName: `${launch.appTitle || 'game'}.hep`,
      credentials: this._credentials,
      etag: launch.etag || null,
      expectedByteSize: launch.hepByteSize || 0,
      opfsCachePath: options.cacheInOpfs ? `hypera-server-cache/${launch.submissionId}.hep` : null,
      stepInstructionBudget: launch.stepInstructionBudget || undefined,
      maxUndoSteps: launch.maxUndoSteps ?? undefined,
      autoRollbackOnError: launch.autoRollbackOnError ?? true,
      maxStorageQuotaBytes: launch.maxSaveQuotaBytes || undefined,
      initialSaveFiles: cloudSaves,
      ...options.mountOptions,
    });

    const syncSaves = async () => {
      const dirty = await session.drainDirtySaveChanges();
      if (dirty.length > 0) {
        await this.syncDirtySaves(appId, dirty);
      }
      return dirty.length;
    };

    return { session, launch, syncSaves };
  }
}
