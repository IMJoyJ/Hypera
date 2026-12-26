(function () {
    "use strict";

    if (window.hyperaFocus) {
        return;
    }

    const TABBABLE_SELECTOR = [
        "a[href]",
        "area[href]",
        "button:not([disabled])",
        'input:not([disabled]):not([type="hidden"])',
        "select:not([disabled])",
        "textarea:not([disabled])",
        "iframe",
        "audio[controls]",
        "video[controls]",
        '[contenteditable="true"]',
        '[tabindex]:not([tabindex="-1"])'
    ].join(", ");

    const activeTraps = new Map();
    const trapStack = [];
    let globalListenersAttached = false;

    function isElementVisible(el) {
        if (!el || !el.isConnected) {
            return false;
        }
        if (el.hidden || el.getAttribute("aria-hidden") === "true" || el.closest("[inert], [aria-hidden='true']")) {
            return false;
        }
        const style = window.getComputedStyle(el);
        if (!style || style.display === "none" || style.visibility === "hidden") {
            return false;
        }
        if (el.offsetWidth === 0 && el.offsetHeight === 0 && el.getClientRects().length === 0) {
            return false;
        }
        return true;
    }

    function getTabbableElements(container) {
        if (!container || !container.isConnected) {
            return [];
        }
        const candidates = container.querySelectorAll(TABBABLE_SELECTOR);
        const result = [];
        for (let i = 0; i < candidates.length; i++) {
            const el = candidates[i];
            if (el.tabIndex < 0) {
                continue;
            }
            if (isElementVisible(el)) {
                result.push(el);
            }
        }
        return result;
    }

    function safeFocus(el) {
        if (!el || !el.isConnected || typeof el.focus !== "function") {
            return false;
        }
        try {
            el.focus({ preventScroll: true });
        } catch (_) {
            try {
                el.focus();
            } catch (_2) {
                return false;
            }
        }
        return document.activeElement === el;
    }

    function isMudOverlayAboveTrap() {
        return !!document.querySelector(".mud-dialog-container .mud-dialog, .mud-popover-open");
    }

    function getTopTrap() {
        for (let i = trapStack.length - 1; i >= 0; i--) {
            const trap = activeTraps.get(trapStack[i]);
            if (trap && trap.container && trap.container.isConnected) {
                return trap;
            }
        }
        return null;
    }

    function onGlobalKeyDown(ev) {
        // Prevent Space from scrolling the page when activating custom role="button" stage controls
        // without blocking Tab, Escape, or screen reader virtual cursors.
        if ((ev.key === " " || ev.key === "Spacebar") &&
            !ev.ctrlKey && !ev.altKey && !ev.metaKey &&
            ev.target && typeof ev.target.matches === "function" &&
            ev.target.matches('[role="button"].hypera-op-button, [role="button"].hypera-op-shape-interactive')) {
            ev.preventDefault();
            return;
        }

        const trap = getTopTrap();
        if (!trap) {
            return;
        }

        if (isMudOverlayAboveTrap()) {
            return;
        }

        if (ev.key === "Escape" && !ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey) {
            if (trap.dotNetRef && trap.escapeMethod) {
                ev.preventDefault();
                ev.stopPropagation();
                trap.dotNetRef.invokeMethodAsync(trap.escapeMethod).catch(() => {});
            }
            return;
        }

        if (ev.key === "Tab") {
            const tabbables = getTabbableElements(trap.container);
            if (tabbables.length === 0) {
                ev.preventDefault();
                if (!trap.container.hasAttribute("tabindex")) {
                    trap.container.setAttribute("tabindex", "-1");
                }
                safeFocus(trap.container);
                return;
            }

            const first = tabbables[0];
            const last = tabbables[tabbables.length - 1];
            const active = document.activeElement;
            const inside = active && trap.container.contains(active);

            if (ev.shiftKey) {
                if (!inside || active === first || active === trap.container) {
                    ev.preventDefault();
                    safeFocus(last);
                }
            } else {
                if (!inside || active === last) {
                    ev.preventDefault();
                    safeFocus(first);
                }
            }
        }
    }

    function onGlobalFocusIn(ev) {
        const trap = getTopTrap();
        if (!trap || isMudOverlayAboveTrap()) {
            return;
        }
        const target = ev.target;
        if (!target || trap.container.contains(target)) {
            return;
        }
        const tabbables = getTabbableElements(trap.container);
        if (tabbables.length > 0) {
            safeFocus(tabbables[0]);
        } else {
            if (!trap.container.hasAttribute("tabindex")) {
                trap.container.setAttribute("tabindex", "-1");
            }
            safeFocus(trap.container);
        }
    }

    function ensureGlobalListeners() {
        if (globalListenersAttached) {
            return;
        }
        globalListenersAttached = true;
        document.addEventListener("keydown", onGlobalKeyDown, false);
        document.addEventListener("focusin", onGlobalFocusIn, false);
    }

    function removeFromStack(trapId) {
        const idx = trapStack.indexOf(trapId);
        if (idx >= 0) {
            trapStack.splice(idx, 1);
        }
    }

    ensureGlobalListeners();

    window.hyperaFocus = {
        activateTrap(trapId, containerEl, dotNetRef, escapeMethod) {
            if (!trapId || !containerEl) {
                return false;
            }
            ensureGlobalListeners();

            const existing = activeTraps.get(trapId);
            const currentActive = document.activeElement;
            let triggerEl = existing ? existing.triggerEl : null;

            if (!triggerEl && currentActive && currentActive !== document.body && !containerEl.contains(currentActive)) {
                triggerEl = currentActive;
            }

            activeTraps.set(trapId, {
                id: trapId,
                container: containerEl,
                dotNetRef: dotNetRef || null,
                escapeMethod: escapeMethod || null,
                triggerEl
            });

            removeFromStack(trapId);
            trapStack.push(trapId);

            // Move initial focus inside the dialog/drawer if not already inside
            if (!containerEl.contains(document.activeElement)) {
                const tabbables = getTabbableElements(containerEl);
                if (tabbables.length > 0) {
                    safeFocus(tabbables[0]);
                } else {
                    if (!containerEl.hasAttribute("tabindex")) {
                        containerEl.setAttribute("tabindex", "-1");
                    }
                    safeFocus(containerEl);
                }
            }
            return true;
        },

        deactivateTrap(trapId, restoreFocus = true) {
            if (!trapId) {
                return false;
            }
            const trap = activeTraps.get(trapId);
            if (!trap) {
                return false;
            }
            activeTraps.delete(trapId);
            removeFromStack(trapId);

            if (restoreFocus && trap.triggerEl && trap.triggerEl.isConnected) {
                safeFocus(trap.triggerEl);
            }
            return true;
        },

        focusElement(el) {
            return safeFocus(el);
        },

        focusSelector(containerEl, selector) {
            if (!selector) {
                return false;
            }
            const root = containerEl && typeof containerEl.querySelector === "function" ? containerEl : document;
            const target = root.querySelector(selector);
            return safeFocus(target);
        },

        isFocusTrapActive(trapId) {
            return trapId ? activeTraps.has(trapId) : activeTraps.size > 0;
        }
    };
})();
