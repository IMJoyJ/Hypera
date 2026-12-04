const DB_NAME = "hypera_savestates";
const DB_VERSION = 1;
const STORE_NAME = "slots";
const INDEX_USER_APP = "by_user_app";
const DEFAULT_SLOT_COUNT = 10;

let dbPromise = null;
let hotkeyCleanup = null;

function normalizeSlot(slotIndex, slotCount = DEFAULT_SLOT_COUNT) {
    const count = Number.isInteger(slotCount) && slotCount > 0 ? slotCount : DEFAULT_SLOT_COUNT;
    const raw = Number.isInteger(slotIndex) ? slotIndex : parseInt(String(slotIndex ?? 0), 10) || 0;
    const mod = raw % count;
    return mod < 0 ? mod + count : mod;
}

function activeSlotStorageKey(userId, appId) {
    return `hypera:savestate:activeSlot:${String(userId)}:${String(appId)}`;
}

function decodeUtf8Base64(b64) {
    if (!b64) {
        return "";
    }
    try {
        const binary = atob(b64);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i++) {
            bytes[i] = binary.charCodeAt(i);
        }
        return new TextDecoder("utf-8").decode(bytes);
    } catch (_) {
        return "";
    }
}

function openDatabase() {
    if (dbPromise) {
        return dbPromise;
    }

    if (typeof indexedDB === "undefined") {
        return Promise.reject(new Error("IndexedDB is not available in this browser."));
    }

    dbPromise = new Promise((resolve, reject) => {
        const request = indexedDB.open(DB_NAME, DB_VERSION);

        request.onupgradeneeded = () => {
            const db = request.result;
            let store;
            if (!db.objectStoreNames.contains(STORE_NAME)) {
                store = db.createObjectStore(STORE_NAME, { keyPath: ["userId", "appId", "slot"] });
            } else {
                store = request.transaction.objectStore(STORE_NAME);
            }

            if (!store.indexNames.contains(INDEX_USER_APP)) {
                store.createIndex(INDEX_USER_APP, ["userId", "appId"], { unique: false });
            }
        };

        request.onsuccess = () => {
            const db = request.result;
            db.onversionchange = () => {
                db.close();
                dbPromise = null;
            };
            db.onclose = () => {
                dbPromise = null;
            };
            resolve(db);
        };

        request.onerror = () => {
            dbPromise = null;
            reject(request.error || new Error("Failed to open IndexedDB save-state store."));
        };

        request.onblocked = () => {
            dbPromise = null;
            reject(new Error("IndexedDB save-state store upgrade was blocked by another tab."));
        };
    });

    return dbPromise;
}

function runIdbRequest(request) {
    return new Promise((resolve, reject) => {
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error || new Error("IndexedDB operation failed."));
    });
}

function waitTransaction(tx) {
    return new Promise((resolve, reject) => {
        tx.oncomplete = () => resolve();
        tx.onabort = () => reject(tx.error || new Error("IndexedDB transaction aborted."));
        tx.onerror = () => reject(tx.error || new Error("IndexedDB transaction failed."));
    });
}

function toSlotDto(slotIndex, record) {
    if (!record) {
        return {
            slotIndex,
            exists: false,
            savedAtUtc: null,
            summary: null,
            storedBytes: 0,
            gameKey: null,
            moduleFingerprint: null,
            isCorrupt: false,
            errorMessage: null
        };
    }

    const size = typeof record.storedBytes === "number"
        ? record.storedBytes
        : (record.blob && typeof record.blob.size === "number" ? record.blob.size : 0);

    return {
        slotIndex,
        exists: size > 0,
        savedAtUtc: record.savedAtUtc || null,
        summary: record.summary || null,
        storedBytes: size,
        gameKey: record.gameKey || null,
        moduleFingerprint: record.moduleFingerprint || null,
        isCorrupt: false,
        errorMessage: null
    };
}

async function readErrorBody(resp) {
    try {
        const text = await resp.text();
        if (!text) {
            return null;
        }
        try {
            return JSON.parse(text);
        } catch (_) {
            return { errorMessage: text };
        }
    } catch (_) {
        return null;
    }
}

export function getActiveSlot(userId, appId, slotCount = DEFAULT_SLOT_COUNT) {
    try {
        const raw = window.localStorage.getItem(activeSlotStorageKey(userId, appId));
        if (raw === null) {
            return 0;
        }
        const parsed = parseInt(raw, 10);
        return Number.isInteger(parsed) ? normalizeSlot(parsed, slotCount) : 0;
    } catch (_) {
        return 0;
    }
}

