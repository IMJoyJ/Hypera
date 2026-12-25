export interface HyperaRuntimeOptions {
  workerUrl?: string | URL;
  dotnetUrl?: string;
  workerName?: string;
  diagnosticTracing?: boolean;
}

export interface WasmRuntimeInfo {
  engineVersion: string;
  protocolVersion: string;
  isSingleThreadedDecode: boolean;
  activeSessionCount: number;
}

export interface WasmMountedPluginArchive {
  location: string;
  bytes?: Uint8Array | ArrayBuffer;
  base64Bytes?: string;
}

export interface WasmPluginTrustSummary {
  state: string;
  authorId?: string;
  authorName?: string;
  foreignIds: string[];
  reason?: string;
  mustNotRun: boolean;
}

export interface WasmPluginEntry {
  id: string;
  name: string;
  version: string;
  author?: string;
  enabled: boolean;
  isShipped: boolean;
  bindingState: string;
  trust: WasmPluginTrustSummary;
  leftOutReason?: string;
  location: string;
  instructionCount: number;
  wrapCount: number;
  canRemove: boolean;
}

export interface WasmPluginBrokenEntry {
  location: string;
  id?: string;
  problems: string[];
}

export interface WasmPluginReport {
  allowPlugins: boolean;
  allowShipped: boolean;
  activeCount: number;
  brokenCount: number;
  leftOutCount: number;
  plugins: WasmPluginEntry[];
  broken: WasmPluginBrokenEntry[];
  notes: string[];
  conflicts: string[];
  crossStateAccesses: string[];
  bindingReportText: string;
  settingsJson: string;
  warning?: string;
}

export interface WasmMountOptions {
  fileName?: string;
  allowLargePackage?: boolean;
  maxSpriteCacheBytes?: number;
  maxStorageQuotaBytes?: number;
  stepInstructionBudget?: number;
  maxUndoSteps?: number;
  autoRollbackOnError?: boolean;
  randomSeed?: number;
  isDebugMode?: boolean;
  autoStartSystemFlow?: boolean;
  allowPlugins?: boolean;
  allowShippedPlugins?: boolean;
  autoEnableNewPlugins?: boolean;
  strictPluginConflicts?: boolean;
  declarePluginInstructions?: boolean;
  requireVerifiedPlugins?: boolean;
  pluginSettingsJson?: string;
  plugins?: WasmMountedPluginArchive[];
  externalPlugins?: Array<{ location: string; base64Bytes: string }>;
  trustBundleBase64?: string;
  trustRootKeysBase64?: string[];
  authorKeysBase64?: string[];
  pageSize?: number;
  maxCachedPages?: number;
  transferBuffer?: boolean;
  initialSaveFiles?:
    | Map<string, Uint8Array | ArrayBuffer>
    | Record<string, Uint8Array | ArrayBuffer>
    | Array<{ relativePath: string; data: Uint8Array | ArrayBuffer }>;
}

export interface WasmPendingInput {
  generationId: number;
  kind: string;
  isButtonOnly: boolean;
  canSkipWithMessageSkip: boolean;
  timeoutMilliseconds?: number;
  timeoutMessage?: string;
  allowMouseHitTest: boolean;
  displayTime: boolean;
  noFocus: boolean;
  mouseExtended: boolean;
  skipWithDefault: boolean;
}

export interface WasmMountResult {
  sessionId: number;
  gameKey: string;
  gameTitle: string;
  engineStatus: string;
  frameSequence: number;
  logicalWidth: number;
  logicalHeight: number;
  canUndo: boolean;
  undoCount: number;
  maxUndoSteps: number;
  faultMessage?: string;
  activePluginCount?: number;
}

export interface WasmStepResult {
  engineStatus: string;
  frameSequence: number;
  canUndo: boolean;
  undoCount: number;
  maxUndoSteps: number;
  faultMessage?: string;
  autoRolledBackOnFault: boolean;
  pendingInput?: WasmPendingInput;
}

export interface WasmSubmitInputRequest {
  generationId?: number;
  isTimeout?: boolean;
  intValue?: number;
  stringValue?: string;
  mouseButton?: number;
  logicalX?: number;
  logicalY?: number;
}

export interface WasmHitTestResult {
  inputSubmitted: boolean;
  hasButton: boolean;
  hasCbgButton: boolean;
  hasCbgButtonMapHit: boolean;
  hasSrcMapHit: boolean;
  buttonValue?: string;
  buttonIntValue?: number;
  cbgButtonValue?: number;
  cbgButtonMapColor: number;
  srcMapColor: number;
  tooltipText?: string;
  step: WasmStepResult;
}

