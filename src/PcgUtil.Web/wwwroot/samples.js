// Samples: hands the server a WAV of the chosen audio file.
//
// A WAV goes across untouched, so its samples reach the bank bit-for-bit. Anything else
// (MP3, M4A, FLAC…) is decoded here, because the browser has the decoders and the server
// has none, and re-packed as a 16-bit WAV at 44.1 kHz.

const PCG_SAMPLE_RATE = 44100;
const PCG_SAMPLE_MAX_BYTES = 200 * 1024 * 1024;

window.pcgSampleRead = async (inputId, forceDecode) => {
    const input = document.getElementById(inputId);
    const file = input && input.files && input.files[0];
    if (!file) return { ok: false, error: "Choose a sound file first." };
    if (file.size > PCG_SAMPLE_MAX_BYTES)
        return { ok: false, error: "That file is over 200 MB — trim it to the part you need." };

    let bytes;
    try {
        bytes = new Uint8Array(await file.arrayBuffer());
    } catch (e) {
        return { ok: false, error: "The file could not be read: " + e.message };
    }

    const tag = (at) => String.fromCharCode(bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]);
    const isWav = bytes.length > 12 && tag(0) === "RIFF" && tag(8) === "WAVE";
    if (isWav && !forceDecode) {
        window.pcgSampleBytes = bytes;
        return { ok: true, name: file.name, bytes: bytes.byteLength, decoded: false };
    }

    let decoded;
    try {
        // An offline context at the target rate makes the decoder resample to it.
        const ctx = new OfflineAudioContext(2, 1, PCG_SAMPLE_RATE);
        decoded = await ctx.decodeAudioData(bytes.buffer.slice(0));
    } catch (e) {
        return {
            ok: false,
            error: "This browser could not decode that file. MP3, M4A, WAV and FLAC "
                 + "usually work; a video container or a DRM-protected track will not.",
        };
    }

    const channels = Math.min(2, decoded.numberOfChannels);
    const frames = decoded.length;
    const wav = new DataView(new ArrayBuffer(44 + frames * channels * 2));
    const put = (at, s) => { for (let i = 0; i < s.length; i++) wav.setUint8(at + i, s.charCodeAt(i)); };
    put(0, "RIFF"); wav.setUint32(4, wav.byteLength - 8, true); put(8, "WAVE");
    put(12, "fmt "); wav.setUint32(16, 16, true); wav.setUint16(20, 1, true);
    wav.setUint16(22, channels, true); wav.setUint32(24, decoded.sampleRate, true);
    wav.setUint32(28, decoded.sampleRate * channels * 2, true);
    wav.setUint16(32, channels * 2, true); wav.setUint16(34, 16, true);
    put(36, "data"); wav.setUint32(40, frames * channels * 2, true);
    for (let c = 0; c < channels; c++) {
        const data = decoded.getChannelData(c);
        for (let i = 0; i < frames; i++)
            wav.setInt16(44 + (i * channels + c) * 2,
                Math.max(-32768, Math.min(32767, Math.round(data[i] * 32767))), true);
    }

    window.pcgSampleBytes = new Uint8Array(wav.buffer);
    return { ok: true, name: file.name, bytes: window.pcgSampleBytes.byteLength, decoded: true };
};

window.pcgSampleStream = () => {
    if (!window.pcgSampleBytes) throw new Error("Nothing read yet.");
    return window.pcgSampleBytes;
};

window.pcgSampleRelease = () => { window.pcgSampleBytes = null; };