export function setActiveSlot(userId, appId, slotIndex, slotCount = DEFAULT_SLOT_COUNT) {
    const normalized = normalizeSlot(slotIndex, slotCount);
    try {
        window.localStorage.setItem(activeSlotStorageKey(userId, appId), String(normalized));
    } catch (_) {
        // Ignore storage quota or private-mode restrictions
    }
    return normalized;
}

export async function listSlots(userId, appId, slotCount = DEFAULT_SLOT_COUNT) {
    const count = Number.isInteger(slotCount) && slotCount > 0 ? slotCount : DEFAULT_SLOT_COUNT;
    const slots = new Array(count);
    for (let i = 0; i < count; i++) {
        slots[i] = toSlotDto(i, null);
    }

    const db = await openDatabase();
    const tx = db.transaction(STORE_NAME, "readonly");
    const store = tx.objectStore(STORE_NAME);
    const index = store.index(INDEX_USER_APP);
    const records = await runIdbRequest(index.getAll(IDBKeyRange.only([String(userId), String(appId)])));

    if (Array.isArray(records)) {
        for (const rec of records) {
            if (rec && Number.isInteger(rec.slot) && rec.slot >= 0 && rec.slot < count) {
                slots[rec.slot] = toSlotDto(rec.slot, rec);
            }
        }
    }

    return slots;
}

export async function saveFromSession(sessionId, userId, appId, slotIndex, summary) {
    const slot = normalizeSlot(slotIndex);
    try {
        let url = `/api/sessions/${encodeURIComponent(String(sessionId))}/savestate`;
        if (summary && String(summary).trim().length > 0) {
            url += `?summary=${encodeURIComponent(String(summary).trim())}`;
        }

        const resp = await fetch(url, {
            method: "GET",
            credentials: "same-origin",
            cache: "no-store"
        });

        if (!resp.ok) {
            const errBody = await readErrorBody(resp);
            const message = (errBody && errBody.errorMessage)
                ? String(errBody.errorMessage)
                : `HTTP ${resp.status}`;
            return {
                succeeded: false,
                slotIndex: slot,
                slotInfo: null,
                errorMessage: message
            };
        }

        const contentType = (resp.headers.get("Content-Type") || "").toLowerCase();
        if (!contentType.includes("application/octet-stream")) {
            return {
                succeeded: false,
                slotIndex: slot,
                slotInfo: null,
                errorMessage: `Unexpected response content type (${contentType || "unknown"}).`
            };
        }

        const blob = await resp.blob();
        if (!blob || blob.size === 0) {
            return {
                succeeded: false,
                slotIndex: slot,
                slotInfo: null,
                errorMessage: "Server returned an empty save state payload."
            };
        }

        const gameKey = resp.headers.get("X-Hypera-Game-Key") || "";
        const moduleFingerprint = resp.headers.get("X-Hypera-Module-Fingerprint") || "";
        const savedAtUtc = resp.headers.get("X-Hypera-Saved-At-Utc") || new Date().toISOString();
        const summaryText = decodeUtf8Base64(resp.headers.get("X-Hypera-Summary-B64")) || (summary ? String(summary).trim() : "");
        const gameTitle = decodeUtf8Base64(resp.headers.get("X-Hypera-Game-Title-B64"));

        const record = {
            userId: String(userId),
            appId: String(appId),
            slot,
            blob,
            storedBytes: blob.size,
            savedAtUtc,
            summary: summaryText,
            gameKey,
            moduleFingerprint,
            gameTitle
        };

        const db = await openDatabase();
        const tx = db.transaction(STORE_NAME, "readwrite");
        tx.objectStore(STORE_NAME).put(record);
        await waitTransaction(tx);

        return {
            succeeded: true,
            slotIndex: slot,
            slotInfo: toSlotDto(slot, record),
            errorMessage: null
        };
    } catch (err) {
        return {
            succeeded: false,
            slotIndex: slot,
            slotInfo: null,
            errorMessage: err && err.message ? String(err.message) : String(err)
        };
    }
}