export interface WasmTextPart {
  kind: string;
  x: number;
  yOffset: number;
  width: number;
  height: number;
  depth: number;
  text?: string;
  colorRgba: number;
  focusColorRgba: number;
  fontFamily?: string;
  fontSize: number;
  fontStyleFlags: number;
  imageSrc?: string;
  hoverImageSrc?: string;
  isButton: boolean;
  buttonIsInteger: boolean;
  buttonIntValue: number;
  buttonStrValue?: string;
  tooltip?: string;
  isActiveButton: boolean;
  outlineColorRgba?: number;
  outlineWidth?: number;
  backgroundRgba?: number;
}

export interface WasmBackgroundImage {
  spriteName: string;
  depth: number;
  opacity: number;
  offsetX: number;
  offsetY: number;
  scalePercent: number;
  rotationDegrees: number;
  transformOpacity: number;
}

export interface WasmColorTransition {
  fromRgba: number;
  toRgba: number;
  startMs: number;
  durationMs: number;
  currentRgba: number;
  isActive: boolean;
}

export interface WasmConsoleLine {
  topY: number;
  lineHeight: number;
  plainText: string;
  parts: WasmTextPart[];
}

export interface FocusableTargetDto {
  key: string;
  displayValue: string;
  left: number;
  top: number;
  width: number;
  height: number;
  centerX: number;
  centerY: number;
  activationX: number;
  activationY: number;
  isCbg: boolean;
  cbgValue?: number;
  tooltipText?: string;
  isVisible: boolean;
  preferredScrollOffsetLines: number;
  drawLeft: number;
  drawTop: number;
  drawWidth: number;
  drawHeight: number;
}

export interface AudioChannelSnapshot {
  isPlaying: boolean;
  virtualPath?: string;
  volume: number;
  isLooping: boolean;
}

export interface WebAudioEvent {
  sequenceId: number;
  kind:
    | 'PlayBgm'
    | 'StopBgm'
    | 'SetBgmVolume'
    | 'PlaySoundEffect'
    | 'StopSoundEffect'
    | 'StopAllSoundEffects'
    | 'SetSoundEffectVolume';
  channelIndex: number;
  virtualPath?: string;
  volume: number;
  isLooping: boolean;
  format: string;
  durationMs?: number;
}

export interface WebAudioStateSnapshot {
  bgm: AudioChannelSnapshot;
  soundEffects: AudioChannelSnapshot[];
  recentEvents: WebAudioEvent[];
  latestSequenceId: number;
}

export interface WasmRenderState {
  sessionId: number;
  gameKey: string;
  gameTitle: string;
  engineStatus: string;
  frameSequence: number;
  viewport: {
    logicalWidth: number;
    logicalHeight: number;
    fontSize: number;
    lineHeight: number;
  };
  backgroundColorRgba: number;
  defaultForeColorRgba: number;
  defaultFontFamily?: string;
  scrollOffsetLines: number;
  maxScrollOffsetLines: number;
  canUndo: boolean;
  undoCount: number;
  maxUndoSteps: number;
  isButtonOnlyInput: boolean;
  faultMessage?: string;
  autoRolledBackOnFault: boolean;
  pendingInput?: WasmPendingInput;
  visibleLines: WasmConsoleLine[];
  focusableTargets: FocusableTargetDto[];
  customFonts: Array<{
    familyName: string;
    aliasName: string;
    virtualPath: string;
    assetKey: string;
    isCrispTileFont: boolean;
  }>;
  audio: WebAudioStateSnapshot;
  dynamicAssetVersions?: Record<string, number>;
  elapsedAnimationMs?: number;
  backgroundImages?: WasmBackgroundImage[];
  overlay?: WasmColorTransition;
  hasActiveTransition?: boolean;
}

export interface WasmAssetMeta {
  found: boolean;
  assetKey: string;
  mimeType?: string;
  fileName?: string;
  width: number;
  height: number;
  isAnimated: boolean;
  isDynamic: boolean;
  contentVersion: number;
  byteLength: number;
}

export interface WasmSaveFileInfo {
  relativePath: string;
  byteSize: number;
}

export interface WasmDirtySaveChange {
  relativePath: string;
  deleted: boolean;
  data: Uint8Array | null;
}

export interface WasmSaveStateExportMeta {
  gameKey: string;
  gameTitle: string;
  summary: string;
  functionName: string;
  lineNumber: number;
  dayValue: number;
  savedAtUtc: string;
  byteLength: number;
}

