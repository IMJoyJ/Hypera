(function (root) {
    "use strict";

    // =========================================================================
    // 1. Spatial Focus Math — bit-exact port of Hypera.Rendering.ConsoleButtonNavigator
    //    and Hypera.Input.State.SceneFocusState.TryRestoreButtonFocus
    // =========================================================================
    const ROW_BAND_QUANTUM = 4;
    const MIN_FORWARD_DELTA = 0.5;
    const SAME_ROW_OVERLAP_THRESHOLD = 0.5;

    function roundToEven(x) {
        const floor = Math.floor(x);
        const frac = x - floor;
        if (frac === 0.5) {
            return (floor % 2 === 0) ? floor : floor + 1;
        }
        return Math.round(x);
    }

    function targetLeft(t) {
        return typeof t.left === "number" ? t.left : (t.x || 0);
    }

    function targetTop(t) {
        return typeof t.top === "number" ? t.top : (t.y || 0);
    }

    function targetWidth(t) {
        return t.width || 0;
    }

    function targetHeight(t) {
        return t.height || 0;
    }

    function targetRight(t) {
        return targetLeft(t) + targetWidth(t);
    }

    function targetBottom(t) {
        return targetTop(t) + targetHeight(t);
    }

    function targetCenterX(t) {
        return targetLeft(t) + (targetWidth(t) * 0.5);
    }

    function targetCenterY(t) {
        return targetTop(t) + (targetHeight(t) * 0.5);
    }

    function isTargetVisible(t) {
        return !!t && t.isVisible !== false;
    }

    function targetDrawLeft(t) {
        return typeof t.drawLeft === "number" ? t.drawLeft : targetLeft(t);
    }

    function targetDrawTop(t) {
        return typeof t.drawTop === "number" ? t.drawTop : targetTop(t);
    }

    function targetDrawWidth(t) {
        return typeof t.drawWidth === "number" ? t.drawWidth : targetWidth(t);
    }

    function targetDrawHeight(t) {
        return typeof t.drawHeight === "number" ? t.drawHeight : targetHeight(t);
    }

    function targetDrawCenterX(t) {
        return targetDrawLeft(t) + (targetDrawWidth(t) * 0.5);
    }

    function targetDrawCenterY(t) {
        return targetDrawTop(t) + (targetDrawHeight(t) * 0.5);
    }

    function getRevealScrollOffset(t) {
        if (!t || typeof t.preferredScrollOffsetLines !== "number" || !Number.isFinite(t.preferredScrollOffsetLines)) {
            return null;
        }
        return Math.max(0, Math.trunc(t.preferredScrollOffsetLines));
    }

    function targetMatches(a, b) {
        if (!a || !b) {
            return false;
        }
        if (a === b) {
            return true;
        }
        if (a.key && b.key) {
            return a.key === b.key;
        }
        const aCbg = !!a.isCbg;
        const bCbg = !!b.isCbg;
        if (aCbg !== bCbg) {
            return false;
        }
        if (aCbg) {
            return a.cbgValue != null && b.cbgValue != null && a.cbgValue === b.cbgValue;
        }
        return a.displayValue === b.displayValue
            && targetLeft(a) === targetLeft(b)
            && targetTop(a) === targetTop(b)
            && targetWidth(a) === targetWidth(b)
            && targetHeight(a) === targetHeight(b);
    }

    function getRowBand(t) {
        return roundToEven(targetTop(t) / ROW_BAND_QUANTUM);
    }

    function verticalOverlap(a, b) {
        return Math.min(targetBottom(a), targetBottom(b)) - Math.max(targetTop(a), targetTop(b));
    }

    function isSameRow(curr, cand, cy, ty) {
        return verticalOverlap(curr, cand) > SAME_ROW_OVERLAP_THRESHOLD
            || Math.abs(cy - ty) <= Math.max(Math.min(targetHeight(curr), targetHeight(cand)) * 0.6, 2);
    }

    function computePrimaryEdgeGap(curr, cand, direction) {
        switch (direction) {
            case "Right": return Math.max(0, targetLeft(cand) - targetRight(curr));
            case "Left": return Math.max(0, targetLeft(curr) - targetRight(cand));
            case "Down": return Math.max(0, targetTop(cand) - targetBottom(curr));
            case "Up": return Math.max(0, targetTop(curr) - targetBottom(cand));
            default: return 0;
        }
    }

    function computePerpEdgeGap(curr, cand, isHorizontal) {
        return isHorizontal
            ? Math.max(0, Math.max(targetTop(cand) - targetBottom(curr), targetTop(curr) - targetBottom(cand)))
            : Math.max(0, Math.max(targetLeft(cand) - targetRight(curr), targetLeft(curr) - targetRight(cand)));
    }

    function rectContains(t, lx, ly) {
        const x = targetLeft(t);
        const y = targetTop(t);
        return lx >= x && lx < x + targetWidth(t) && ly >= y && ly < y + targetHeight(t);
    }

    function findNearestToPoint(targets, logicalX, logicalY) {
        if (!Array.isArray(targets) || targets.length === 0) {
            return null;
        }

        // Prefer visible targets (isVisible !== false); fall back to all only when zero visible exist.
        let requireVisible = false;
        for (let i = 0; i < targets.length; i++) {
            if (isTargetVisible(targets[i])) {
                requireVisible = true;
                break;
            }
        }

        let bestContaining = null;
        let bestContainingArea = Infinity;

        let bestOutside = null;
        let bestEdgeDistSq = Infinity;
        let bestCenterDistSq = Infinity;

        for (let i = 0; i < targets.length; i++) {
            const target = targets[i];
            if (requireVisible && !isTargetVisible(target)) {
                continue;
            }
            if (rectContains(target, logicalX, logicalY)) {
                const area = targetWidth(target) * targetHeight(target);
                if (area < bestContainingArea) {
                    bestContainingArea = area;
                    bestContaining = target;
                }
                continue;
            }

            if (bestContaining !== null) {
                continue;
            }

            const left = targetLeft(target);
            const top = targetTop(target);
            const right = targetRight(target);
            const bottom = targetBottom(target);
            const clampedX = Math.max(left, Math.min(right, logicalX));
            const clampedY = Math.max(top, Math.min(bottom, logicalY));
            const dx = logicalX - clampedX;
            const dy = logicalY - clampedY;
            const edgeDistSq = (dx * dx) + (dy * dy);

            const cx = targetCenterX(target);
            const cy = targetCenterY(target);
            const cdx = logicalX - cx;
            const cdy = logicalY - cy;
            const centerDistSq = (cdx * cdx) + (cdy * cdy);

            if (edgeDistSq < bestEdgeDistSq || (edgeDistSq === bestEdgeDistSq && centerDistSq < bestCenterDistSq)) {
                bestEdgeDistSq = edgeDistSq;
                bestCenterDistSq = centerDistSq;
                bestOutside = target;
            }
        }

        return bestContaining !== null ? bestContaining : bestOutside;
    }

    function findDefaultTarget(targets, initialDirection) {
        if (!Array.isArray(targets) || targets.length === 0) {
            return null;
        }

        if (initialDirection === "Up") {
            let best = targets[0];
            let bestRow = getRowBand(best);
            for (let i = 1; i < targets.length; i++) {
                const cand = targets[i];
                const candRow = getRowBand(cand);
                if (candRow > bestRow
                    || (candRow === bestRow && targetLeft(cand) < targetLeft(best))
                    || (candRow === bestRow && targetLeft(cand) === targetLeft(best) && targetTop(cand) < targetTop(best))) {
                    best = cand;
                    bestRow = candRow;
                }
            }
            return best;
        }

        if (initialDirection === "Left") {
            let best = targets[0];
            let bestRow = getRowBand(best);
            for (let i = 1; i < targets.length; i++) {
                const cand = targets[i];
                const candRow = getRowBand(cand);
                if (candRow < bestRow
                    || (candRow === bestRow && targetRight(cand) > targetRight(best))
                    || (candRow === bestRow && targetRight(cand) === targetRight(best) && targetLeft(cand) > targetLeft(best))) {
                    best = cand;
                    bestRow = candRow;
                }
            }
            return best;
        }

        return targets[0];
    }

    function moveHorizontal(targets, matchedIndex, matched, isRight, wrapAround) {
        const cx = targetCenterX(matched);
        const cy = targetCenterY(matched);
        const dir = isRight ? "Right" : "Left";

        let tier1Best = null;
        let tier1BestScore = Infinity;

        let tier2Best = null;
        let tier2BestScore = Infinity;

        for (let i = 0; i < targets.length; i++) {
            if (i === matchedIndex) {
                continue;
            }
            const cand = targets[i];
            if (targetMatches(cand, matched)) {
                continue;
            }

            const tx = targetCenterX(cand);
            const ty = targetCenterY(cand);
            const primaryCenterDelta = isRight ? (tx - cx) : (cx - tx);
            if (primaryCenterDelta <= MIN_FORWARD_DELTA) {
                continue;
            }

            const primaryEdgeGap = computePrimaryEdgeGap(matched, cand, dir);
            const perpEdgeGap = computePerpEdgeGap(matched, cand, true);

            if (isSameRow(matched, cand, cy, ty)) {
                const score = primaryEdgeGap + (Math.abs(cy - ty) * 0.25);
                if (score < tier1BestScore) {
                    tier1BestScore = score;
                    tier1Best = cand;
                }
            } else if (tier1Best === null && perpEdgeGap <= primaryEdgeGap) {
                // Exact 45-degree inclusive horizontal cone: perpEdgeGap <= primaryEdgeGap
                const score = primaryEdgeGap + (perpEdgeGap * 2.5) + (Math.abs(cy - ty) * 0.2);
                if (score < tier2BestScore) {
                    tier2BestScore = score;
                    tier2Best = cand;
                }
            }
        }

        if (tier1Best !== null) {
            return tier1Best;
        }

        if (wrapAround) {
            const sameRowTargets = [];
            for (let i = 0; i < targets.length; i++) {
                const cand = targets[i];
                const ty = targetCenterY(cand);
                if (i === matchedIndex || isSameRow(matched, cand, cy, ty)) {
                    sameRowTargets.push(cand);
                }
            }

            if (sameRowTargets.length >= 2) {
                let extreme = sameRowTargets[0];
                for (let i = 1; i < sameRowTargets.length; i++) {
                    const cand = sameRowTargets[i];
                    if (isRight) {
                        if (targetLeft(cand) < targetLeft(extreme)
                            || (targetLeft(cand) === targetLeft(extreme) && targetTop(cand) < targetTop(extreme))) {
                            extreme = cand;
                        }
                    } else {
                        if (targetLeft(cand) > targetLeft(extreme)
                            || (targetLeft(cand) === targetLeft(extreme) && targetTop(cand) < targetTop(extreme))) {
                            extreme = cand;
                        }
                    }
                }
                return extreme;
            }
        }

        if (tier2Best !== null) {
            return tier2Best;
        }

        return matched;
    }

    function moveVertical(targets, matchedIndex, matched, isDown, wrapAround) {
        const cx = targetCenterX(matched);
        const cy = targetCenterY(matched);
        const dir = isDown ? "Down" : "Up";

        let tier1Best = null;
        let tier1BestScore = Infinity;

        let tier2Best = null;
        let tier2BestScore = Infinity;

        for (let i = 0; i < targets.length; i++) {
            if (i === matchedIndex) {
                continue;
            }
            const cand = targets[i];
            if (targetMatches(cand, matched)) {
                continue;
            }

            const tx = targetCenterX(cand);
            const ty = targetCenterY(cand);
            const primaryCenterDelta = isDown ? (ty - cy) : (cy - ty);
            if (primaryCenterDelta <= MIN_FORWARD_DELTA) {
                continue;
            }

            const primaryEdgeGap = computePrimaryEdgeGap(matched, cand, dir);
            const perpEdgeGap = computePerpEdgeGap(matched, cand, false);
            const score = primaryEdgeGap + (perpEdgeGap * 2.0) + (Math.abs(cx - tx) * 0.15);

            if (perpEdgeGap <= Math.max(primaryCenterDelta * 2.5, 120)) {
                if (score < tier1BestScore) {
                    tier1BestScore = score;
                    tier1Best = cand;
                }
            } else if (tier1Best === null) {
                if (score < tier2BestScore) {
                    tier2BestScore = score;
                    tier2Best = cand;
                }
            }
        }

        if (tier1Best !== null) {
            return tier1Best;
        }
        if (tier2Best !== null) {
            return tier2Best;
        }

        if (wrapAround) {
            let extreme = targets[0];
            for (let i = 1; i < targets.length; i++) {
                const cand = targets[i];
                if (isDown) {
                    if (targetTop(cand) < targetTop(extreme)
                        || (targetTop(cand) === targetTop(extreme) && targetHeight(cand) < targetHeight(extreme))) {
                        extreme = cand;
                    }
                } else {
                    if (targetBottom(cand) > targetBottom(extreme)
                        || (targetBottom(cand) === targetBottom(extreme) && targetHeight(cand) < targetHeight(extreme))) {
                        extreme = cand;
                    }
                }
            }

            let wrapBest = null;
            let bestXDist = Infinity;
            for (let i = 0; i < targets.length; i++) {
                const cand = targets[i];
                const inExtremeBand = isDown
                    ? Math.abs(targetTop(cand) - targetTop(extreme)) <= ROW_BAND_QUANTUM
                    : Math.abs(targetBottom(cand) - targetBottom(extreme)) <= ROW_BAND_QUANTUM;
                if (!inExtremeBand && verticalOverlap(cand, extreme) <= SAME_ROW_OVERLAP_THRESHOLD) {
                    continue;
                }
                const tx = targetCenterX(cand);
                const xDist = Math.abs(cx - tx);
                if (xDist < bestXDist) {
                    bestXDist = xDist;
                    wrapBest = cand;
                }
            }

            if (wrapBest !== null) {
                return wrapBest;
            }
        }

        return matched;
    }

    function moveFocus(targets, current, direction, wrapAround = true) {
        if (!Array.isArray(targets) || targets.length === 0) {
            return null;
        }

        let matchedIndex = -1;
        if (current) {
            for (let i = 0; i < targets.length; i++) {
                if (targetMatches(targets[i], current)) {
                    matchedIndex = i;
                    break;
                }
            }
        }

        if (matchedIndex < 0) {
            return findDefaultTarget(targets, direction);
        }

        const matched = targets[matchedIndex];
        if (targets.length === 1) {
            return matched;
        }

        return (direction === "Left" || direction === "Right")
            ? moveHorizontal(targets, matchedIndex, matched, direction === "Right", wrapAround !== false)
            : moveVertical(targets, matchedIndex, matched, direction === "Down", wrapAround !== false);
    }

    function tryRestoreButtonFocus(targets, previous) {
        if (!Array.isArray(targets) || targets.length === 0 || !previous) {
            return null;
        }

        for (let i = 0; i < targets.length; i++) {
            if (targetMatches(targets[i], previous)) {
                return targets[i];
            }
        }

        const prevCbg = !!previous.isCbg;
        const prevVal = previous.displayValue || "";
        const prevCx = targetDrawCenterX(previous);
        const prevCy = targetDrawCenterY(previous);

        let best = null;
        let bestDistSq = Infinity;
        for (let i = 0; i < targets.length; i++) {
            const cand = targets[i];
            if (!!cand.isCbg !== prevCbg || (cand.displayValue || "") !== prevVal) {
                continue;
            }
            const dx = targetDrawCenterX(cand) - prevCx;
            const dy = targetDrawCenterY(cand) - prevCy;
            const distSq = (dx * dx) + (dy * dy);
            if (distSq < bestDistSq) {
                bestDistSq = distSq;
                best = cand;
            }
        }
        return best;
    }

    const RIGHT_STICK_MAX_LINES_PER_SECOND = 28;
    const REFERENCE_FRAME_MS = 1000 / 60;

    function applyAxisDeadzone(rawValue, deadzone, quadraticCurve = true) {
        if (typeof rawValue !== "number" || !Number.isFinite(rawValue)) {
            return 0;
        }
        const dz = Math.max(0, Math.min(0.95, typeof deadzone === "number" && Number.isFinite(deadzone) ? deadzone : 0.22));
        const clamped = Math.max(-1, Math.min(1, rawValue));
        const abs = Math.abs(clamped);
        if (abs <= dz) {
            return 0;
        }
        const linear = (abs - dz) / (1 - dz);
        const curved = quadraticCurve ? (linear * linear) : linear;
        const mag = Math.max(0, Math.min(1, curved));
        return clamped < 0 ? -mag : mag;
    }

    function stepRightStickScroll(scrollState, rightY, deltaMs) {
        if (!rightY) {
            scrollState.rightStickScrollAccum = 0;
            scrollState.rightStickLastSign = 0;
            return 0;
        }
        // W3C Standard Gamepad polarity: axes[3] < 0 (UP) -> older backlog (+lines); axes[3] > 0 (DOWN) -> bottom (-lines).
        const scrollSign = rightY < 0 ? 1 : -1;
        const safeDeltaMs = (typeof deltaMs === "number" && Number.isFinite(deltaMs) && deltaMs > 0)
            ? deltaMs
            : REFERENCE_FRAME_MS;
        const deltaLines = (-rightY) * RIGHT_STICK_MAX_LINES_PER_SECOND * (safeDeltaMs / 1000);
        if (scrollSign !== scrollState.rightStickLastSign) {
            // Immediate 1-line flick on 0 -> non-zero edge or sign reversal (matches InteractiveInputController).
            scrollState.rightStickLastSign = scrollSign;
            scrollState.rightStickScrollAccum = Math.abs(deltaLines) >= 1 ? deltaLines : scrollSign;
        } else {
            scrollState.rightStickScrollAccum += deltaLines;
        }
        const whole = Math.trunc(scrollState.rightStickScrollAccum);
        if (whole !== 0) {
            scrollState.rightStickScrollAccum -= whole;
        }
        return whole;
    }

    const navApi = {
        ROW_BAND_QUANTUM,
        MIN_FORWARD_DELTA,
        SAME_ROW_OVERLAP_THRESHOLD,
        RIGHT_STICK_MAX_LINES_PER_SECOND,
        isTargetVisible,
        getRevealScrollOffset,
        applyAxisDeadzone,
        stepRightStickScroll,
        findNearestToPoint,
        findDefaultTarget,
        moveFocus,
        tryRestoreButtonFocus
    };

    if (typeof module !== "undefined" && module.exports) {
        module.exports = { nav: navApi };
    }
    if (typeof root !== "undefined" && root) {
        root.hyperaInputNav = navApi;
    }
    if (typeof window === "undefined" || typeof document === "undefined") {
        return;
    }

    if (window.hyperaInput) {
        return;
    }

    // =========================================================================
    // 2. Helpers: Analog Stick, DAS/ARR Directional Repeater, Key/Gamepad Matching
    // =========================================================================
    const DAS_MS = 300;
    const ARR_MS = 83;
    const MAX_DELTA_MS = 100;
    const BUTTON_THRESHOLD = 0.5;
    const GAMEPAD_WEST_BTN = 2;
    const GAMEPAD_L1_BTN = 4;
    const GAMEPAD_R1_BTN = 5;
    const GAMEPAD_DPAD_UP = 12;
    const GAMEPAD_DPAD_DOWN = 13;
    const GAMEPAD_DPAD_LEFT = 14;
    const GAMEPAD_DPAD_RIGHT = 15;

    const MODIFIER_ONLY_CODES = new Set([
        "ControlLeft", "ControlRight",
        "AltLeft", "AltRight",
        "ShiftLeft", "ShiftRight",
        "MetaLeft", "MetaRight",
        "OSLeft", "OSRight",
        "CapsLock", "NumLock", "ScrollLock"
    ]);

    const GLOBAL_NON_UNDO_ACTIONS = [
        "SaveState",
        "LoadState",
        "SaveSlotPrev",
        "SaveSlotNext",
        "ToggleFullscreen"
    ];

    function createRepeater(channelCount) {
        return {
            held: new Array(channelCount).fill(false),
            timer: new Array(channelCount).fill(0),
            repeating: new Array(channelCount).fill(false),
            reset() {
                this.held.fill(false);
                this.timer.fill(0);
                this.repeating.fill(false);
            },
            update(index, isHeld, deltaMs) {
                if (!isHeld) {
                    this.held[index] = false;
                    this.timer[index] = 0;
                    this.repeating[index] = false;
                    return false;
                }
                if (!this.held[index]) {
                    this.held[index] = true;
                    this.timer[index] = 0;
                    this.repeating[index] = false;
                    return true;
                }
                this.timer[index] += deltaMs;
                const threshold = this.repeating[index] ? ARR_MS : DAS_MS;
                if (this.timer[index] >= threshold) {
                    this.timer[index] -= threshold;
                    if (this.timer[index] >= ARR_MS) {
                        this.timer[index] %= ARR_MS;
                    }
                    this.repeating[index] = true;
                    return true;
                }
                return false;
            }
        };
    }

    function applyRadialDeadzone(rawX, rawY, deadzone) {
        const dz = Math.max(0.05, Math.min(0.85, typeof deadzone === "number" ? deadzone : 0.22));
        const x = Number.isFinite(rawX) ? rawX : 0;
        const y = Number.isFinite(rawY) ? rawY : 0;
        const r = Math.hypot(x, y);
        if (r <= dz) {
            return { x: 0, y: 0, magnitude: 0 };
        }
        const clamped = Math.min(1, r);
        const linear = (clamped - dz) / (1 - dz);
        const curved = linear * linear; // quadratic curve matching AnalogStickMath
        const inv = 1 / r;
        return { x: x * inv * curved, y: y * inv * curved, magnitude: curved };
    }

    function readPrimaryGamepadSnapshot() {
        if (!navigator || typeof navigator.getGamepads !== "function") {
            return { connected: false, count: 0, mask: 0, lx: 0, ly: 0, rx: 0, ry: 0 };
        }
        let pads;
        try {
            pads = navigator.getGamepads();
        } catch (_) {
            return { connected: false, count: 0, mask: 0, lx: 0, ly: 0, rx: 0, ry: 0 };
        }
        if (!pads) {
            return { connected: false, count: 0, mask: 0, lx: 0, ly: 0, rx: 0, ry: 0 };
        }

        let count = 0;
        let primary = null;
        let mask = 0;
        let lx = 0;
        let ly = 0;
        let rx = 0;
        let ry = 0;

        for (let p = 0; p < pads.length; p++) {
            const gp = pads[p];
            if (!gp || !gp.connected) {
                continue;
            }
            count++;
            if (!primary) {
                primary = gp;
            }
            const btns = gp.buttons || [];
            const lim = Math.min(16, btns.length);
            for (let i = 0; i < lim; i++) {
                const b = btns[i];
                if (b && (b.pressed || (typeof b.value === "number" && b.value >= BUTTON_THRESHOLD))) {
                    mask |= (1 << i);
                }
            }
            const axes = gp.axes || [];
            const alx = axes.length > 0 && Number.isFinite(axes[0]) ? axes[0] : 0;
            const aly = axes.length > 1 && Number.isFinite(axes[1]) ? axes[1] : 0;
            const arx = axes.length > 2 && Number.isFinite(axes[2]) ? axes[2] : 0;
            const ary = axes.length > 3 && Number.isFinite(axes[3]) ? axes[3] : 0;
            if (Math.hypot(alx, aly) > Math.hypot(lx, ly)) {
                lx = alx;
                ly = aly;
            }
            if (Math.hypot(arx, ary) > Math.hypot(rx, ry)) {
                rx = arx;
                ry = ary;
            }
        }

        return { connected: count > 0, count, mask, lx, ly, rx, ry };
    }

    function countConnectedGamepads() {
        return readPrimaryGamepadSnapshot().count;
    }

    function getCanonicalCode(ev) {
        if (ev.code && ev.code !== "Unidentified") {
            return ev.code;
        }
        if (ev.key === "Escape") return "Escape";
        if (ev.key === "Enter") return "Enter";
        if (ev.key === " ") return "Space";
        if (ev.key === "ArrowUp" || ev.key === "ArrowDown" || ev.key === "ArrowLeft" || ev.key === "ArrowRight") {
            return ev.key;
        }
        if (ev.key && /^F([1-9]|1[0-2])$/.test(ev.key)) return ev.key;
        return ev.code || "";
    }

    function eventMatchesChord(ev, code, chord) {
        if (!chord || !chord.code) {
            return false;
        }
        return chord.code === code
            && !!chord.ctrl === !!ev.ctrlKey
            && !!chord.alt === !!ev.altKey
            && !!chord.shift === !!ev.shiftKey
            && !!chord.meta === !!ev.metaKey;
    }

    function isNumericJumpKey(ev, code) {
        if (ev.ctrlKey || ev.altKey || ev.metaKey) {
            return null;
        }
        if (!ev.shiftKey && code.length === 6 && code.startsWith("Digit")) {
            return code[5];
        }
        if (code.length === 7 && code.startsWith("Numpad") && code[6] >= "0" && code[6] <= "9") {
            return code[6];
        }
        if ((!ev.shiftKey && code === "Minus") || code === "NumpadSubtract") {
            return "-";
        }
        return null;
    }

    function isInsideUnrelatedUiOverlay(target, stageEl, inputEl) {
        if (!target || target === document.body || target === document.documentElement) {
            return false;
        }
        if (stageEl && (target === stageEl || stageEl.contains(target))) {
            return false;
        }
        if (inputEl && target === inputEl) {
            return false;
        }
        if (typeof target.closest === "function") {
            if (target.closest(".mud-dialog, .mud-drawer-open, .mud-popover-open, .hypera-side-drawer, .hypera-mobile-drawer, .hypera-input-settings-root")) {
                return true;
            }
            const editable = target.closest("input, textarea, select, [contenteditable='true']");
            if (editable && editable !== inputEl) {
                return true;
            }
        }
        return false;
    }

    function isAnyModalDialogOpen() {
        return !!document.querySelector(".mud-dialog-container .mud-dialog, .hypera-side-drawer, .hypera-mobile-drawer");
    }

    function isImeComposing(ev) {
        return !!(ev.isComposing || ev.keyCode === 229 || ev.key === "Process");
    }

    // =========================================================================
    // 3. Shared Binding Capture & Gamepad Count Subscribers
    // =========================================================================
    let activeCaptureCleanup = null;
    let isCapturingBinding = false;

    const gpCountSubscribers = new Map();
    let nextGpSubId = 1;
    let gpCountListenersAttached = false;

    function broadcastGamepadCount() {
        const count = countConnectedGamepads();
        for (const sub of gpCountSubscribers.values()) {
            sub.dotNetRef.invokeMethodAsync(sub.method, count).catch(() => {});
        }
    }

    function ensureGpCountListeners() {
        if (gpCountListenersAttached) {
            return;
        }
        gpCountListenersAttached = true;
        window.addEventListener("gamepadconnected", broadcastGamepadCount);
        window.addEventListener("gamepaddisconnected", broadcastGamepadCount);
    }

    function maybeRemoveGpCountListeners() {
        if (gpCountListenersAttached && gpCountSubscribers.size === 0) {
            gpCountListenersAttached = false;
            window.removeEventListener("gamepadconnected", broadcastGamepadCount);
            window.removeEventListener("gamepaddisconnected", broadcastGamepadCount);
        }
    }

    function stopCaptureCore() {
        if (activeCaptureCleanup) {
            const fn = activeCaptureCleanup;
            activeCaptureCleanup = null;
            fn();
        }
        isCapturingBinding = false;
    }

    // =========================================================================
    // 4. Active PlayStage Session Controller (singleton per active PlayStage)
    // =========================================================================
    let session = null;

    function createDefaultConfig() {
        return {
            keyboardMode: "Legacy",
            stringInputPolicy: "InputBoxFirst",
            gamepadEnabled: true,
            gamepadLayout: "Xbox",
            pointerMode: "Focus",
            pointerCursor: "Auto",
            analogDeadzone: 0.22,
            virtualCursorSpeed: 650,
            scrollLinesPerStep: 3,
            mouseWheelScrollLines: 3,
            focusWrapAround: true,
            showFocusOutline: true,
            bButton: "RightClick",
            useVirtualKeyboardWhenUsingMouse: false,
            keyboard: {},
            gamepad: {}
        };
    }

    function createDefaultState() {
        return {
            engineStatus: "WaitingInput",
            pendingKind: null,
            generationId: -1,
            hasTimeout: false,
            canSkipWithMessageSkip: false,
            isButtonOnly: false,
            mouseExtended: false,
            viewportWidth: 800,
            viewportHeight: 600,
            maxScrollOffsetLines: 0,
            canUndo: false,
            isFullscreen: false,
            oskOpen: false
        };
    }

    function buildChordModifierMask(gpMap) {
        let mask = 0;
        if (!gpMap) {
            return 0;
        }
        for (const action of Object.keys(gpMap)) {
            const list = gpMap[action];
            if (!Array.isArray(list)) {
                continue;
            }
            for (let i = 0; i < list.length; i++) {
                const b = list[i];
                if (b && typeof b.modifier === "number" && b.modifier >= 0 && b.modifier < 16) {
                    mask |= (1 << b.modifier);
                }
            }
        }
        return mask;
    }

    function attachSession(dotNetRef, stageEl, focusRingEl, cursorEl, inputEl, config) {
        detachSession();
        if (!dotNetRef) {
            return;
        }

        const cfg = Object.assign(createDefaultConfig(), config || {});
        const s = {
            dotNetRef,
            stageEl: stageEl || null,
            focusRingEl: focusRingEl || null,
            cursorEl: cursorEl || null,
            inputEl: inputEl || null,
            config: cfg,
            chordModifierMask: buildChordModifierMask(cfg.gamepad),
            state: createDefaultState(),
            targets: [],
            paused: false,

            sceneFocus: "None", // "None" | "InputBox" | "ConsoleButton"
            focusedTarget: null,
            focusedTargetKey: null,
            pointerMode: cfg.pointerMode === "VirtualCursor" ? "VirtualCursor" : "Focus",
            lastInputDevice: "KeyboardMouse", // "KeyboardMouse" | "Gamepad" | "Touch"
            cursorX: 400,
            cursorY: 300,
            cursorInitialized: false,

            trackedGenerationId: -1,
            lastValuePromptKind: null,
            lastValuePromptHadTimeout: false,
            lastValueFocusKind: "None",
            lastValueFocusedTarget: null,
            inputSubmittedSinceLastPrompt: false,

            lastEmittedBadgeKey: "",
            lastEmittedSkip: false,

            lastHoverSyncTs: 0,
            lastSentHoverX: -1,
            lastSentHoverY: -1,
            lastSentHoverInside: false,
            pendingHoverX: 0,
            pendingHoverY: 0,
            pendingHoverInside: false,
            hoverSyncTimerId: 0,

            keyboardCancelConsumedByUi: false,
            gamepadCancelConsumedByUi: false,
            keyboardCancelSkipHeld: false,
            keyboardFastForwardSkipHeld: false,
            gamepadCancelSkipHeld: false,
            gamepadFastForwardSkipHeld: false,
            mouseRightSkipHeld: false,
            suppressNextContextMenu: false,

            prevGamepadMask: 0,
            gamepadChordModifiersConsumed: 0,
            gamepadChordButtonsConsumed: 0,
            rightStickScrollAccum: 0,
            rightStickLastSign: 0,
            dpadRepeater: createRepeater(4),
            scrollRepeater: createRepeater(2),

            rafId: 0,
            lastRafTs: 0,
            disposed: false,
            cleanup: null
        };

        function invoke(method, ...args) {
            if (s.disposed || !s.dotNetRef) {
                return;
            }
            try {
                const p = s.dotNetRef.invokeMethodAsync(method, ...args);
                if (p && typeof p.catch === "function") {
                    p.catch(() => {});
                }
            } catch (_) {
                // Ignore disposed DotNetObjectReference
            }
        }

        function isValueInputPrompt() {
            const k = s.state.pendingKind;
            return s.state.engineStatus === "WaitingInput"
                && (k === "IntValue" || k === "OneInt" || k === "StringValue" || k === "OneString");
        }

        function isNumericInputPrompt() {
            const k = s.state.pendingKind;
            return s.state.engineStatus === "WaitingInput" && (k === "IntValue" || k === "OneInt");
        }

        function isStringInputPrompt() {
            const k = s.state.pendingKind;
            return s.state.engineStatus === "WaitingInput" && (k === "StringValue" || k === "OneString");
        }

        function isDirectMousePrompt() {
            return s.state.engineStatus === "WaitingInput"
                && (s.state.pendingKind === "MouseClick" || !!s.state.mouseExtended);
        }

        function isWaitOrRunningState() {
            const st = s.state.engineStatus;
            if (st === "Running" || st === "Yielded") {
                return true;
            }
            const k = s.state.pendingKind;
            return st === "WaitingInput" && (k === "AnyKey" || k === "TimedWait");
        }

        function matchesKb(action, ev, code) {
            const list = s.config.keyboard && s.config.keyboard[action];
            if (!Array.isArray(list)) {
                return false;
            }
            for (let i = 0; i < list.length; i++) {
                if (eventMatchesChord(ev, code, list[i])) {
                    return true;
                }
            }
            return false;
        }

        function matchesKbCode(action, code) {
            const list = s.config.keyboard && s.config.keyboard[action];
            if (!Array.isArray(list)) {
                return false;
            }
            for (let i = 0; i < list.length; i++) {
                if (list[i] && list[i].code === code) {
                    return true;
                }
            }
            return false;
        }

        function getMatchedKbChord(action, ev, code) {
            const list = s.config.keyboard && s.config.keyboard[action];
            if (!Array.isArray(list)) {
                return null;
            }
            for (let i = 0; i < list.length; i++) {
                if (eventMatchesChord(ev, code, list[i])) {
                    return list[i];
                }
            }
            return null;
        }

        function isGpHeld(action, mask, allowModifierChords = true, allowBareButtons = true) {
            const list = s.config.gamepad && s.config.gamepad[action];
            if (!Array.isArray(list)) {
                return false;
            }
            for (let i = 0; i < list.length; i++) {
                const b = list[i];
                if (!b || typeof b.button !== "number") continue;
                const hasMod = typeof b.modifier === "number";
                if (hasMod && !allowModifierChords) continue;
                if (!hasMod && !allowBareButtons) continue;
                const btnBit = 1 << b.button;
                if ((mask & btnBit) === 0) continue;
                if (hasMod && (mask & (1 << b.modifier)) === 0) continue;
                return true;
            }
            return false;
        }

        function findGpJustPressed(action, mask, pressedMask, requireModifier = false, allowModifier = true) {
            const list = s.config.gamepad && s.config.gamepad[action];
            if (!Array.isArray(list)) {
                return null;
            }
            for (let i = 0; i < list.length; i++) {
                const b = list[i];
                if (!b || typeof b.button !== "number") continue;
                const hasMod = typeof b.modifier === "number";
                if (requireModifier && !hasMod) continue;
                if (!allowModifier && hasMod) continue;
                const btnBit = 1 << b.button;
                if (hasMod) {
                    const modBit = 1 << b.modifier;
                    if ((mask & modBit) !== 0 && (pressedMask & btnBit) !== 0) {
                        return b;
                    }
                } else if ((pressedMask & btnBit) !== 0) {
                    return b;
                }
            }
            return null;
        }

        function hasAnyActiveChordModifier(mask) {
            return (mask & s.chordModifierMask) !== 0;
        }

        function syncSkip(forceOff = false) {
            const desired = !forceOff && !s.paused && !isCapturingBinding && !s.state.oskOpen && isWaitOrRunningState() && (
                s.keyboardFastForwardSkipHeld
                || s.keyboardCancelSkipHeld
                || s.gamepadFastForwardSkipHeld
                || s.gamepadCancelSkipHeld
                || s.mouseRightSkipHeld
            );
            if (forceOff) {
                s.keyboardFastForwardSkipHeld = false;
                s.keyboardCancelSkipHeld = false;
                s.gamepadFastForwardSkipHeld = false;
                s.gamepadCancelSkipHeld = false;
                s.mouseRightSkipHeld = false;
            }
            if (desired !== s.lastEmittedSkip) {
                s.lastEmittedSkip = desired;
                invoke("OnSetMessageSkipAsync", desired);
            }
        }

        function emitBadgeIfChanged() {
            const key = `${s.sceneFocus}|${s.lastInputDevice}|${s.pointerMode}`;
            if (key !== s.lastEmittedBadgeKey) {
                s.lastEmittedBadgeKey = key;
                invoke("OnInputStateBadgeChangedAsync", s.sceneFocus, s.lastInputDevice, s.pointerMode);
            }
        }

        function focusInputDom() {
            const el = s.inputEl;
            if (el && !el.disabled && typeof el.focus === "function") {
                try {
                    el.focus({ preventScroll: true });
                } catch (_) {
                    el.focus();
                }
            }
        }

        function focusStageDom() {
            const inp = s.inputEl;
            if (inp && document.activeElement === inp && typeof inp.blur === "function") {
                inp.blur();
            }
            const st = s.stageEl;
            if (st && typeof st.focus === "function" && document.activeElement !== st) {
                try {
                    st.focus({ preventScroll: true });
                } catch (_) {
                    st.focus();
                }
            }
        }

        function updateOverlays() {
            const ring = s.focusRingEl;
            const cur = s.cursorEl;
            const modern = s.config.keyboardMode === "Modern";
            const gamepadActive = s.lastInputDevice === "Gamepad";

            if (ring) {
                const showRing = s.config.showFocusOutline !== false
                    && !s.state.oskOpen
                    && isValueInputPrompt()
                    && s.sceneFocus === "ConsoleButton"
                    && s.pointerMode === "Focus"
                    && s.focusedTarget !== null
                    && isTargetVisible(s.focusedTarget)
                    && (modern || gamepadActive);
                if (showRing) {
                    const t = s.focusedTarget;
                    const dl = targetDrawLeft(t);
                    const dt = targetDrawTop(t);
                    const dw = targetDrawWidth(t);
                    const dh = targetDrawHeight(t);
                    ring.style.display = "block";
                    ring.style.left = `${dl >= 0 ? Math.max(0, dl - 2) : (dl - 2)}px`;
                    ring.style.top = `${dt >= 0 ? Math.max(0, dt - 2) : (dt - 2)}px`;
                    ring.style.width = `${Math.max(4, dw + 4)}px`;
                    ring.style.height = `${Math.max(4, dh + 4)}px`;
                } else {
                    ring.style.display = "none";
                }
            }

            if (cur) {
                const mode = s.config.pointerCursor || "Auto";
                let showCursor = false;
                if (!s.state.oskOpen && mode !== "Never") {
                    if (mode === "Always") {
                        showCursor = gamepadActive || s.pointerMode === "VirtualCursor";
                    } else if (mode === "VirtualOnly") {
                        showCursor = s.pointerMode === "VirtualCursor";
                    } else {
                        // Auto
                        showCursor = s.pointerMode === "VirtualCursor" && gamepadActive;
                    }
                }
                if (showCursor) {
                    cur.style.display = "block";
                    cur.style.transform = `translate(${s.cursorX}px, ${s.cursorY}px)`;
                } else {
                    cur.style.display = "none";
                }
            }

            if (s.inputEl) {
                const highlightBox = (modern || gamepadActive)
                    && isValueInputPrompt()
                    && !s.state.isButtonOnly
                    && s.sceneFocus === "InputBox";
                s.inputEl.classList.toggle("hypera-input-focused-ring", highlightBox);
            }
        }

        function restoreLiveTarget(targets, previous, previousKey) {
            if (!Array.isArray(targets) || targets.length === 0) {
                return null;
            }
            if (previousKey) {
                for (let i = 0; i < targets.length; i++) {
                    if (targets[i] && targets[i].key === previousKey) {
                        return targets[i];
                    }
                }
            }
            return tryRestoreButtonFocus(targets, previous);
        }

        function requestRevealScrollIfNeeded(target) {
            const offset = getRevealScrollOffset(target);
            if (offset !== null) {
                invoke("OnSetScrollOffsetAsync", offset);
            }
        }

        function moveButtonFocusAndReveal(direction, syncDomFocus) {
            if (s.targets.length === 0) {
                return;
            }
            const current = s.focusedTarget;
            const next = moveFocus(s.targets, current, direction, s.config.focusWrapAround !== false);
            if (next) {
                setSceneFocus("ConsoleButton", next, syncDomFocus);
                requestRevealScrollIfNeeded(next);
            } else if (current) {
                const liveCurrent = restoreLiveTarget(s.targets, current, s.focusedTargetKey) || current;
                requestRevealScrollIfNeeded(liveCurrent);
            }
        }

        function toggleFocusCursorMode(syncDomFocus) {
            if (s.pointerMode === "VirtualCursor") {
                s.pointerMode = "Focus";
                if (isValueInputPrompt() && s.targets.length > 0) {
                    const nearest = findNearestToPoint(s.targets, s.cursorX, s.cursorY);
                    if (nearest) {
                        setSceneFocus("ConsoleButton", nearest, syncDomFocus);
                        requestRevealScrollIfNeeded(nearest);
                        return;
                    }
                }
                updateOverlays();
                emitBadgeIfChanged();
            } else {
                setPointerMode("VirtualCursor");
            }
        }

        function resetRightStickScroll() {
            s.rightStickScrollAccum = 0;
            s.rightStickLastSign = 0;
        }

        function setSceneFocus(kind, target, syncDomFocus) {
            s.sceneFocus = kind;
            s.focusedTarget = kind === "ConsoleButton" ? (target || null) : null;
            s.focusedTargetKey = s.focusedTarget && s.focusedTarget.key ? s.focusedTarget.key : null;
            if (isValueInputPrompt()) {
                s.lastValueFocusKind = s.sceneFocus;
                s.lastValueFocusedTarget = s.focusedTarget;
            }
            if (syncDomFocus && !s.state.oskOpen) {
                if (kind === "InputBox" && !s.state.isButtonOnly) {
                    focusInputDom();
                } else if (kind === "ConsoleButton") {
                    focusStageDom();
                }
            }
            updateOverlays();
            emitBadgeIfChanged();
        }

        function setLastDevice(device) {
            if (s.lastInputDevice !== device) {
                s.lastInputDevice = device;
                updateOverlays();
                emitBadgeIfChanged();
            }
        }

        function ensureFocusPointerMode() {
            if (s.pointerMode !== "Focus") {
                s.pointerMode = "Focus";
                updateOverlays();
                emitBadgeIfChanged();
            }
        }

        function setPointerMode(mode) {
            if (s.pointerMode !== mode) {
                s.pointerMode = mode;
                updateOverlays();
                emitBadgeIfChanged();
            }
        }

        function syncPromptState(nextState, nextTargets) {
            const prevOsk = s.state.oskOpen;
            const isTimeoutRefresh = !!(nextState && nextState.isTimeoutRefresh);
            if (nextState && nextState.inputSubmittedSinceLastPrompt) {
                s.inputSubmittedSinceLastPrompt = true;
            }
            if (nextState) {
                s.state = Object.assign(s.state, nextState);
            }
            if (Array.isArray(nextTargets)) {
                s.targets = nextTargets;
            }

            if (!s.cursorInitialized && s.state.viewportWidth > 0 && s.state.viewportHeight > 0) {
                s.cursorX = s.state.viewportWidth * 0.5;
                s.cursorY = s.state.viewportHeight * 0.5;
                s.cursorInitialized = true;
            } else {
                s.cursorX = Math.max(0, Math.min(Math.max(1, s.state.viewportWidth) - 1, s.cursorX));
                s.cursorY = Math.max(0, Math.min(Math.max(1, s.state.viewportHeight) - 1, s.cursorY));
            }

            if (!isValueInputPrompt()) {
                s.trackedGenerationId = -1;
                if (s.sceneFocus !== "None" || s.focusedTarget !== null) {
                    setSceneFocus("None", null, false);
                } else {
                    updateOverlays();
                }
                syncSkip();
                return;
            }

            const genId = s.state.generationId;
            const targets = s.targets;
            const isBtnOnly = !!s.state.isButtonOnly;
            const sameGen = genId === s.trackedGenerationId;

            if (sameGen) {
                if (isBtnOnly && s.sceneFocus === "InputBox") {
                    const def = findDefaultTarget(targets, "Down");
                    setSceneFocus(def ? "ConsoleButton" : "None", def, s.config.keyboardMode === "Modern");
                } else if (s.sceneFocus === "ConsoleButton") {
                    const restored = restoreLiveTarget(targets, s.focusedTarget, s.focusedTargetKey);
                    if (restored) {
                        s.focusedTarget = restored;
                        s.focusedTargetKey = restored.key || null;
                        s.lastValueFocusedTarget = restored;
                        updateOverlays();
                    } else if (targets.length > 0) {
                        setSceneFocus("ConsoleButton", findDefaultTarget(targets, "Down"), false);
                    } else {
                        setSceneFocus(isBtnOnly ? "None" : "InputBox", null, false);
                    }
                } else if (s.sceneFocus === "None" && targets.length > 0 && (isBtnOnly || isNumericInputPrompt())) {
                    setSceneFocus("ConsoleButton", findDefaultTarget(targets, "Down"), false);
                } else if (prevOsk && !s.state.oskOpen && !isBtnOnly && s.sceneFocus === "InputBox") {
                    focusInputDom();
                    updateOverlays();
                } else {
                    updateOverlays();
                }
                syncSkip();
                return;
            }

            // New value input prompt generation
            const prevWasTimedStr = s.lastValuePromptHadTimeout
                && (s.lastValuePromptKind === "StringValue" || s.lastValuePromptKind === "OneString");
            const currIsTimedStr = !!s.state.hasTimeout && isStringInputPrompt();
            const shouldPreserveTimed = !isBtnOnly
                && (isTimeoutRefresh || (prevWasTimedStr && currIsTimedStr && !s.inputSubmittedSinceLastPrompt))
                && (s.lastValueFocusKind === "ConsoleButton" || s.sceneFocus === "ConsoleButton");

            const prevBtn = s.sceneFocus === "ConsoleButton" ? s.focusedTarget : s.lastValueFocusedTarget;

            s.trackedGenerationId = genId;
            s.inputSubmittedSinceLastPrompt = false;
            s.lastValuePromptKind = s.state.pendingKind;
            s.lastValuePromptHadTimeout = !!s.state.hasTimeout;

            const shouldSyncDom = s.config.keyboardMode === "Modern" && !s.paused && !isCapturingBinding && !isAnyModalDialogOpen();

            if (isBtnOnly) {
                const def = findDefaultTarget(targets, "Down");
                setSceneFocus(def ? "ConsoleButton" : "None", def, shouldSyncDom);
            } else if (shouldPreserveTimed) {
                const restored = tryRestoreButtonFocus(targets, prevBtn);
                if (restored) {
                    setSceneFocus("ConsoleButton", restored, shouldSyncDom);
                } else {
                    setSceneFocus("InputBox", null, shouldSyncDom);
                }
            } else if (isNumericInputPrompt()) {
                if (targets.length > 0) {
                    setSceneFocus("ConsoleButton", findDefaultTarget(targets, "Down"), shouldSyncDom);
                } else {
                    setSceneFocus("InputBox", null, shouldSyncDom);
                }
            } else if (s.config.stringInputPolicy === "ButtonsFirstWhenAvailable" && targets.length > 0) {
                setSceneFocus("ConsoleButton", findDefaultTarget(targets, "Down"), shouldSyncDom);
            } else {
                setSceneFocus("InputBox", null, shouldSyncDom);
            }

            syncSkip();
        }

        function fireGlobalAction(action) {
            switch (action) {
                case "Undo":
                    if (s.state.canUndo) {
                        invoke("OnUndoShortcutAsync");
                    }
                    return true;
                case "SaveState":
                    invoke("OnSaveStateShortcutAsync");
                    return true;
                case "LoadState":
                    invoke("OnLoadStateShortcutAsync");
                    return true;
                case "SaveSlotPrev":
                    invoke("OnPrevSaveSlotShortcutAsync");
                    return true;
                case "SaveSlotNext":
                    invoke("OnNextSaveSlotShortcutAsync");
                    return true;
                case "ToggleFullscreen":
                    invoke("OnFullscreenShortcutAsync");
                    return true;
                default:
                    return false;
            }
        }

        function activateCurrentTargetOrCursor(mouseButton = 1) {
            if (s.pointerMode === "VirtualCursor") {
                s.inputSubmittedSinceLastPrompt = true;
                invoke("OnClickLogicalPointAsync", Math.round(s.cursorX), Math.round(s.cursorY), mouseButton);
                return true;
            }
            const t = restoreLiveTarget(s.targets, s.focusedTarget, s.focusedTargetKey) || s.focusedTarget;
            if (t) {
                const ax = typeof t.activationX === "number" ? t.activationX : targetCenterX(t);
                const ay = typeof t.activationY === "number" ? t.activationY : targetCenterY(t);
                if (!isTargetVisible(t)) {
                    const revealOffset = getRevealScrollOffset(t);
                    if (mouseButton === 1) {
                        s.inputSubmittedSinceLastPrompt = true;
                        invoke("OnActivateFocusedTargetAsync", t.key || "", revealOffset, ax, ay);
                    } else if (revealOffset !== null) {
                        invoke("OnSetScrollOffsetAsync", revealOffset);
                    }
                    return true;
                }
                s.inputSubmittedSinceLastPrompt = true;
                invoke("OnClickLogicalPointAsync", ax, ay, mouseButton);
                return true;
            }
            return false;
        }

        function submitCurrentInputBox() {
            const text = s.inputEl ? (s.inputEl.value || "") : "";
            s.inputSubmittedSinceLastPrompt = true;
            invoke("OnSubmitInputBufferAsync", text);
        }

        function onKeyDown(ev) {
            if (s.disposed || s.paused || isCapturingBinding || isAnyModalDialogOpen()) {
                return;
            }
            // Priority 2: IME composition guard
            if (isImeComposing(ev)) {
                return;
            }
            if (isInsideUnrelatedUiOverlay(ev.target, s.stageEl, s.inputEl)) {
                return;
            }

            const code = getCanonicalCode(ev);
            if (!code || MODIFIER_ONLY_CODES.has(code)) {
                return;
            }

            const inInputEl = s.inputEl && document.activeElement === s.inputEl;
            const inputValue = s.inputEl ? (s.inputEl.value || "") : "";
            const inInputBox = (s.sceneFocus === "InputBox" || inInputEl) && isValueInputPrompt() && !s.state.isButtonOnly;
            const modern = s.config.keyboardMode === "Modern";

            // Priority 3: Global preemptive StateAndHistory & HostChrome hotkeys
            // Always swallow matched global hotkeys (including auto-repeat) so held keys never fall
            // through to browser defaults (F6/F7/F11/Ctrl+Z) or Priority 5 OSK dismissal.
            const undoChord = getMatchedKbChord("Undo", ev, code);
            if (undoChord) {
                const isCtrlZ = undoChord.code === "KeyZ" && undoChord.ctrl && !undoChord.alt && !undoChord.meta && !undoChord.shift;
                if (isCtrlZ && inInputBox && inputValue.length > 0 && !s.state.oskOpen) {
                    // Yield Ctrl+Z to native text-box undo when buffer has text!
                    return;
                }
                if (!undoChord.barePrintable || (!inInputBox && !s.state.oskOpen)) {
                    ev.preventDefault();
                    ev.stopPropagation();
                    if (!ev.repeat) {
                        setLastDevice("KeyboardMouse");
                        fireGlobalAction("Undo");
                    }
                    return;
                }
            }

            for (let i = 0; i < GLOBAL_NON_UNDO_ACTIONS.length; i++) {
                const act = GLOBAL_NON_UNDO_ACTIONS[i];
                const chord = getMatchedKbChord(act, ev, code);
                if (chord && (!chord.barePrintable || (!inInputBox && !s.state.oskOpen))) {
                    ev.preventDefault();
                    ev.stopPropagation();
                    if (!ev.repeat) {
                        setLastDevice("KeyboardMouse");
                        fireGlobalAction(act);
                    }
                    return;
                }
            }

            // Priority 5 (also runs if OSK somehow open during wait): Physical first key closes OSK and is SWALLOWED!
            if (s.state.oskOpen) {
                if (matchesKb("CancelOrSkip", ev, code) || (code === "Escape" && !ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey)) {
                    s.keyboardCancelConsumedByUi = true;
                }
                ev.preventDefault();
                ev.stopPropagation();
                setLastDevice("KeyboardMouse");
                s.state.oskOpen = false;
                if (isValueInputPrompt() && !s.state.isButtonOnly) {
                    setSceneFocus("InputBox", null, true);
                } else {
                    updateOverlays();
                }
                invoke("OnCloseOskAsync", true);
                return;
            }

            // Priority 4: Wait / Running / Yielded states
            if (isWaitOrRunningState()) {
                setLastDevice("KeyboardMouse");
                if (matchesKb("FastForwardSkip", ev, code)) {
                    ev.preventDefault();
                    s.keyboardFastForwardSkipHeld = true;
                    syncSkip();
                    return;
                }

                if (modern && matchesKb("CancelOrSkip", ev, code)) {
                    if (code === "Escape" && s.state.isFullscreen && !ev.repeat && !s.keyboardCancelConsumedByUi) {
                        ev.preventDefault();
                        invoke("OnEscapeShortcutAsync");
                        return;
                    }
                    ev.preventDefault();
                    if (!s.keyboardCancelConsumedByUi) {
                        s.keyboardCancelSkipHeld = true;
                        syncSkip();
                    }
                    return;
                }

                if (code === "Escape" && !ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey) {
                    if (s.state.isFullscreen && !ev.repeat) {
                        ev.preventDefault();
                        invoke("OnEscapeShortcutAsync");
                    }
                    return;
                }

                if (handleKeyboardScroll(ev, code)) {
                    return;
                }

                if (s.state.pendingKind === "AnyKey" ||
                    (s.state.pendingKind === "TimedWait" && s.state.canSkipWithMessageSkip)) {
                    if (modern) {
                        if (!ev.repeat && matchesKb("Confirm", ev, code)) {
                            ev.preventDefault();
                            invoke("OnAdvanceWaitAsync", ev.key || "");
                        }
                    } else if (!ev.repeat && !ev.ctrlKey && !ev.altKey && !ev.metaKey) {
                        ev.preventDefault();
                        invoke("OnAdvanceWaitAsync", ev.key || "");
                    }
                }
                return;
            }

            // Non-value / Completed / Faulted
            if (!isValueInputPrompt()) {
                if (code === "Escape" && s.state.isFullscreen && !ev.repeat) {
                    ev.preventDefault();
                    invoke("OnEscapeShortcutAsync");
                    return;
                }
                handleKeyboardScroll(ev, code);
                return;
            }

            setLastDevice("KeyboardMouse");

            // Priority 6A: Legacy keyboard mode — leave arrows/Z/X untouched!
            if (!modern) {
                if (code === "Escape" && s.state.isFullscreen && !ev.repeat) {
                    ev.preventDefault();
                    invoke("OnEscapeShortcutAsync");
                    return;
                }
                if (handleKeyboardScroll(ev, code)) {
                    return;
                }
                if (!ev.repeat && matchesKb("ToggleOsk", ev, code) && !s.state.isButtonOnly) {
                    ev.preventDefault();
                    invoke("OnOpenOskAsync");
                    return;
                }
                if (s.state.pendingKind === "IntValue" || s.state.pendingKind === "StringValue") {
                    if (!ev.repeat && (matchesKb("SubmitInput", ev, code) || (code === "Enter" && !ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey))) {
                        if (inInputEl || (!s.state.isButtonOnly && ev.target === s.stageEl)) {
                            ev.preventDefault();
                            submitCurrentInputBox();
                        }
                    }
                } else if (!inInputEl && !s.state.isButtonOnly && !ev.repeat && !ev.ctrlKey && !ev.altKey && !ev.metaKey && ev.key && ev.key.length === 1) {
                    if (s.state.pendingKind === "OneInt") {
                        if (ev.key >= "0" && ev.key <= "9") {
                            ev.preventDefault();
                            s.inputSubmittedSinceLastPrompt = true;
                            invoke("OnAppendInputTextAsync", ev.key, true);
                        }
                    } else if (s.state.pendingKind === "OneString") {
                        ev.preventDefault();
                        s.inputSubmittedSinceLastPrompt = true;
                        invoke("OnAppendInputTextAsync", ev.key, true);
                    }
                }
                return;
            }

            // Priority 6B: Modern keyboard mode (first-class InputBox vs ConsoleButton)
            if (handleKeyboardScroll(ev, code)) {
                return;
            }

            if (!ev.repeat && matchesKb("ToggleOsk", ev, code) && !s.state.isButtonOnly) {
                ev.preventDefault();
                invoke("OnOpenOskAsync");
                return;
            }

            if (!ev.repeat && matchesKb("ToggleFocusCursorMode", ev, code)) {
                ev.preventDefault();
                toggleFocusCursorMode(true);
                return;
            }

            if (s.sceneFocus === "InputBox" && !s.state.isButtonOnly) {
                if (!ev.repeat && (matchesKb("SubmitInput", ev, code) || (code === "Enter" && !ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey))) {
                    ev.preventDefault();
                    submitCurrentInputBox();
                    return;
                }
                if (!ev.repeat && code === "Escape" && !ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey) {
                    ev.preventDefault();
                    s.keyboardCancelConsumedByUi = true;
                    if (s.inputEl && s.inputEl.value.length > 0) {
                        s.inputEl.value = "";
                        invoke("OnSetInputTextAsync", "");
                    } else if (s.state.isFullscreen) {
                        invoke("OnEscapeShortcutAsync");
                    }
                    return;
                }
                if (matchesKb("NavigateUp", ev, code)) {
                    if (s.targets.length > 0) {
                        ev.preventDefault();
                        ensureFocusPointerMode();
                        const bottom = findDefaultTarget(s.targets, "Up");
                        setSceneFocus("ConsoleButton", bottom, true);
                        requestRevealScrollIfNeeded(bottom);
                    }
                    return;
                }
                if (matchesKb("NavigateDown", ev, code)) {
                    ev.preventDefault();
                    return;
                }
                // Let all printable keys, Z, X, Space, ArrowLeft, ArrowRight edit the <input> natively!
                if (!inInputEl && !ev.ctrlKey && !ev.altKey && !ev.metaKey && ev.key && ev.key.length === 1) {
                    focusInputDom();
                }
                return;
            }

            // SceneFocus === "ConsoleButton" (or "None" with targets available)
            let navDir = null;
            if (matchesKb("NavigateUp", ev, code)) navDir = "Up";
            else if (matchesKb("NavigateDown", ev, code)) navDir = "Down";
            else if (matchesKb("NavigateLeft", ev, code)) navDir = "Left";
            else if (matchesKb("NavigateRight", ev, code)) navDir = "Right";

            if (navDir) {
                ev.preventDefault();
                ensureFocusPointerMode();
                moveButtonFocusAndReveal(navDir, true);
                return;
            }

            if (!ev.repeat && matchesKb("Confirm", ev, code)) {
                ev.preventDefault();
                if (!activateCurrentTargetOrCursor(1) && !s.state.isButtonOnly && matchesKb("SubmitInput", ev, code)) {
                    submitCurrentInputBox();
                }
                return;
            }

            if (!ev.repeat && matchesKb("SubmitInput", ev, code) && !s.state.isButtonOnly) {
                ev.preventDefault();
                submitCurrentInputBox();
                return;
            }

            if (!ev.repeat && (matchesKb("CancelOrSkip", ev, code) || (code === "Escape" && !ev.ctrlKey && !ev.altKey && !ev.metaKey && !ev.shiftKey))) {
                ev.preventDefault();
                s.keyboardCancelConsumedByUi = true;
                if (!s.state.isButtonOnly) {
                    setSceneFocus("InputBox", null, true);
                } else if (code === "Escape" && s.state.isFullscreen) {
                    invoke("OnEscapeShortcutAsync");
                }
                return;
            }

            // Direct 0-9 / '-' jump from ConsoleButton to InputBox on numeric INPUT (0-9 only on ONEINPUT)
            if (!ev.repeat && isNumericInputPrompt() && !s.state.isButtonOnly) {
                const jumpChar = isNumericJumpKey(ev, code);
                const isImmediate = s.state.pendingKind === "OneInt";
                if (jumpChar !== null && (!isImmediate || (jumpChar >= "0" && jumpChar <= "9"))) {
                    ev.preventDefault();
                    setSceneFocus("InputBox", null, !isImmediate);
                    if (isImmediate) {
                        s.inputSubmittedSinceLastPrompt = true;
                        invoke("OnAppendInputTextAsync", jumpChar, true);
                    } else {
                        if (s.inputEl) {
                            s.inputEl.value = (s.inputEl.value || "") + jumpChar;
                        }
                        invoke("OnAppendInputTextAsync", jumpChar, false);
                    }
                }
            }
        }

        function handleKeyboardScroll(ev, code) {
            if (s.state.maxScrollOffsetLines <= 0) {
                return false;
            }
            const step = Math.max(1, s.config.scrollLinesPerStep || 3);
            if (matchesKb("ScrollUp", ev, code)) {
                ev.preventDefault();
                invoke("OnScrollLinesAsync", step);
                return true;
            }
            if (matchesKb("ScrollDown", ev, code)) {
                ev.preventDefault();
                invoke("OnScrollLinesAsync", -step);
                return true;
            }
            if (!ev.repeat && matchesKb("ScrollToBottom", ev, code)) {
                ev.preventDefault();
                invoke("OnScrollToBottomAsync");
                return true;
            }
            return false;
        }

        function onKeyUp(ev) {
            if (s.disposed) {
                return;
            }
            const code = getCanonicalCode(ev);
            if (!code) {
                return;
            }
            if (matchesKbCode("CancelOrSkip", code) || code === "Escape") {
                s.keyboardCancelConsumedByUi = false;
                if (s.keyboardCancelSkipHeld) {
                    s.keyboardCancelSkipHeld = false;
                    syncSkip();
                }
            }
            if (matchesKbCode("FastForwardSkip", code)) {
                if (s.keyboardFastForwardSkipHeld) {
                    s.keyboardFastForwardSkipHeld = false;
                    syncSkip();
                }
            }
        }

        const HOVER_SYNC_INTERVAL_MS = 64;

        function cancelPendingHoverTimer() {
            if (s.hoverSyncTimerId) {
                clearTimeout(s.hoverSyncTimerId);
                s.hoverSyncTimerId = 0;
            }
        }

        function sendHoverUpdateNow(lx, ly, inside) {
            const ix = inside ? Math.floor(lx) : 0;
            const iy = inside ? Math.floor(ly) : 0;
            if (inside === s.lastSentHoverInside && (!inside || (ix === s.lastSentHoverX && iy === s.lastSentHoverY))) {
                return;
            }
            s.lastSentHoverX = ix;
            s.lastSentHoverY = iy;
            s.lastSentHoverInside = inside;
            s.lastHoverSyncTs = performance.now();
            invoke("OnPointerHoverAsync", ix, iy, inside);
        }

        function scheduleHoverSync(lx, ly, inside) {
            if (s.disposed || s.paused) {
                return;
            }
            if (!inside) {
                cancelPendingHoverTimer();
                sendHoverUpdateNow(0, 0, false);
                return;
            }
            const ix = Math.floor(lx);
            const iy = Math.floor(ly);
            if (s.lastSentHoverInside && ix === s.lastSentHoverX && iy === s.lastSentHoverY) {
                return;
            }
            s.pendingHoverX = lx;
            s.pendingHoverY = ly;
            s.pendingHoverInside = true;
            const elapsed = performance.now() - s.lastHoverSyncTs;
            if (elapsed >= HOVER_SYNC_INTERVAL_MS) {
                cancelPendingHoverTimer();
                sendHoverUpdateNow(lx, ly, true);
            } else if (!s.hoverSyncTimerId) {
                s.hoverSyncTimerId = setTimeout(() => {
                    s.hoverSyncTimerId = 0;
                    if (!s.disposed && !s.paused) {
                        sendHoverUpdateNow(s.pendingHoverX, s.pendingHoverY, s.pendingHoverInside);
                    }
                }, Math.max(16, Math.ceil(HOVER_SYNC_INTERVAL_MS - elapsed)));
            }
        }

        function mapStageEventToLogical(ev) {
            if (!s.stageEl || s.state.viewportWidth <= 0 || s.state.viewportHeight <= 0) {
                return null;
            }
            const rect = s.stageEl.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) {
                return null;
            }
            const lx = ((ev.clientX - rect.left) / rect.width) * s.state.viewportWidth;
            const ly = ((ev.clientY - rect.top) / rect.height) * s.state.viewportHeight;
            if (lx < 0 || lx >= s.state.viewportWidth || ly < 0 || ly >= s.state.viewportHeight) {
                return null;
            }
            return { lx, ly };
        }

        function onStageMouseMove(ev) {
            if (s.disposed || !s.stageEl || s.state.viewportWidth <= 0 || s.state.viewportHeight <= 0) {
                return;
            }
            const pos = mapStageEventToLogical(ev);
            if (!pos) {
                return;
            }
            const { lx, ly } = pos;
            s.cursorX = lx;
            s.cursorY = ly;
            s.cursorInitialized = true;
            setLastDevice("KeyboardMouse");
            scheduleHoverSync(lx, ly, true);

            if (!s.state.oskOpen && isValueInputPrompt() && s.pointerMode === "Focus" && s.targets.length > 0) {
                const nearest = findNearestToPoint(s.targets, lx, ly);
                if (nearest && isTargetVisible(nearest) && rectContains(nearest, lx, ly)) {
                    if (!targetMatches(nearest, s.focusedTarget)) {
                        s.focusedTarget = nearest;
                        s.focusedTargetKey = nearest.key || null;
                        if (s.sceneFocus === "ConsoleButton") {
                            s.lastValueFocusedTarget = nearest;
                            updateOverlays();
                        }
                    }
                }
            }
        }

        function onStageMouseLeave() {
            if (!s.disposed) {
                scheduleHoverSync(0, 0, false);
            }
        }

        function onStageMouseDown(ev) {
            if (s.disposed) {
                return;
            }
            setLastDevice("KeyboardMouse");
            if (ev.button === 2) {
                if (s.state.oskOpen) {
                    ev.preventDefault();
                    ev.stopPropagation();
                    s.suppressNextContextMenu = true;
                    s.state.oskOpen = false;
                    updateOverlays();
                    invoke("OnCloseOskAsync", false);
                    return;
                }
                if (isDirectMousePrompt() && !s.paused && !isCapturingBinding) {
                    const pos = mapStageEventToLogical(ev);
                    if (pos) {
                        ev.preventDefault();
                        s.suppressNextContextMenu = true;
                        s.inputSubmittedSinceLastPrompt = true;
                        invoke("OnClickLogicalPointAsync", pos.lx, pos.ly, 0x200000);
                        return;
                    }
                }
                if (isWaitOrRunningState() && !s.paused && !isCapturingBinding) {
                    ev.preventDefault();
                    s.suppressNextContextMenu = true;
                    s.mouseRightSkipHeld = true;
                    syncSkip();
                }
            } else if (ev.button === 1) {
                if (isDirectMousePrompt() && !s.paused && !isCapturingBinding) {
                    const pos = mapStageEventToLogical(ev);
                    if (pos) {
                        ev.preventDefault();
                        s.inputSubmittedSinceLastPrompt = true;
                        invoke("OnClickLogicalPointAsync", pos.lx, pos.ly, 0x400000);
                    }
                }
            } else if (ev.button === 3 || ev.button === 4) {
                if (s.state.engineStatus === "WaitingInput" && s.state.pendingKind === "MouseClick" && !s.paused && !isCapturingBinding) {
                    const pos = mapStageEventToLogical(ev);
                    if (pos) {
                        ev.preventDefault();
                        s.inputSubmittedSinceLastPrompt = true;
                        invoke("OnClickLogicalPointAsync", pos.lx, pos.ly, ev.button === 3 ? 0x800000 : 0x1000000);
                    }
                }
            }
        }

        function onWindowMouseUp(ev) {
            if (s.disposed) {
                return;
            }
            if (ev.button === 2 && s.mouseRightSkipHeld) {
                s.mouseRightSkipHeld = false;
                syncSkip();
            }
        }

        function onStageContextMenu(ev) {
            if (s.disposed) {
                return;
            }
            if (s.suppressNextContextMenu) {
                s.suppressNextContextMenu = false;
                ev.preventDefault();
                return;
            }
            if (s.state.oskOpen || isDirectMousePrompt() || isWaitOrRunningState() || s.mouseRightSkipHeld) {
                ev.preventDefault();
            }
        }

        function onTouchStart() {
            if (!s.disposed) {
                setLastDevice("Touch");
            }
        }

        function onFocusLost() {
            if (s.disposed) {
                return;
            }
            s.suppressNextContextMenu = false;
            s.keyboardCancelConsumedByUi = false;
            s.gamepadCancelConsumedByUi = false;
            s.gamepadChordModifiersConsumed = 0;
            s.gamepadChordButtonsConsumed = 0;
            s.prevGamepadMask = 0;
            resetRightStickScroll();
            s.dpadRepeater.reset();
            s.scrollRepeater.reset();
            syncSkip(true);
        }

        function onVisibilityChange() {
            if (document.hidden) {
                onFocusLost();
            }
        }

        // ---- Gamepad 60fps loop (ONLY runs while >=1 gamepad connected & enabled!) ----
        function dispatchGamepadScroll(mask, unconsumedMask, availablePressed, rightY, deltaMs) {
            if (s.state.maxScrollOffsetLines <= 0) {
                s.scrollRepeater.reset();
                resetRightStickScroll();
                return;
            }
            const step = Math.max(1, s.config.scrollLinesPerStep || 3);
            if (!hasAnyActiveChordModifier(mask)) {
                if (findGpJustPressed("ScrollToBottom", unconsumedMask, availablePressed, false, false)) {
                    resetRightStickScroll();
                    invoke("OnScrollToBottomAsync");
                    return;
                }
                const upHeld = isGpHeld("ScrollUp", unconsumedMask, false, true);
                const downHeld = isGpHeld("ScrollDown", unconsumedMask, false, true);
                if (s.scrollRepeater.update(0, upHeld && !downHeld, deltaMs)) {
                    invoke("OnScrollLinesAsync", step);
                } else if (s.scrollRepeater.update(1, downHeld && !upHeld, deltaMs)) {
                    invoke("OnScrollLinesAsync", -step);
                }
            } else {
                s.scrollRepeater.reset();
            }

            const whole = stepRightStickScroll(s, rightY, deltaMs);
            if (whole !== 0) {
                invoke("OnScrollLinesAsync", whole);
            }
        }

        function checkToggleOskTrigger(mask, pressedMask, releasedMask) {
            const list = s.config.gamepad && s.config.gamepad.ToggleOsk;
            if (!Array.isArray(list)) {
                return false;
            }
            for (let i = 0; i < list.length; i++) {
                const b = list[i];
                if (!b || typeof b.button !== "number") continue;
                const hasMod = typeof b.modifier === "number";
                const btnBit = 1 << b.button;
                if (hasMod) {
                    const modBit = 1 << b.modifier;
                    if ((mask & modBit) !== 0 && (pressedMask & btnBit) !== 0) {
                        s.gamepadChordModifiersConsumed |= modBit;
                        s.gamepadChordButtonsConsumed |= btnBit;
                        return true;
                    }
                } else if ((s.chordModifierMask & btnBit) !== 0) {
                    // Release-edge trigger so Select+<btn> chord never toggles OSK!
                    if ((releasedMask & btnBit) !== 0 && (s.gamepadChordModifiersConsumed & btnBit) === 0) {
                        return true;
                    }
                } else if ((pressedMask & btnBit) !== 0) {
                    return true;
                }
            }
            return false;
        }

        function pollGamepadFrame(nowTs) {
            s.rafId = 0;
            if (s.disposed || !s.config.gamepadEnabled) {
                return;
            }

            const snap = readPrimaryGamepadSnapshot();
            if (!snap.connected) {
                onFocusLost();
                return; // STOP rAF loop cleanly when 0 gamepads remain!
            }

            const deltaMs = s.lastRafTs > 0
                ? Math.max(0, Math.min(MAX_DELTA_MS, nowTs - s.lastRafTs))
                : (1000 / 60);
            s.lastRafTs = nowTs;

            const mask = snap.mask;
            const prev = s.prevGamepadMask;
            const pressedMask = mask & ~prev;
            const releasedMask = prev & ~mask;
            s.prevGamepadMask = mask;

            // Keep consumed bitmasks active strictly while those physical buttons stay held!
            const prevModsConsumed = s.gamepadChordModifiersConsumed;
            s.gamepadChordModifiersConsumed &= mask;
            s.gamepadChordButtonsConsumed &= mask;

            if (s.paused || isCapturingBinding || isAnyModalDialogOpen() || document.hidden) {
                s.dpadRepeater.reset();
                s.scrollRepeater.reset();
                resetRightStickScroll();
                syncSkip(true);
                scheduleRaf();
                return;
            }

            const leftStick = applyRadialDeadzone(snap.lx, snap.ly, s.config.analogDeadzone);
            // Single quadratic 1D deadzone on axes[3] (no double-squaring, no horizontal X drift leak).
            const rightY = applyAxisDeadzone(snap.ry, s.config.analogDeadzone, true);
            if (pressedMask !== 0 || leftStick.magnitude > 0 || rightY !== 0) {
                setLastDevice("Gamepad");
            }

            // Clear gamepadCancelConsumedByUi once CancelOrSkip button is released
            if (!isGpHeld("CancelOrSkip", mask, true, true)) {
                s.gamepadCancelConsumedByUi = false;
            }

            // 1. Check 2-button modifier chords first (global hotkeys)
            let chordFiredThisFrame = false;
            const allGlobal = ["Undo", ...GLOBAL_NON_UNDO_ACTIONS];
            for (let i = 0; i < allGlobal.length; i++) {
                const act = allGlobal[i];
                const hit = findGpJustPressed(act, mask, pressedMask, true, true);
                if (hit) {
                    s.gamepadChordModifiersConsumed |= (1 << hit.modifier);
                    s.gamepadChordButtonsConsumed |= (1 << hit.button);
                    chordFiredThisFrame = true;
                    fireGlobalAction(act);
                }
            }

            // 2. Check ToggleOsk (with release-edge support using prevModsConsumed before mask clear!)
            let toggleOskTriggered = false;
            {
                const savedMods = s.gamepadChordModifiersConsumed;
                s.gamepadChordModifiersConsumed = prevModsConsumed;
                toggleOskTriggered = checkToggleOskTrigger(mask, pressedMask, releasedMask);
                s.gamepadChordModifiersConsumed = (savedMods | (s.gamepadChordModifiersConsumed & mask)) & mask;
            }

            const unconsumedMask = mask & ~s.gamepadChordButtonsConsumed;
            const availablePressed = pressedMask & ~s.gamepadChordButtonsConsumed;

            // 3. Bare global non-Undo hotkeys when no chord modifier is held
            if (!chordFiredThisFrame && !hasAnyActiveChordModifier(mask)) {
                for (let i = 0; i < GLOBAL_NON_UNDO_ACTIONS.length; i++) {
                    const act = GLOBAL_NON_UNDO_ACTIONS[i];
                    if (findGpJustPressed(act, unconsumedMask, availablePressed, false, false)) {
                        fireGlobalAction(act);
                    }
                }
            }

            // 4. OSK open branch
            if (s.state.oskOpen) {
                s.gamepadCancelSkipHeld = false;
                s.gamepadFastForwardSkipHeld = false;
                s.scrollRepeater.reset();
                resetRightStickScroll();
                syncSkip();

                if (toggleOskTriggered) {
                    invoke("OnOskCommandAsync", "close", "");
                    scheduleRaf();
                    return;
                }

                const suppressNav = hasAnyActiveChordModifier(mask);
                const up = !suppressNav && (isGpHeld("NavigateUp", unconsumedMask, false, true) || (unconsumedMask & (1 << GAMEPAD_DPAD_UP)) !== 0);
                const down = !suppressNav && (isGpHeld("NavigateDown", unconsumedMask, false, true) || (unconsumedMask & (1 << GAMEPAD_DPAD_DOWN)) !== 0);
                const left = !suppressNav && (isGpHeld("NavigateLeft", unconsumedMask, false, true) || (unconsumedMask & (1 << GAMEPAD_DPAD_LEFT)) !== 0);
                const right = !suppressNav && (isGpHeld("NavigateRight", unconsumedMask, false, true) || (unconsumedMask & (1 << GAMEPAD_DPAD_RIGHT)) !== 0);

                if (s.dpadRepeater.update(0, up && !down, deltaMs)) invoke("OnOskCommandAsync", "move", "up");
                else if (s.dpadRepeater.update(1, down && !up, deltaMs)) invoke("OnOskCommandAsync", "move", "down");
                if (s.dpadRepeater.update(2, left && !right, deltaMs)) invoke("OnOskCommandAsync", "move", "left");
                else if (s.dpadRepeater.update(3, right && !left, deltaMs)) invoke("OnOskCommandAsync", "move", "right");

                if (!suppressNav) {
                    if (findGpJustPressed("Confirm", unconsumedMask, availablePressed, false, false)) {
                        invoke("OnOskCommandAsync", "activate", "");
                    } else if (findGpJustPressed("CancelOrSkip", unconsumedMask, availablePressed, false, false)) {
                        s.gamepadCancelConsumedByUi = true;
                        invoke("OnOskCommandAsync", "cancel", "");
                    } else if ((availablePressed & (1 << GAMEPAD_WEST_BTN)) !== 0) {
                        invoke("OnOskCommandAsync", "backspace", "");
                    } else if ((availablePressed & (1 << GAMEPAD_L1_BTN)) !== 0) {
                        invoke("OnOskCommandAsync", "prevPage", "");
                    } else if ((availablePressed & (1 << GAMEPAD_R1_BTN)) !== 0) {
                        invoke("OnOskCommandAsync", "nextPage", "");
                    } else if (findGpJustPressed("SubmitInput", unconsumedMask, availablePressed, false, false)) {
                        s.inputSubmittedSinceLastPrompt = true;
                        invoke("OnOskCommandAsync", "submit", "");
                    }
                }

                scheduleRaf();
                return;
            }

            // 5. Wait / Running / Yielded states
            if (isWaitOrRunningState()) {
                s.dpadRepeater.reset();

                // Allow virtual cursor positioning on MouseClick prompts
                if (s.state.pendingKind === "MouseClick" && leftStick.magnitude > 0) {
                    const spd = s.config.virtualCursorSpeed || 650;
                    s.cursorX = Math.max(0, Math.min(Math.max(1, s.state.viewportWidth) - 1, s.cursorX + leftStick.x * spd * (deltaMs / 1000)));
                    s.cursorY = Math.max(0, Math.min(Math.max(1, s.state.viewportHeight) - 1, s.cursorY + leftStick.y * spd * (deltaMs / 1000)));
                    setPointerMode("VirtualCursor");
                    updateOverlays();
                }

                const suppressBare = hasAnyActiveChordModifier(mask);
                if (!suppressBare && findGpJustPressed("Confirm", unconsumedMask, availablePressed, false, false)) {
                    if (s.state.pendingKind === "MouseClick") {
                        invoke("OnClickLogicalPointAsync", Math.round(s.cursorX), Math.round(s.cursorY), 1);
                    } else if (s.state.pendingKind === "AnyKey" ||
                        (s.state.pendingKind === "TimedWait" && s.state.canSkipWithMessageSkip)) {
                        invoke("OnAdvanceWaitAsync", "");
                    }
                }

                if (!suppressBare && findGpJustPressed("Undo", unconsumedMask, availablePressed, false, false)) {
                    fireGlobalAction("Undo");
                }

                s.gamepadFastForwardSkipHeld = !suppressBare && isGpHeld("FastForwardSkip", unconsumedMask, false, true);
                s.gamepadCancelSkipHeld = !suppressBare
                    && s.config.bButton === "RightClick"
                    && !s.gamepadCancelConsumedByUi
                    && isGpHeld("CancelOrSkip", unconsumedMask, false, true);
                syncSkip();

                dispatchGamepadScroll(mask, unconsumedMask, availablePressed, rightY, deltaMs);
                scheduleRaf();
                return;
            }

            // Clear wait skip outside wait state
            if (s.gamepadFastForwardSkipHeld || s.gamepadCancelSkipHeld) {
                s.gamepadFastForwardSkipHeld = false;
                s.gamepadCancelSkipHeld = false;
                syncSkip();
            }

            if (!isValueInputPrompt()) {
                s.dpadRepeater.reset();
                dispatchGamepadScroll(mask, unconsumedMask, availablePressed, rightY, deltaMs);
                scheduleRaf();
                return;
            }

            // 6. Value input state (works identically in BOTH Legacy and Modern keyboard modes!)
            if (toggleOskTriggered && !s.state.isButtonOnly) {
                invoke("OnOpenOskAsync");
                scheduleRaf();
                return;
            }

            // Left stick moves CSS virtual cursor locally at 60fps (ZERO SignalR traffic!)
            if (leftStick.magnitude > 0) {
                const spd = s.config.virtualCursorSpeed || 650;
                s.cursorX = Math.max(0, Math.min(Math.max(1, s.state.viewportWidth) - 1, s.cursorX + leftStick.x * spd * (deltaMs / 1000)));
                s.cursorY = Math.max(0, Math.min(Math.max(1, s.state.viewportHeight) - 1, s.cursorY + leftStick.y * spd * (deltaMs / 1000)));
                setPointerMode("VirtualCursor");
                updateOverlays();
            }

            const suppressBare = hasAnyActiveChordModifier(mask);
            if (!suppressBare && findGpJustPressed("ToggleFocusCursorMode", unconsumedMask, availablePressed, false, false)) {
                toggleFocusCursorMode(s.config.keyboardMode === "Modern");
            }

            dispatchGamepadScroll(mask, unconsumedMask, availablePressed, rightY, deltaMs);

            if (suppressBare) {
                s.dpadRepeater.reset();
                scheduleRaf();
                return;
            }

            if (findGpJustPressed("SubmitInput", unconsumedMask, availablePressed, false, false) && !s.state.isButtonOnly) {
                submitCurrentInputBox();
                scheduleRaf();
                return;
            }

            const upHeld = isGpHeld("NavigateUp", unconsumedMask, false, true);
            const downHeld = isGpHeld("NavigateDown", unconsumedMask, false, true);
            const leftHeld = isGpHeld("NavigateLeft", unconsumedMask, false, true);
            const rightHeld = isGpHeld("NavigateRight", unconsumedMask, false, true);

            if (s.sceneFocus === "InputBox" && !s.state.isButtonOnly) {
                if (s.dpadRepeater.update(0, upHeld && !downHeld, deltaMs)) {
                    if (s.targets.length > 0) {
                        ensureFocusPointerMode();
                        const bottom = findDefaultTarget(s.targets, "Up");
                        setSceneFocus("ConsoleButton", bottom, s.config.keyboardMode === "Modern");
                        requestRevealScrollIfNeeded(bottom);
                    }
                } else {
                    s.dpadRepeater.update(1, downHeld && !upHeld, deltaMs);
                    s.dpadRepeater.update(2, leftHeld && !rightHeld, deltaMs);
                    s.dpadRepeater.update(3, rightHeld && !leftHeld, deltaMs);
                }

                if (findGpJustPressed("Confirm", unconsumedMask, availablePressed, false, false)) {
                    if (s.pointerMode === "VirtualCursor") {
                        activateCurrentTargetOrCursor(1);
                    } else {
                        invoke("OnOpenOskAsync");
                    }
                } else if (findGpJustPressed("CancelOrSkip", unconsumedMask, availablePressed, false, false)) {
                    // Frozen Decision #5: Gamepad B in InputBox = backspace 1 character!
                    s.gamepadCancelConsumedByUi = true;
                    invoke("OnBackspaceInputAsync");
                } else if (findGpJustPressed("Undo", unconsumedMask, availablePressed, false, false)) {
                    const buf = s.inputEl ? (s.inputEl.value || "") : "";
                    if (buf.length === 0) {
                        fireGlobalAction("Undo");
                    }
                }
            } else {
                // ConsoleButton (or None with targets)
                let movedDir = null;
                if (s.dpadRepeater.update(0, upHeld && !downHeld, deltaMs)) movedDir = "Up";
                else if (s.dpadRepeater.update(1, downHeld && !upHeld, deltaMs)) movedDir = "Down";
                else if (s.dpadRepeater.update(2, leftHeld && !rightHeld, deltaMs)) movedDir = "Left";
                else if (s.dpadRepeater.update(3, rightHeld && !leftHeld, deltaMs)) movedDir = "Right";

                if (movedDir && s.targets.length > 0) {
                    ensureFocusPointerMode();
                    moveButtonFocusAndReveal(movedDir, s.config.keyboardMode === "Modern");
                }

                if (findGpJustPressed("Confirm", unconsumedMask, availablePressed, false, false)) {
                    activateCurrentTargetOrCursor(1);
                } else if (findGpJustPressed("CancelOrSkip", unconsumedMask, availablePressed, false, false)) {
                    s.gamepadCancelConsumedByUi = true;
                    if (!s.state.isButtonOnly) {
                        setSceneFocus("InputBox", null, s.config.keyboardMode === "Modern");
                    } else if (s.config.bButton === "Undo") {
                        fireGlobalAction("Undo");
                    } else if (s.config.bButton === "RightClick") {
                        activateCurrentTargetOrCursor(2);
                    }
                } else if (findGpJustPressed("Undo", unconsumedMask, availablePressed, false, false)) {
                    fireGlobalAction("Undo");
                }
            }

            scheduleRaf();
        }

        function scheduleRaf() {
            if (!s.disposed && s.config.gamepadEnabled && !s.rafId) {
                s.rafId = requestAnimationFrame(pollGamepadFrame);
            }
        }

        function stopRaf() {
            if (s.rafId) {
                cancelAnimationFrame(s.rafId);
                s.rafId = 0;
            }
            s.lastRafTs = 0;
        }

        function onGamepadConnected() {
            if (!s.disposed && s.config.gamepadEnabled) {
                scheduleRaf();
            }
        }

        function onGamepadDisconnected() {
            if (s.disposed) {
                return;
            }
            if (countConnectedGamepads() === 0) {
                stopRaf();
                onFocusLost();
            }
        }

        function bindStageListeners(el) {
            if (!el) return null;
            el.addEventListener("mousemove", onStageMouseMove, { passive: true });
            el.addEventListener("mouseleave", onStageMouseLeave, { passive: true });
            el.addEventListener("mousedown", onStageMouseDown);
            el.addEventListener("contextmenu", onStageContextMenu);
            el.addEventListener("touchstart", onTouchStart, { passive: true });
            return () => {
                el.removeEventListener("mousemove", onStageMouseMove);
                el.removeEventListener("mouseleave", onStageMouseLeave);
                el.removeEventListener("mousedown", onStageMouseDown);
                el.removeEventListener("contextmenu", onStageContextMenu);
                el.removeEventListener("touchstart", onTouchStart);
            };
        }

        let unbindStage = bindStageListeners(s.stageEl);

        window.addEventListener("keydown", onKeyDown, true);
        window.addEventListener("keyup", onKeyUp, true);
        window.addEventListener("mouseup", onWindowMouseUp, true);
        window.addEventListener("blur", onFocusLost);
        window.addEventListener("pagehide", onFocusLost);
        window.addEventListener("beforeunload", onFocusLost);
        document.addEventListener("visibilitychange", onVisibilityChange);
        window.addEventListener("gamepadconnected", onGamepadConnected);
        window.addEventListener("gamepaddisconnected", onGamepadDisconnected);

        s.rebindElements = (nextStage, nextRing, nextCursor, nextInput) => {
            if (nextStage !== s.stageEl) {
                if (unbindStage) unbindStage();
                s.stageEl = nextStage || null;
                unbindStage = bindStageListeners(s.stageEl);
            }
            s.focusRingEl = nextRing || null;
            s.cursorEl = nextCursor || null;
            s.inputEl = nextInput || null;
            updateOverlays();
        };

        s.applyConfig = (nextCfg) => {
            s.config = Object.assign(createDefaultConfig(), nextCfg || {});
            s.chordModifierMask = buildChordModifierMask(s.config.gamepad);
            if (!s.config.gamepadEnabled) {
                stopRaf();
                resetRightStickScroll();
                s.gamepadFastForwardSkipHeld = false;
                s.gamepadCancelSkipHeld = false;
                syncSkip();
            } else if (countConnectedGamepads() > 0) {
                scheduleRaf();
            }
            if (s.config.pointerMode === "Focus" || s.config.pointerMode === "VirtualCursor") {
                s.pointerMode = s.config.pointerMode;
            }
            updateOverlays();
            emitBadgeIfChanged();
        };

        s.syncPromptState = syncPromptState;
        s.setPaused = (paused) => {
            s.paused = !!paused;
            if (s.paused) {
                onFocusLost();
            }
        };
        s.clearSkipImmediate = () => {
            onFocusLost();
        };
        s.notifyInputBoxClicked = () => {
            if (!s.state.isButtonOnly && isValueInputPrompt()) {
                setSceneFocus("InputBox", null, true);
            }
        };
        s.handleHostBackButton = () => {
            if (s.disposed || s.paused || isCapturingBinding) {
                return false;
            }
            if (s.state.oskOpen) {
                invoke("OnOskCommandAsync", "cancel", "");
                return true;
            }
            if (isValueInputPrompt() && !s.state.isButtonOnly) {
                if (s.sceneFocus === "ConsoleButton") {
                    setSceneFocus("InputBox", null, true);
                } else {
                    invoke("OnBackspaceInputAsync");
                }
                return true;
            }
            if (s.state.isFullscreen) {
                invoke("OnEscapeShortcutAsync");
                return true;
            }
            return true;
        };
        s.cleanup = () => {
            stopRaf();
            cancelPendingHoverTimer();
            s.suppressNextContextMenu = false;
            if (s.lastEmittedSkip) {
                s.lastEmittedSkip = false;
                invoke("OnSetMessageSkipAsync", false);
            }
            s.disposed = true;
            if (unbindStage) {
                unbindStage();
                unbindStage = null;
            }
            window.removeEventListener("keydown", onKeyDown, true);
            window.removeEventListener("keyup", onKeyUp, true);
            window.removeEventListener("mouseup", onWindowMouseUp, true);
            window.removeEventListener("blur", onFocusLost);
            window.removeEventListener("pagehide", onFocusLost);
            window.removeEventListener("beforeunload", onFocusLost);
            document.removeEventListener("visibilitychange", onVisibilityChange);
            window.removeEventListener("gamepadconnected", onGamepadConnected);
            window.removeEventListener("gamepaddisconnected", onGamepadDisconnected);
        };

        session = s;

        // Zero idle rAF: start loop ONLY if a gamepad is ALREADY connected!
        if (s.config.gamepadEnabled && countConnectedGamepads() > 0) {
            scheduleRaf();
        }
        updateOverlays();
    }

    function detachSession() {
        if (session) {
            const cur = session;
            session = null;
            cur.cleanup();
        }
    }

    // =========================================================================
    // 5. Public window.hyperaInput API
    // =========================================================================
    window.hyperaInput = {
        nav: navApi,

        attach(dotNetRef, stageEl, focusRingEl, cursorEl, inputEl, config) {
            attachSession(dotNetRef, stageEl, focusRingEl, cursorEl, inputEl, config);
        },

        detach() {
            detachSession();
        },

        rebindElements(stageEl, focusRingEl, cursorEl, inputEl) {
            if (session) {
                session.rebindElements(stageEl, focusRingEl, cursorEl, inputEl);
            }
        },

        updateConfig(config) {
            if (session) {
                session.applyConfig(config);
            }
        },

        updateState(state, targets) {
            if (session) {
                session.syncPromptState(state, targets);
            }
        },

        setPaused(paused) {
            if (session) {
                session.setPaused(!!paused);
            }
        },

        notifyInputBoxClicked() {
            if (session) {
                session.notifyInputBoxClicked();
            }
        },

        setInputValue(value) {
            if (session && session.inputEl) {
                session.inputEl.value = value || "";
            }
        },

        onHostBackButton() {
            return session ? session.handleHostBackButton() : false;
        },

        isRafRunning() {
            return !!(session && session.rafId);
        },

        getConnectedGamepadCount() {
            return countConnectedGamepads();
        },

        subscribeGamepadCount(dotNetRef, methodName) {
            if (!dotNetRef || !methodName) {
                return 0;
            }
            const id = nextGpSubId++;
            gpCountSubscribers.set(id, { dotNetRef, method: methodName });
            ensureGpCountListeners();
            return id;
        },

        unsubscribeGamepadCount(id) {
            gpCountSubscribers.delete(id);
            maybeRemoveGpCountListeners();
        },

        startKeyCapture(dotNetRef, callbackMethod) {
            stopCaptureCore();
            if (!dotNetRef || !callbackMethod) {
                return;
            }
            isCapturingBinding = true;
            if (session) {
                session.clearSkipImmediate();
            }

            const onCaptureKeyDown = (ev) => {
                if (isImeComposing(ev)) {
                    return;
                }
                const code = getCanonicalCode(ev);
                if (!code || MODIFIER_ONLY_CODES.has(code)) {
                    ev.preventDefault();
                    ev.stopPropagation();
                    return;
                }
                ev.preventDefault();
                ev.stopPropagation();
                stopCaptureCore();
                dotNetRef.invokeMethodAsync(callbackMethod, {
                    code,
                    ctrl: !!ev.ctrlKey,
                    alt: !!ev.altKey,
                    shift: !!ev.shiftKey,
                    meta: !!ev.metaKey
                }).catch(() => {});
            };

            window.addEventListener("keydown", onCaptureKeyDown, true);
            activeCaptureCleanup = () => {
                window.removeEventListener("keydown", onCaptureKeyDown, true);
            };
        },

        startGamepadCapture(dotNetRef, callbackMethod) {
            stopCaptureCore();
            if (!dotNetRef || !callbackMethod) {
                return;
            }
            isCapturingBinding = true;
            if (session) {
                session.clearSkipImmediate();
            }

            let initialMask = readPrimaryGamepadSnapshot().mask;
            let firstButton = -1;
            let rafId = 0;
            let stopped = false;

            const finish = (button, modifier) => {
                if (stopped) return;
                stopCaptureCore();
                dotNetRef.invokeMethodAsync(callbackMethod, {
                    button,
                    modifier: typeof modifier === "number" ? modifier : null
                }).catch(() => {});
            };

            const tick = () => {
                rafId = 0;
                if (stopped) return;
                const mask = readPrimaryGamepadSnapshot().mask;
                // Wait for buttons that were already held when capture started to release.
                initialMask &= mask;
                const activeMask = mask & ~initialMask;

                if (firstButton < 0) {
                    if (activeMask !== 0) {
                        for (let i = 0; i < 16; i++) {
                            if ((activeMask & (1 << i)) !== 0) {
                                firstButton = i;
                                break;
                            }
                        }
                    }
                } else {
                    const firstBit = 1 << firstButton;
                    const secondMask = activeMask & ~firstBit;
                    if (secondMask !== 0) {
                        // Two-button chord captured (first held = modifier, second pressed = button)!
                        for (let i = 0; i < 16; i++) {
                            if ((secondMask & (1 << i)) !== 0) {
                                finish(i, firstButton);
                                return;
                            }
                        }
                    } else if ((activeMask & firstBit) === 0) {
                        // Released single button without pressing a second -> single binding!
                        finish(firstButton, null);
                        return;
                    }
                }

                rafId = requestAnimationFrame(tick);
            };

            rafId = requestAnimationFrame(tick);
            activeCaptureCleanup = () => {
                stopped = true;
                if (rafId) {
                    cancelAnimationFrame(rafId);
                    rafId = 0;
                }
            };
        },

        stopCapture() {
            stopCaptureCore();
        },

        downloadTextFile(fileName, content, mimeType) {
            const blob = new Blob([content || ""], { type: mimeType || "application/json;charset=utf-8" });
            const url = URL.createObjectURL(blob);
            try {
                const a = document.createElement("a");
                a.href = url;
                a.download = fileName || "hypera-input-preferences.json";
                a.style.display = "none";
                document.body.appendChild(a);
                a.click();
                document.body.removeChild(a);
            } finally {
                setTimeout(() => URL.revokeObjectURL(url), 5000);
            }
        }
    };
})(typeof globalThis !== "undefined" ? globalThis : (typeof window !== "undefined" ? window : this));
