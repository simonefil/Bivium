// Bivium modeless windows - Keys handled by a window before the Commander keyboard
import { isBlockingModalOpen, isFileSurfaceFocused, isTopVisibleFloatingWindow } from './interop.js';

const registrations = new Map();

/**
 * Unmodified keys pressed with focus inside the window reach the window and not the Commander keyboard.
 * The capture listener on window runs before the Commander listener registered on document and before native controls.
 * @param {string} windowId - DOM id of the window.
 * @param {object} dotNetRef - DotNetObjectReference of the component.
 * @param {Array<{key: string, method: string, arguments: Array, whileActive: boolean}>} bindings - Keys and .NET methods that handle them.
 */
export function registerWindowKeys(windowId, dotNetRef, bindings) {
    disposeWindowKeys(windowId);
    const controller = new AbortController();
    window.addEventListener('keydown', function (event) {
        const binding = bindings.find(item => item.key === event.key);
        if (!binding || event.ctrlKey || event.altKey || event.shiftKey || event.metaKey || event.isComposing) return;
        const win = document.getElementById(windowId);
        const active = document.activeElement;
        if (!win?.classList.contains('visible') || !active) return;
        if (!win.contains(active) && !(binding.whileActive && isTopVisibleFloatingWindow(windowId) && isFileSurfaceFocused())) return;
        if (isBlockingModalOpen() || globalThis[Symbol.for('bivium.desktopPublications')]?.freeze) return;
        // An open dropdown consumes Escape to close its own popup
        if (active.closest('[role="combobox"][aria-expanded="true"]')) return;
        // The arrows move a focused slider
        if (event.key.startsWith('Arrow') && active.matches('input[type="range"]')) return;
        // The browser leaves fullscreen with Escape
        if (event.key === 'Escape' && document.fullscreenElement) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        dotNetRef.invokeMethodAsync(binding.method, ...(binding.arguments ?? [])).catch(function () { });
    }, { capture: true, signal: controller.signal });
    registrations.set(windowId, controller);
}

/**
 * Removes the key listener of the window.
 * @param {string} windowId - DOM id of the window.
 */
export function disposeWindowKeys(windowId) {
    registrations.get(windowId)?.abort();
    registrations.delete(windowId);
}