export interface WasmSaveStateImportResult {
  succeeded: boolean;
  errorMessage?: string;
  failureReason: string;
  step?: WasmStepResult;
}

export interface ReplayLiveSnapshot {
  mode: 'Idle' | 'Recording' | 'Playing';
  currentInputIndex: number;
  totalInputCount: number;
  eventCount: number;
  keyframeCount: number;
  startsFromSnapshot: boolean;
  useNewRandom: boolean;
  gameTitle: string;
}

export interface WasmReplayExportMeta {
  gameKey: string;
  gameTitle: string;
  inputEventCount: number;
  eventCount: number;
  keyframeCount: number;
  startsFromSnapshot: boolean;
  isMinimalRepro: boolean;
  byteLength: number;
}

export interface WasmReplayActionResult {
  succeeded: boolean;
  isCompleted: boolean;
  faultReproduced: boolean;
  errorMessage?: string;
  status: ReplayLiveSnapshot;
  step?: WasmStepResult;
}

export interface WasmOskCandidatePage {
  reading: string;
  language: string;
  page: number;
  pageSize: number;
  totalCount: number;
  pageCount: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
  candidates: string[];
}

export interface WasmRenderFrameOptions {
  physicalWidth?: number;
  physicalHeight?: number;
  elapsedAnimationMs?: number;
}

export function createHyperaRuntime(options?: HyperaRuntimeOptions): Promise<HyperaRuntime>;

export interface WasmUrlMountOptions extends WasmMountOptions {
  credentials?: RequestCredentials;
  headers?: Record<string, string>;
  etag?: string | null;
  expectedByteSize?: number;
  opfsCachePath?: string | null;
}

export interface ServerWasmCapabilities {
  clientWasmAvailable: boolean;
  executionMode: 'Server' | 'Hybrid' | 'ClientWasm';
  runtimeBaseUrl: string;
  maxSaveQuotaBytes: number;
}

export interface ServerWasmLaunchManifest {
  appId: string;
  appTitle: string;
  versionId: string;
  versionLabel: string;
  languageCode: string;
  submissionId: string;
  hepUrl: string;
  hepByteSize: number;
  etag: string;
  stepInstructionBudget: number;
  maxUndoSteps: number;
  autoRollbackOnError: boolean;
  maxSaveQuotaBytes: number;
  isAdmin: boolean;
}

export class HyperaRuntime {
  readonly disposed: boolean;
  getInfo(): Promise<WasmRuntimeInfo>;
  openHep(source: Blob | Uint8Array | ArrayBuffer, options?: WasmMountOptions): Promise<HyperaSession>;
  openHepFromOpfs(opfsPath: string, options?: WasmMountOptions): Promise<HyperaSession>;
  openHepFromUrl(url: string, options?: WasmUrlMountOptions): Promise<HyperaSession>;
  openZip(source: Blob | Uint8Array | ArrayBuffer, options?: WasmMountOptions): Promise<HyperaSession>;
  preloadOskDictionary(language: string): Promise<boolean>;
  queryOskCandidates(language: string, reading: string, page?: number, pageSize?: number): Promise<WasmOskCandidatePage>;
  recordOskSelection(language: string, reading: string, candidate: string): Promise<boolean>;
  dispose(): void;
}

export class HyperaSession {
  readonly sessionId: number;
  readonly gameKey: string;
  readonly gameTitle: string;
  readonly logicalWidth: number;
  readonly logicalHeight: number;
  readonly transport: string;
  readonly packageByteLength: number;
  readonly closed: boolean;
  lastStatus: WasmMountResult | WasmStepResult;