export async function loadToSession(sessionId, userId, appId, slotIndex, pushUndo = true) {
    const slot = normalizeSlot(slotIndex);
    try {
        const db = await openDatabase();
        const tx = db.transaction(STORE_NAME, "readonly");
        const key = [String(userId), String(appId), slot];
        const record = await runIdbRequest(tx.objectStore(STORE_NAME).get(key));

        if (!record || !record.blob || record.blob.size === 0) {
            return {
                succeeded: false,
                slotIndex: slot,
                wasEmpty: true,
                isFingerprintMismatch: false,
                failureKind: "None",
                frameSequence: 0,
                errorMessage: `Slot ${slot} is empty.`
            };
        }

        const url = `/api/sessions/${encodeURIComponent(String(sessionId))}/savestate?pushUndo=${pushUndo ? "true" : "false"}`;
        const resp = await fetch(url, {
            method: "POST",
            credentials: "same-origin",
            headers: {
                "Content-Type": "application/octet-stream",
                "Accept": "application/json"
            },
            body: record.blob
        });

        const body = await readErrorBody(resp);
        const failureKind = body && body.failureKind ? String(body.failureKind) : (resp.ok ? "None" : `Http${resp.status}`);
        const isFingerprintMismatch = resp.status === 409 || failureKind === "ModuleFingerprintMismatch";
        const succeeded = !!(resp.ok && body && body.succeeded === true);
        const frameSequence = body && typeof body.frameSequence === "number" ? body.frameSequence : 0;
        const errorMessage = body && body.errorMessage
            ? String(body.errorMessage)
            : (succeeded ? null : `HTTP ${resp.status}`);

        return {
            succeeded,
            slotIndex: slot,
            wasEmpty: false,
            isFingerprintMismatch,
            failureKind,
            frameSequence,
            errorMessage
        };
    } catch (err) {
        return {
            succeeded: false,
            slotIndex: slot,
            wasEmpty: false,
            isFingerprintMismatch: false,
            failureKind: "ClientError",
            frameSequence: 0,
            errorMessage: err && err.message ? String(err.message) : String(err)
        };
    }
}

export async function deleteSlot(userId, appId, slotIndex) {
    const slot = normalizeSlot(slotIndex);
    const db = await openDatabase();
    const key = [String(userId), String(appId), slot];

    const readTx = db.transaction(STORE_NAME, "readonly");
    const existing = await runIdbRequest(readTx.objectStore(STORE_NAME).get(key));
    if (!existing) {
        return false;
    }

    const writeTx = db.transaction(STORE_NAME, "readwrite");
    writeTx.objectStore(STORE_NAME).delete(key);
    await waitTransaction(writeTx);
    return true;
}

export function registerHotkeys(dotNetRef, useDesktopHotkeys) {
    unregisterHotkeys();
    if (!dotNetRef) {
        return;
    }

    const desktop = !!useDesktopHotkeys;
    const onKeyDown = (ev) => {
        if (ev.isComposing || ev.repeat) {
            return;
        }

        let method = null;
        if (desktop) {
            if (!ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey) {
                if (ev.code === "F2" || ev.key === "F2") {
                    method = "OnSaveStateShortcutAsync";
                } else if (ev.code === "F4" || ev.key === "F4") {
                    method = "OnLoadStateShortcutAsync";
                } else if (ev.code === "F6" || ev.key === "F6") {
                    method = "OnPrevSaveSlotShortcutAsync";
                } else if (ev.code === "F7" || ev.key === "F7") {
                    method = "OnNextSaveSlotShortcutAsync";
                }
            }
        } else if (ev.altKey && ev.shiftKey && !ev.ctrlKey && !ev.metaKey) {
            if (ev.code === "KeyS") {
                method = "OnSaveStateShortcutAsync";
            } else if (ev.code === "KeyL") {
                method = "OnLoadStateShortcutAsync";
            } else if (ev.code === "BracketLeft") {
                method = "OnPrevSaveSlotShortcutAsync";
            } else if (ev.code === "BracketRight") {
                method = "OnNextSaveSlotShortcutAsync";
            }
        }

        if (method) {
            ev.preventDefault();
            ev.stopPropagation();
            dotNetRef.invokeMethodAsync(method).catch(() => {});
        }
    };

    window.addEventListener("keydown", onKeyDown, true);
    hotkeyCleanup = () => {
        window.removeEventListener("keydown", onKeyDown, true);
    };
}

export function unregisterHotkeys() {
    if (hotkeyCleanup) {
        hotkeyCleanup();
        hotkeyCleanup = null;
    }
}
