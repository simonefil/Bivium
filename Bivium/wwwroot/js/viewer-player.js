// Bivium media viewer - Controls of a video whose audio is converted by the server. The browser receives an endless stream,
// so its own timeline knows neither the duration nor how to move: every jump asks for a new stream from there

/** Volume kept from one file to the next. */
const sound = { volume: 1, muted: false };

/**
 * Plays a converted video from its beginning.
 * @param {HTMLVideoElement} media - Element already on the stage.
 * @param {{url: string, duration: number}} converted - Stream without position, and duration of the file in seconds.
 * @param {object} dotNetRef - DotNetObjectReference of the component.
 * @param {AbortSignal} signal - Ends the player when the file changes.
 * @returns {{recover: Function}} Handle of the player.
 */
export function mountPlayer(media, converted, dotNetRef, signal) {
    const bar = document.getElementById('viewer-player');
    const controls = Object.fromEntries(Array.from(bar.querySelectorAll('[data-player]'), control => [control.dataset.player, control]));
    const options = { signal };
    // Position of the file where the current stream starts
    let origin = 0;
    let request = 0;
    // Position chosen by the user, until its stream starts
    let target = null;

    const getPosition = () => target ?? Math.min(converted.duration, origin + media.currentTime);

    function render() {
        const position = getPosition();
        controls.position.value = position;
        controls.time.textContent = formatTime(position) + ' / ' + formatTime(converted.duration);
    }

    function setButton(button, icon, label) {
        button.querySelector('.rzi').textContent = icon;
        button.setAttribute('aria-label', label);
    }

    async function load(position, play) {
        const id = ++request;
        target = position;
        render();
        const start = position > 0 ? await dotNetRef.invokeMethodAsync('GetStreamStart', position).catch(() => position) : 0;
        if (id !== request || signal.aborted) return;
        origin = start;
        media.src = converted.url + '&start=' + position;
        // The browser may refuse audible autoplay: the video stays paused with its controls
        if (play) media.play().catch(function () { });
    }

    function togglePlay() {
        if (media.ended) load(getPosition() < converted.duration - 2 ? getPosition() : 0, true);
        else if (media.paused) media.play().catch(function () { });
        else media.pause();
    }

    controls.position.max = converted.duration;
    media.volume = sound.volume;
    media.muted = sound.muted;
    controls.volume.value = sound.volume;

    media.addEventListener('loadeddata', function () { target = null; render(); }, options);
    media.addEventListener('timeupdate', render, options);
    for (const type of ['play', 'pause', 'ended', 'emptied']) {
        media.addEventListener(type, function () {
            setButton(controls.play, media.paused ? 'play_arrow' : 'pause', media.paused ? 'Play' : 'Pause');
        }, options);
    }
    media.addEventListener('volumechange', function () {
        sound.volume = media.volume;
        sound.muted = media.muted;
        setButton(controls.mute, media.muted ? 'volume_off' : 'volume_up', media.muted ? 'Unmute' : 'Mute');
    }, options);
    media.addEventListener('click', togglePlay, options);
    controls.play.addEventListener('click', togglePlay, options);
    controls.mute.addEventListener('click', function () { media.muted = !media.muted; }, options);
    controls.volume.addEventListener('input', function () {
        media.volume = controls.volume.value;
        media.muted = false;
    }, options);
    // Dragging only moves the handle: the stream restarts where it is released
    controls.position.addEventListener('input', function () { target = Number(controls.position.value); render(); }, options);
    controls.position.addEventListener('change', function () { load(Number(controls.position.value), !media.paused || media.ended); }, options);
    controls.fullscreen.addEventListener('click', function () {
        if (document.fullscreenElement) document.exitFullscreen();
        else bar.parentElement.requestFullscreen().catch(function () { });
    }, options);
    document.addEventListener('fullscreenchange', function () {
        const active = document.fullscreenElement !== null;
        setButton(controls.fullscreen, active ? 'fullscreen_exit' : 'fullscreen', active ? 'Exit fullscreen' : 'Fullscreen');
    }, options);

    setButton(controls.mute, media.muted ? 'volume_off' : 'volume_up', media.muted ? 'Unmute' : 'Mute');
    load(0, true);

    return {
        /** Restarts a stream interrupted after some progress; a video that never starts is not retried. */
        recover() {
            if (target !== null || media.currentTime < 1) return false;
            load(getPosition(), !media.paused);
            return true;
        }
    };
}

/** Formats seconds as m:ss or h:mm:ss. */
function formatTime(value) {
    const seconds = Math.floor(value);
    const minutes = Math.floor(seconds / 60);
    const hours = Math.floor(minutes / 60);
    const pad = number => String(number).padStart(2, '0');
    return (hours > 0 ? hours + ':' + pad(minutes % 60) : minutes) + ':' + pad(seconds % 60);
}
