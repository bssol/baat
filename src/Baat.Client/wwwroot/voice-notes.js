const formats = [
    ['audio/webm;codecs=opus', 'webm'],
    ['audio/ogg;codecs=opus', 'ogg'],
    ['audio/mp4', 'm4a']
];

export function create(callback, maxBytes = 10 * 1024 * 1024, maxSeconds = 300) {
    let phase = 'idle', seconds = 0, stream = null, recorder = null, timer = null;
    let blob = null, url = null, fileName = null, contentType = null, chunks = [], bytes = 0;
    let started = 0, generation = 0, disposed = false, failure = null;

    function snapshot() {
        return { phase, seconds, url, fileName, contentType, size: blob?.size ?? 0, error: failure };
    }
    function notify() {
        if (!disposed) callback.invokeMethodAsync('RecordingChanged', snapshot()).catch(() => {});
    }
    function releaseMicrophone() {
        clearInterval(timer);
        timer = null;
        for (const track of stream?.getTracks() ?? []) track.stop();
        stream = null;
    }
    function clear() {
        generation++;
        if (recorder) {
            recorder.ondataavailable = recorder.onstop = recorder.onerror = null;
            if (recorder.state !== 'inactive') recorder.stop();
            recorder = null;
        }
        releaseMicrophone();
        if (url) URL.revokeObjectURL(url);
        blob = url = fileName = contentType = null;
        chunks = [];
        bytes = seconds = 0;
        phase = 'idle';
    }
    function fail(message) {
        clear();
        failure = message;
        notify();
    }
    function finish() {
        if (phase !== 'recording' || !recorder) return;
        seconds = Math.min(maxSeconds, Math.max(1, Math.round((performance.now() - started) / 1000)));
        phase = 'stopping';
        recorder.stop();
        releaseMicrophone();
        notify();
    }
    async function start() {
        if (disposed || phase !== 'idle') return snapshot();
        failure = null;
        if (!window.isSecureContext) { fail('Voice notes need HTTPS or localhost.'); return snapshot(); }
        if (!navigator.mediaDevices?.getUserMedia || !window.MediaRecorder) {
            fail('Voice recording is not supported in this browser.'); return snapshot();
        }
        const format = formats.find(([type]) => MediaRecorder.isTypeSupported(type));
        if (!format) { fail('This browser cannot record a supported audio format.'); return snapshot(); }
        const attempt = ++generation;
        phase = 'requesting';
        notify();
        try {
            const acquired = await navigator.mediaDevices.getUserMedia({ audio: true });
            // Permission can resolve after the chat was closed or Cancel was pressed.
            if (disposed || attempt !== generation) {
                for (const track of acquired.getTracks()) track.stop();
                return snapshot();
            }
            stream = acquired;
            recorder = new MediaRecorder(stream, { mimeType: format[0], audioBitsPerSecond: 64000 });
            contentType = recorder.mimeType.split(';')[0].toLowerCase();
            fileName = 'voice-note-' + new Date().toISOString().replace(/[:.]/g, '-') + '.' + format[1];
            chunks = [];
            bytes = seconds = 0;
            recorder.ondataavailable = event => {
                if (disposed || attempt !== generation || !event.data.size) return;
                bytes += event.data.size;
                if (bytes > maxBytes) { fail('Voice note is too large. Record a shorter note.'); return; }
                chunks.push(event.data);
            };
            recorder.onstop = () => {
                if (disposed || attempt !== generation) return;
                releaseMicrophone();
                if (!chunks.length || performance.now() - started < 300) {
                    fail('No audio was recorded. Please record a longer note.'); return;
                }
                blob = new Blob(chunks, { type: contentType });
                seconds = Math.min(maxSeconds, Math.max(1, Math.round((performance.now() - started) / 1000)));
                chunks = [];
                recorder = null;
                url = URL.createObjectURL(blob);
                phase = 'ready';
                notify();
            };
            recorder.onerror = () => { if (!disposed && attempt === generation) fail('Recording was interrupted. Please try again.'); };
            for (const track of stream.getAudioTracks()) track.onended = () => {
                if (!disposed && attempt === generation && recorder?.state === 'recording') finish();
            };
            started = performance.now();
            recorder.start(250);
            phase = 'recording';
            timer = setInterval(() => {
                const elapsed = Math.floor((performance.now() - started) / 1000);
                if (elapsed !== seconds) { seconds = elapsed; notify(); }
                if (elapsed >= maxSeconds) finish();
            }, 250);
            notify();
        } catch (error) {
            if (disposed || attempt !== generation) return snapshot();
            fail(error.name === 'NotAllowedError' || error.name === 'SecurityError'
                ? 'Microphone access was denied. Allow the microphone in your browser and try again.'
                : error.name === 'NotFoundError'
                    ? 'No microphone was found. Connect a microphone and try again.'
                    : 'The microphone could not be opened. Check that it is available and try again.');
        }
        return snapshot();
    }
    function cancel() { clear(); failure = null; notify(); return snapshot(); }
    function pagehide() { cancel(); }
    window.addEventListener('pagehide', pagehide);
    return {
        start,
        stop() { finish(); return snapshot(); },
        cancel,
        fileStream() { return blob; },
        dispose() {
            disposed = true;
            clear();
            window.removeEventListener('pagehide', pagehide);
        }
    };
}