  step(maxInstructions?: number): Promise<WasmStepResult>;
  submitInput(request: WasmSubmitInputRequest): Promise<WasmStepResult>;
  hitTestAndClick(logicalX: number, logicalY: number, mouseButton?: number, submitIfInteractive?: boolean): Promise<WasmHitTestResult>;
  undo(): Promise<WasmStepResult>;
  scroll(deltaLines: number, scrollToBottom?: boolean): Promise<WasmStepResult>;
  setScrollOffset(offset: number): Promise<WasmStepResult>;
  setMessageSkip(enabled: boolean): Promise<WasmStepResult>;
  captureRenderState(options?: { elapsedAnimationMs?: number; afterAudioEventSequence?: number }): Promise<WasmRenderState>;
  readAsset(assetKey: string, elapsedAnimationMs?: number): Promise<{ meta: WasmAssetMeta; data: Uint8Array }>;
  renderFramePng(options?: WasmRenderFrameOptions): Promise<Uint8Array>;
  renderFrameRgba(options?: WasmRenderFrameOptions): Promise<{ width: number; height: number; pixels: Uint8Array }>;
  renderToCanvas(canvas: HTMLCanvasElement, options?: WasmRenderFrameOptions): Promise<{ width: number; height: number; pixels: Uint8Array }>;
  exportSaveState(summary?: string | null): Promise<{ meta: WasmSaveStateExportMeta; bytes: Uint8Array }>;
  importSaveState(hssBytes: Uint8Array | ArrayBuffer, pushUndo?: boolean): Promise<WasmSaveStateImportResult>;
  listSaveFiles(): Promise<WasmSaveFileInfo[]>;
  seedSaveFile(relativePath: string, data: Uint8Array | ArrayBuffer): Promise<boolean>;
  writeSaveFile(relativePath: string, data: Uint8Array | ArrayBuffer): Promise<boolean>;
  readSaveFile(relativePath: string): Promise<Uint8Array | null>;
  deleteSaveFile(relativePath: string): Promise<boolean>;
  drainDirtySaveChanges(): Promise<WasmDirtySaveChange[]>;
  getReplayStatus(): Promise<ReplayLiveSnapshot>;
  startReplayRecording(keyframeInterval?: number): Promise<ReplayLiveSnapshot>;
  stopReplayRecording(saveTape?: boolean): Promise<{ meta: WasmReplayExportMeta | null; bytes: Uint8Array }>;
  exportMinimalRepro(maxTrailingInputs?: number): Promise<{ meta: WasmReplayExportMeta; bytes: Uint8Array }>;
  startReplayPlayback(hrpBytes: Uint8Array | ArrayBuffer): Promise<WasmReplayActionResult>;
  stepReplay(steps?: number): Promise<WasmReplayActionResult>;
  seekReplay(targetInputIndex: number): Promise<WasmReplayActionResult>;
  stopReplayPlayback(): Promise<WasmReplayActionResult>;
  getCharacters(): Promise<unknown[]>;
  listVariables(request?: Record<string, unknown> | null): Promise<unknown[]>;
  inspectVariable(request: Record<string, unknown>): Promise<unknown | null>;
  setVariable(request: Record<string, unknown>): Promise<unknown>;
  scanVariables(request: Record<string, unknown>): Promise<unknown>;
  executeSideConsole(code: string, options?: { maxInstructions?: number; captureUndoCheckpoint?: boolean }): Promise<unknown>;
  getPluginReport(languageCode?: string | null): Promise<WasmPluginReport>;
  close(): Promise<boolean>;
}

export class HyperaWebAudioController {
  lastEventSequence: number;
  constructor(session: HyperaSession, options?: { muted?: boolean; bgmVolume?: number; seVolume?: number });
  setMuted(muted: boolean): void;
  setVolumes(bgmVolume: number, seVolume: number): void;
  applySnapshot(audioSnapshot: WebAudioStateSnapshot): Promise<void>;
  dispose(): void;
}

export class HyperaIndexedDbSaveStore {
  constructor(dbName?: string);
  loadGameSaves(gameKey: string): Promise<Map<string, Uint8Array>>;
  syncDirtyChanges(gameKey: string, dirtyChanges: WasmDirtySaveChange[]): Promise<number>;
  clearGameSaves(gameKey: string): Promise<void>;
}

export const HyperaOpfsStore: {
  writeFile(opfsPath: string, fileOrBlob: Blob, onProgress?: ((written: number, total: number) => void) | null): Promise<{ path: string; byteSize: number }>;
  deleteFile(opfsPath: string): Promise<boolean>;
};

export class HyperaServerCloudClient {
  constructor(options?: { baseUrl?: string; credentials?: RequestCredentials });
  fetchCapabilities(): Promise<ServerWasmCapabilities>;
  fetchLaunchManifest(appId: string, options?: { versionId?: string; languageCode?: string }): Promise<ServerWasmLaunchManifest>;
  listCloudSaves(appId: string): Promise<Array<{ relativePath: string; byteSize: number; lastModifiedUtc: string }>>;
  downloadCloudSaves(appId: string): Promise<Map<string, Uint8Array>>;
  syncDirtySaves(appId: string, dirtyChanges: WasmDirtySaveChange[]): Promise<number>;
  openServerGame(
    runtime: HyperaRuntime,
    appId: string,
    options?: {
      versionId?: string;
      languageCode?: string;
      cacheInOpfs?: boolean;
      mountOptions?: WasmMountOptions;
    }
  ): Promise<{
    session: HyperaSession;
    launch: ServerWasmLaunchManifest;
    syncSaves: () => Promise<number>;
  }>;
}
