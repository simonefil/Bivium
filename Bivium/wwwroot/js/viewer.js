// Bivium media viewer - The media element lives here, outside the Blazor render tree
import { mountPlayer } from './viewer-player.js';

const MAX_SCALE = 8;
const SWIPE_DISTANCE = 50;
const DOUBLE_TAP_DELAY = 300;
const DOUBLE_TAP_DISTANCE = 30;
// Height of the native video controls: horizontal drags there move the timeline
const VIDEO_CONTROLS_HEIGHT = 96;

let current = null;

/**
 * Replaces the shown file. Every listener belongs to the file, so late events of the previous one are never delivered.
 * @param {string} stageId - DOM id of the element that receives the media.
 * @param {string} url - Media URL, or null when the file is not there anymore.
 * @param {string} name - File name, used as alternative text.
 * @param {boolean} video - True for a video.
 * @param {object} dotNetRef - DotNetObjectReference of the component.
 * @param {{url: string, duration: number}} converted - Stream that replaces a video whose audio is converted by the server, or null.
 */
export function showMedia(stageId, url, name, video, dotNetRef, converted = null) {
    releaseMedia();
    const stage = document.getElementById(stageId);
    if (!stage) return;

    // The arrow used to reach the first or the last file is now disabled and would hold a dead focus
    if (document.activeElement?.matches('.viewer-nav:disabled')) stage.focus({ preventScroll: true });
    if (!url) {
        stage.dataset.state = 'unavailable';
        return;
    }

    const controller = new AbortController();
    const media = document.createElement(video ? 'video' : 'img');
    const item = { stage, media, video, controller, view: null };
    current = item;
    stage.dataset.state = 'loading';
    media.className = 'viewer-media';
    if (video) {
        // A converted stream has its own controls
        media.controls = !converted;
        media.playsInline = true;
        media.setAttribute('aria-label', name);
    } else {
        media.alt = name;
        media.draggable = false;
    }

    const options = { signal: controller.signal };
    let player = null;
    media.addEventListener('error', () => { if (!player?.recover()) failMedia(stage); }, options);
    media.addEventListener(video ? 'loadedmetadata' : 'load', function () {
        // A container whose video track cannot be decoded still loads with its audio
        if (video && media.videoWidth === 0) {
            failMedia(stage);
            return;
        }
        if (!video) mountImageView(item, options);
        stage.dataset.state = 'ready';
    }, options);
    mountGestures(item, dotNetRef, options);
    stage.append(media);
    stage.toggleAttribute('data-converted', converted !== null);
    if (converted) {
        player = mountPlayer(media, converted, dotNetRef, controller.signal);
        return;
    }
    media.src = url;
    // The browser may refuse audible autoplay: the video stays paused with its controls
    if (video) media.play().catch(function () { });
}

/** Pauses the video of a hidden window. */
export function pauseMedia() {
    if (current?.video) current.media.pause();
}

/** Stops playback and network load, then empties the stage. */
export function releaseMedia() {
    if (current) {
        const { stage, media, video, controller } = current;
        current = null;
        controller.abort();
        if (video) media.pause();
        media.removeAttribute('src');
        if (video) media.load();
        media.remove();
        stage.classList.remove('viewer-pannable');
        stage.removeAttribute('data-converted');
    }
}

/** Drops a media that the browser cannot show and leaves the message in its place. */
function failMedia(stage) {
    releaseMedia();
    stage.dataset.state = 'unavailable';
}

/**
 * Fits the image to the stage and keeps it fitted, or inside the edges, when the window is resized.
 * @param {object} item - Current media.
 * @param {object} options - Listener options bound to the file.
 */
function mountImageView(item, options) {
    const { stage, media } = item;
    const view = {
        // An SVG without its own size fills the stage
        width: media.naturalWidth || stage.clientWidth,
        height: media.naturalHeight || stage.clientHeight,
        scale: 1, x: 0, y: 0, fitted: true
    };
    item.view = view;
    applyScale(item, 0);
    const observer = new ResizeObserver(function () {
        // A hidden window has no size: the view is kept as it was
        if (stage.clientWidth > 0) applyScale(item, view.fitted ? 0 : view.scale);
    });
    observer.observe(stage);
    options.signal.addEventListener('abort', () => { observer.disconnect(); });
    stage.addEventListener('wheel', function (event) {
        event.preventDefault();
        const pixels = event.deltaY * (event.deltaMode === WheelEvent.DOM_DELTA_LINE ? 16 : 1);
        // The trackpad pinch arrives as a wheel with ctrlKey and much smaller steps
        applyScale(item, view.scale * Math.exp(-pixels * (event.ctrlKey ? 0.01 : 0.0015)), event);
    }, { passive: false, signal: options.signal });
}

/** Returns the scale that shows the whole image without enlarging it. */
function getFitScale({ stage, view }) {
    return Math.min(1, stage.clientWidth / view.width, stage.clientHeight / view.height);
}

