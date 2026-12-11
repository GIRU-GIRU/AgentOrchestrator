// The SFX recorder's check, for `AgentManager.exe --screenshot out.png --delay 5000 --eval "$(cat tools/sfx-check.js)"`
// on a scratch AGENTMANAGER_DATA (never the user's: it saves takes and exports there). It opens the panel with its key,
// records about two seconds from the real microphone (so the room, unless someone speaks), then feeds a synthetic take
// of three voiced groans through the same path a recording takes, renders the agent's character words as knob sets
// (no broken samples, peak at the knob, time), exports all clips, pushes each new knob to its ends, measures that the throat keeps the pitch, exports
// variations, undoes a knob, zooms and shows the spectrogram, and returns what it saw as JSON in out.txt. Measured, not heard: it proves the
// pipeline runs, not that a preset sounds right.
(async () => {
    const RATE = 48000;
    const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
    const until = async (test, ms = 15000) => {
        const end = performance.now() + ms;
        while (performance.now() < end) {
            if (test()) {
                return true;
            }

            await wait(50);
        }

        return false;
    };
    const out = {};
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 's', bubbles: true }));
    out.panel = await until(() => document.querySelector('.sfx-panel'));
    await until(() => document.querySelectorAll('.sfx-device option').length > 1 || document.querySelector('.sfx-error'), 8000);
    out.microphone = document.querySelector('.sfx-device option:checked')?.textContent ?? null;
    out.error = document.querySelector('.sfx-error')?.textContent ?? null;

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'r', bubbles: true }));
    out.recording = await until(() => sfx.state().isRecording, 3000);
    await wait(2000);
    out.recordingView = document.querySelector('.sfx-rec')?.textContent.trim();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'r', bubbles: true }));
    await until(() => !sfx.state().isRecording && document.querySelectorAll('.sfx-take-row').length > 0, 5000);
    out.micTake = { title: document.querySelector('.sfx-take-title')?.textContent, state: sfx.state() };

    // Glottal pulses through two formants, enveloped, levelled to -6 dBFS over a -66 dB room.
    const n = RATE * 4;
    const take = new Float32Array(n);
    let seed = 9;
    const random = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
    const voiced = new Float32Array(n);
    const groan = (from, to, hz) => {
        const resonator = (f, bandwidth) => {
            const r = Math.exp(-Math.PI * bandwidth / RATE);
            return [2 * r * Math.cos(2 * Math.PI * f / RATE), -r * r];
        };
        const [a1, a2] = resonator(700, 110);
        const [b1, b2] = resonator(1200, 140);
        let phase = 0, y1 = 0, y2 = 0, z1 = 0, z2 = 0;
        for (let i = Math.floor(from * RATE); i < Math.floor(to * RATE); i++) {
            const t = (i / RATE - from) / (to - from);
            phase += hz * (1 + 0.03 * Math.sin(i / 900)) / RATE;
            const y = (phase % 1 < 0.08 ? 1 : 0) + a1 * y1 + a2 * y2;
            y2 = y1;
            y1 = y;
            const z = y + b1 * z1 + b2 * z2;
            z2 = z1;
            z1 = z;
            voiced[i] = z * Math.max(0, Math.sin(Math.PI * t)) ** 0.6;
        }
    };
    groan(0.4, 1.4, 110);
    groan(1.9, 2.6, 130);
    groan(3.0, 3.8, 95);
    const loudest = voiced.reduce((m, v) => Math.max(m, Math.abs(v)), 0);
    for (let i = 0; i < n; i++) {
        take[i] = voiced[i] / loudest * 0.5 + (random() * 2 - 1) * 0.0005;
    }

    await sfx.adopt(take, RATE);
    await until(() => sfx.state().regions > 0, 5000);
    out.clips = [...document.querySelectorAll('.sfx-clip')].map(b => b.textContent.trim());
    // The agent's character words as knob sets (its skill), rendered on the first clip.
    const characters = {
        'raspy and evil': { pitch: -4, throat: -2, fry: 0.5, fryHz: 28, rasp: 0.45, drive: 0.4, growl: 0.2, growlHz: 42, low: 3, mid: -2, high: 3 },
        ghostly: { pitch: -3, voice: 0.4, rasp: 0.8, throats: 0.5, spread: 30, wobble: 20, wobbleHz: 5, lowCut: 250, low: -4, high: 2, reverb: 0.3, room: 2.5 },
        demonic: { pitch: -8, throat: -3, sub: 0.5, throats: 0.5, spread: 28, growl: 0.35, growlHz: 55, drive: 0.5, low: 5, air: 9000, reverb: 0.1 },
        zombie: { gate: -50, denoise: 0.3, pitch: -4, tape: 1, fry: 0.5, rasp: 0.4, drive: 0.4, mid: -3, air: 10000, squash: 0.5 },
        'death rattle': { pitch: -3, bend: -5, fry: 0.7, fryHz: 18, rasp: 0.5, fadeOut: 300 },
    };
    out.characters = {};
    const firstClip = take.slice(Math.floor(0.38 * RATE), Math.floor(1.55 * RATE));
    for (const [character, recipe] of Object.entries(characters)) {
        const started = performance.now();
        const y = await sfx.renderSamples(firstClip, RATE, recipe);
        let peak = 0, power = 0, broken = 0;
        for (const v of y) {
            if (!Number.isFinite(v)) {
                broken++;
            } else {
                peak = Math.max(peak, Math.abs(v));
                power += v * v;
            }
        }

        out.characters[character] = {
            seconds: +(y.length / RATE).toFixed(2), peakDb: +(20 * Math.log10(peak + 1e-12)).toFixed(2), rmsDb: +(10 * Math.log10(power / Math.max(1, y.length) + 1e-20)).toFixed(1), broken, ms: Math.round(performance.now() - started),
        };
    }

    document.querySelector('.sfx-export .sfx-go')?.click();
    await until(() => document.querySelectorAll('.sfx-file').length > 0, 20000);
    out.exported = [...document.querySelectorAll('.sfx-file')].map(b => b.textContent);
    out.takes = [...document.querySelectorAll('.sfx-take-row')].map(r => r.textContent.trim().replace(/\s+/g, ' '));

    // Each knob pushed to an end on the first clip: still finite, still at the peak knob.
    const first = take.slice(Math.floor(0.38 * RATE), Math.floor(1.55 * RATE));
    const extremes = { throat: [-8, 8], bend: [-12, 12], wobble: [100], echo: [1], denoise: [1], fadeIn: [1000], fadeOut: [2000], reverse: [1], crush: [1], drive: [1], room: [4] };
    out.extremes = {};
    for (const [id, values] of Object.entries(extremes)) {
        for (const value of values) {
            const started = performance.now();
            const y = await sfx.renderSamples(first, RATE, { [id]: value, ...(id === 'room' ? { reverb: 1 } : {}) });
            let peak = 0, broken = 0;
            for (const v of y) {
                if (!Number.isFinite(v)) {
                    broken++;
                } else {
                    peak = Math.max(peak, Math.abs(v));
                }
            }

            out.extremes[`${id}=${value}`] = `${(y.length / RATE).toFixed(2)} s, peak ${(20 * Math.log10(peak + 1e-12)).toFixed(1)} dB, ${broken} broken, ${Math.round(performance.now() - started)} ms`;
        }
    }

    // The throat moves the formants and keeps the pitch; pitch moves both. f0 by autocorrelation, brightness by
    // zero-crossing rate, both over the clip's middle.
    const measure = y => {
        const from = Math.floor(y.length * 0.3);
        const to = Math.floor(y.length * 0.6);
        let bestLag = 0, best = -Infinity;
        for (let lag = Math.floor(RATE / 400); lag <= Math.ceil(RATE / 40); lag++) {
            let dot = 0;
            for (let i = from; i < to; i += 2) {
                dot += y[i] * y[i + lag];
            }

            if (dot > best) {
                best = dot;
                bestLag = lag;
            }
        }

        let crossings = 0;
        for (let i = from + 1; i < to; i++) {
            if ((y[i - 1] < 0) !== (y[i] < 0)) {
                crossings++;
            }
        }

        return { f0: Math.round(RATE / bestLag), crossingsPerSecond: Math.round(crossings / ((to - from) / RATE)) };
    };
    out.pitchAndThroat = {};
    for (const [label, recipe] of [['as recorded', {}], ['throat -4', { throat: -4 }], ['throat +4', { throat: 4 }], ['pitch -12 tape', { pitch: -12, tape: 1 }], ['pitch -5', { pitch: -5 }]]) {
        out.pitchAndThroat[label] = measure(await sfx.renderSamples(first, RATE, recipe));
    }

    // Variations, undo, zoom and the spectrogram through the panel itself.
    const count = document.querySelector('.sfx-variations input');
    count.value = '3';
    count.dispatchEvent(new Event('change', { bubbles: true }));
    await wait(200);
    const earlier = [...document.querySelectorAll('.sfx-file')].map(b => b.textContent).join();
    [...document.querySelectorAll('.sfx-export .mini')].find(b => b.textContent.includes('export clip'))?.click();
    await until(() => document.querySelectorAll('.sfx-file').length === 3 && [...document.querySelectorAll('.sfx-file')].map(b => b.textContent).join() !== earlier, 20000);
    out.variations = [...document.querySelectorAll('.sfx-file')].map(b => b.textContent);
    count.value = '1';
    count.dispatchEvent(new Event('change', { bubbles: true }));

    if (!document.querySelector('.sfx-knob')) {
        document.querySelector('.sfx-knobs-toggle')?.click();
        await wait(200);
    }

    const pitch = [...document.querySelectorAll('.sfx-knob')].find(k => k.querySelector('.sfx-knob-name')?.textContent === 'pitch');
    const slider = pitch.querySelector('input');
    const before = pitch.querySelector('.sfx-knob-value').textContent;
    slider.value = '-9';
    slider.dispatchEvent(new Event('input', { bubbles: true }));
    slider.dispatchEvent(new Event('change', { bubbles: true }));
    await wait(300);
    const moved = pitch.querySelector('.sfx-knob-value').textContent;
    document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'z', ctrlKey: true, bubbles: true }));
    await wait(400);
    out.undo = { before, moved, afterUndo: pitch.querySelector('.sfx-knob-value').textContent };

    const takeCanvas = document.getElementById('sfx-take');
    const box = takeCanvas.getBoundingClientRect();
    for (let i = 0; i < 4; i++) {
        takeCanvas.dispatchEvent(new WheelEvent('wheel', { deltaY: -100, clientX: box.left + box.width * 0.25, clientY: box.top + 40, bubbles: true, cancelable: true }));
    }

    [...document.querySelectorAll('.sfx-play .mini')].find(b => b.textContent.includes('spectrogram'))?.click();
    await wait(600);
    out.view = sfx.state();
    out.error = document.querySelector('.sfx-error')?.textContent ?? out.error;
    return JSON.stringify(out, null, 1);
})()
