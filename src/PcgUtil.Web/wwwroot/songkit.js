// Song Kit: decodes an audio file in the browser and hands the server raw samples.
//
// The decoding happens here because the browser already has a decoder for every format
// worth supporting, and the server has none — no ffmpeg on the host and no NuGet package
// this project is willing to take. It also means the audio file itself never leaves the
// machine: what crosses the wire is downsampled PCM, which is enough to measure a song and
// not enough to be one.
//
// 22.05 kHz is deliberate. Everything the analysis looks at — the beat, the chord range,
// the bands up to 8 kHz — lives under 11 kHz, and halving the rate halves the transfer.

const PCGUTIL_RATE = 22050;
const PCGUTIL_MAX_SECONDS = 6 * 60;

window.pcgSongKitDecode = async (inputId) => {
    const input = document.getElementById(inputId);
    const file = input && input.files && input.files[0];
    if (!file) return { ok: false, error: "No file chosen." };

    let bytes;
    try {
        bytes = await file.arrayBuffer();
    } catch (e) {
        return { ok: false, error: "The file could not be read: " + e.message };
    }

    // A short-lived context just to decode; the offline one below does the resampling.
    let decoded;
    try {
        const probe = new (window.AudioContext || window.webkitAudioContext)();
        try {
            decoded = await probe.decodeAudioData(bytes);
        } finally {
            probe.close();
        }
    } catch (e) {
        return {
            ok: false,
            error: "This browser could not decode that file. MP3, M4A, WAV and FLAC "
                 + "usually work; a video container or a DRM-protected track will not.",
        };
    }

    if (decoded.duration > PCGUTIL_MAX_SECONDS)
        return {
            ok: false,
            error: `That is ${Math.round(decoded.duration / 60)} minutes long. Song Kit reads `
                 + `up to ${PCGUTIL_MAX_SECONDS / 60} — trim it, or pick a single song.`,
        };
    if (decoded.duration < 5)
        return { ok: false, error: "That is under five seconds — too short to measure." };

    // Resample to the analysis rate, keeping both channels: the stereo picture is what
    // tells a centred bass from a wide one, and mixing to mono here would throw it away.
    const frames = Math.floor(decoded.duration * PCGUTIL_RATE);
    let rendered;
    try {
        const offline = new OfflineAudioContext(2, frames, PCGUTIL_RATE);
        const source = offline.createBufferSource();
        source.buffer = decoded;
        source.connect(offline.destination);
        source.start();
        rendered = await offline.startRendering();
    } catch (e) {
        return { ok: false, error: "The audio could not be resampled: " + e.message };
    }

    const left = rendered.getChannelData(0);
    const right = rendered.numberOfChannels > 1 ? rendered.getChannelData(1) : left;

    // Interleaved 16-bit, which is what the analysis wants and half the size of floats.
    const pcm = new Int16Array(frames * 2);
    for (let i = 0; i < frames; i++) {
        pcm[i * 2] = Math.max(-32768, Math.min(32767, Math.round(left[i] * 32767)));
        pcm[i * 2 + 1] = Math.max(-32768, Math.min(32767, Math.round(right[i] * 32767)));
    }

    window.pcgSongKitPcm = new Uint8Array(pcm.buffer);
    return {
        ok: true,
        name: file.name,
        seconds: Math.round(decoded.duration * 10) / 10,
        sampleRate: PCGUTIL_RATE,
        frames: frames,
        bytes: window.pcgSongKitPcm.byteLength,
    };
};

// Hands the decoded samples to .NET as a stream. Kept separate from the decode so the UI
// can show what it found — length, size — before committing to the transfer.
window.pcgSongKitPcmStream = () => {
    if (!window.pcgSongKitPcm) throw new Error("Nothing decoded yet.");
    return window.pcgSongKitPcm;
};

// Frees the samples once the server has them. They are the largest thing this page ever
// holds, and a player working through a set list will decode several songs in a row.
window.pcgSongKitRelease = () => { window.pcgSongKitPcm = null; };