/**
 * Applies a scale between fit and maximum, keeping still the image point under the pointer.
 * @param {object} item - Current media.
 * @param {number} scale - Requested scale; anything below fit means fit.
 * @param {{clientX: number, clientY: number}} anchor - Still point, or null for the center.
 */
function applyScale(item, scale, anchor = null) {
    const { stage, view } = item;
    const fit = getFitScale(item);
    const next = Math.min(MAX_SCALE, Math.max(fit, scale));
    if (anchor) {
        const rect = stage.getBoundingClientRect();
        const x = anchor.clientX - rect.left - rect.width / 2;
        const y = anchor.clientY - rect.top - rect.height / 2;
        view.x = x - (x - view.x) * next / view.scale;
        view.y = y - (y - view.y) * next / view.scale;
    }
    view.scale = next;
    view.fitted = next <= fit * 1.001;
    placeImage(item);
}

/** Positions the image; it is centered on the sides where it fits and never leaves a gap where it does not. */
function placeImage({ stage, media, view }) {
    const width = view.width * view.scale;
    const height = view.height * view.scale;
    const limitX = Math.max(0, (width - stage.clientWidth) / 2);
    const limitY = Math.max(0, (height - stage.clientHeight) / 2);
    view.x = Math.min(limitX, Math.max(-limitX, view.x));
    view.y = Math.min(limitY, Math.max(-limitY, view.y));
    media.style.width = width + 'px';
    media.style.height = height + 'px';
    media.style.transform = 'translate(' + view.x + 'px, ' + view.y + 'px)';
    stage.classList.toggle('viewer-pannable', !view.fitted);
}

/**
 * Pan, pinch, double tap and swipe through pointer events.
 * @param {object} item - Current media.
 * @param {object} dotNetRef - DotNetObjectReference of the component.
 * @param {object} options - Listener options bound to the file.
 */
function mountGestures(item, dotNetRef, options) {
    const { stage, media, video } = item;
    const pointers = new Map();
    let swipe = null;
    let lastTap = null;
    let lastPointerType = '';

    function toggleActualSize(event) {
        if (item.view) applyScale(item, item.view.fitted ? 1 : 0, event);
    }

    stage.addEventListener('pointerdown', function (event) {
        lastPointerType = event.pointerType;
        if (event.button !== 0) return;
        pointers.set(event.pointerId, event);
        // Capturing would take the pointer away from the native video controls
        if (!video) stage.setPointerCapture(event.pointerId);
        const onControls = video && event.clientY > media.getBoundingClientRect().bottom - VIDEO_CONTROLS_HEIGHT;
        swipe = event.pointerType === 'touch' && pointers.size === 1 && !onControls && (!item.view || item.view.fitted) ? event : null;
    }, options);
    stage.addEventListener('pointermove', function (event) {
        const previous = pointers.get(event.pointerId);
        if (!previous) return;
        pointers.set(event.pointerId, event);
        if (item.view && pointers.size === 2) {
            const other = Array.from(pointers.values()).find(pointer => pointer.pointerId !== event.pointerId);
            const before = Math.hypot(previous.clientX - other.clientX, previous.clientY - other.clientY);
            const after = Math.hypot(event.clientX - other.clientX, event.clientY - other.clientY);
            if (before > 0) applyScale(item, item.view.scale * after / before, { clientX: (event.clientX + other.clientX) / 2, clientY: (event.clientY + other.clientY) / 2 });
        } else if (item.view && pointers.size === 1) {
            item.view.x += event.clientX - previous.clientX;
            item.view.y += event.clientY - previous.clientY;
            placeImage(item);
        }
    }, options);
    stage.addEventListener('pointerup', function (event) {
        if (!pointers.delete(event.pointerId) || event.pointerType !== 'touch') return;
        const x = swipe ? event.clientX - swipe.clientX : 0;
        const y = swipe ? event.clientY - swipe.clientY : 0;
        const tapped = swipe && Math.hypot(x, y) < DOUBLE_TAP_DISTANCE || (!swipe && pointers.size === 0);
        if (swipe && Math.abs(x) > SWIPE_DISTANCE && Math.abs(x) > Math.abs(y) * 1.5) {
            dotNetRef.invokeMethodAsync('OnViewerNavigate', x < 0 ? 1 : -1).catch(function () { });
        }
        swipe = null;
        // Touch browsers do not agree on dblclick: the double tap is recognized here
        const repeated = tapped && lastTap && event.timeStamp - lastTap.timeStamp < DOUBLE_TAP_DELAY
            && Math.hypot(event.clientX - lastTap.clientX, event.clientY - lastTap.clientY) < DOUBLE_TAP_DISTANCE;
        lastTap = tapped && !repeated ? event : null;
        if (repeated) toggleActualSize(event);
    }, options);
    stage.addEventListener('pointercancel', function (event) {
        pointers.delete(event.pointerId);
        swipe = null;
    }, options);
    stage.addEventListener('dblclick', function (event) {
        if (lastPointerType !== 'touch') toggleActualSize(event);
    }, options);
}
