// The SFX recorder (SfxPanel.razor): microphone capture, the take and clip waveforms with their crop handles, zoom and
// pan, the spectrogram, the effect render and playback. Blazor renders the panel and owns the take list,
// clips, knobs and undo; this file owns the canvases and the audio. What plays is always the rendered buffer an export
// writes, never a live graph, so what the user hears is what goes to disk. Knob ids are SfxKnobs.All's (a contract).
window.sfx = (() => {
    const { NEUTRAL, RENDER_SEED, seeded, fft, noiseProfile, normalised, polish, driveCurve } = window.sfxDsp;
    const RATE = 48000;
    // Uncapped frames (App.xaml.cs): the meter and playhead are stepped from a timer, only while the panel is open.
    const FRAME_MS = 33;
    const RENDER_DELAY_MS = 120;
    const EDGE_GRAB_PX = 7;
    const MIN_CLIP_SECONDS = 0.05;
    const MIN_VIEW_SECONDS = 0.05;
    const WHEEL_ZOOM = 1.25;
    const METER_FLOOR_DB = -60;
    const METER_FALL_DB_PER_FRAME = 1.2;
    const PEAK_HOLD_MS = 1200;
    const CLIP_DBFS = -0.3;
    const CLIP_SHOW_MS = 1500;
    const RECORDING_MIN_VIEW_SECONDS = 8;
    // The live take is drawn from min and max kept per this many samples as they arrive, never by rescanning the take.
    const RECORDING_PEAK_SAMPLES = 256;
    const SPECTROGRAM_LOW_HZ = 40;
    const SPECTROGRAM_HIGH_HZ = 16000;
    const SPECTROGRAM_FRAME = 1024;
    const SPECTROGRAM_RANGE_DB = 80;
    const ECHO_FEEDBACK = 0.45;
    // A take's channels this close in energy are one microphone on both (some USB microphones send their one capsule on both).
    const SAME_MIC_RATIO = 0.25;


    let dotnet = null;
    let ctx = null;
    let stream = null;
    let source = null;
    let capture = null;
    let timer = 0;
    let recording = null;
    let take = null;
    let regions = [];
    let selected = -1;
    let recipe = {};
    let rendered = null;
    let renderKey = '';
    let renderToken = 0;
    let renderTimer = 0;
    let isRendering = false;
    let renderAgain = false;
    let worker = null;
    let jobCount = 0;
    const jobs = new Map();
    let playAfterRender = false;
    let player = null;
    let isLooping = false;
    let outView = 'wave';
    let view = null;
    let drag = null;
    let hover = null;
    let resize = null;
    let colours = {};
    let isDirty = true;
    const meter = { db: -120, hold: -120, holdAt: 0, clipAt: 0 };
    const cache = new Map();

    async function open(reference, wantedLabel) {
        dotnet = reference;
        colours = readColours();
        const takeCanvas = byId('sfx-take');
        takeCanvas?.addEventListener('pointerdown', onPointerDown);
        takeCanvas?.addEventListener('pointermove', onPointerMove);
        takeCanvas?.addEventListener('pointerup', onPointerUp);
        takeCanvas?.addEventListener('dblclick', onDoubleClick);
        takeCanvas?.addEventListener('wheel', onWheel, { passive: false });
        takeCanvas?.addEventListener('pointerleave', () => { hover = null; isDirty = true; });
        document.addEventListener('keydown', onKey, true);
        resize = new ResizeObserver(() => { cache.clear(); isDirty = true; });
        ['sfx-take', 'sfx-out', 'sfx-meter'].forEach(id => byId(id) && resize.observe(byId(id)));
        timer = setInterval(frame, FRAME_MS);
        try {
            ctx = new AudioContext({ sampleRate: RATE, latencyHint: 'interactive' });
            await ctx.audioWorklet.addModule('js/sfx-capture.js');
            capture = new AudioWorkletNode(ctx, 'sfx-capture', { numberOfOutputs: 1, outputChannelCount: [1] });
            capture.port.onmessage = onBlock;
            capture.connect(ctx.destination);
            const first = await openStream(null);
            const devices = await listDevices();
            const defaultLabel = first.label.replace(/^Default - /, '');
            const wanted = devices.find(d => d.label === wantedLabel) ?? devices.find(d => d.label === defaultLabel);
            const opened = wanted && wanted.label !== first.label ? await openStream(wanted.id) : first;
            return { devices, id: wanted?.id ?? '', label: opened.label, error: null };
        } catch (e) {
            return { devices: [], id: '', label: '', error: describe(e) };
        }
    }

    async function useDevice(id) {
        try {
            const opened = await openStream(id);
            return { devices: await listDevices(), id, label: opened.label, error: null };
        } catch (e) {
            let devices = [];
            try {
                devices = await listDevices();
            } catch {
            }

            return { devices, id, label: '', error: describe(e) };
        }
    }

    async function openStream(id) {
        stream?.getTracks().forEach(track => track.stop());
        source?.disconnect();
        stream = await navigator.mediaDevices.getUserMedia({
            audio: {
                deviceId: id ? { exact: id } : undefined,
                echoCancellation: false,
                noiseSuppression: false,
                autoGainControl: false,
                channelCount: { ideal: 1 },
                sampleRate: { ideal: RATE },
            },
        });
        source = ctx.createMediaStreamSource(stream);
        source.connect(capture);
        const track = stream.getAudioTracks()[0];
        return { label: track?.label ?? '', settings: track?.getSettings() ?? {} };
    }

    async function listDevices() {
        const all = await navigator.mediaDevices.enumerateDevices();
        return all.filter(d => d.kind === 'audioinput' && d.deviceId !== 'default' && d.deviceId !== 'communications').map(d => ({ id: d.deviceId, label: d.label || 'microphone' }));
    }

    function describe(e) {
        if (e?.name === 'NotAllowedError') {
            return 'The microphone is blocked. Windows Settings > Privacy & security > Microphone: turn on "Let desktop apps access your microphone".';
        }

        if (e?.name === 'NotFoundError' || e?.name === 'OverconstrainedError') {
            return 'That microphone is not connected.';
        }

        return String(e?.message ?? e);
    }

    async function close() {
        if (recording) {
            await stopRecord();
        }

        stopPlay();
        worker?.terminate();
        worker = null;
        jobs.clear();
        clearInterval(timer);
        clearTimeout(renderTimer);
        timer = 0;
        resize?.disconnect();
        document.removeEventListener('keydown', onKey, true);
        stream?.getTracks().forEach(track => track.stop());
        stream = null;
        try {
            await ctx?.close();
        } catch {
        }

        ctx = null;
        dotnet = null;
        take = null;
        regions = [];
        selected = -1;
        rendered = null;
        renderKey = '';
        view = null;
        drag = null;
        hover = null;
        isLooping = false;
        outView = 'wave';
        playAfterRender = false;
        isRendering = false;
        renderAgain = false;
        cache.clear();
    }

    function onBlock(e) {
        const channels = e.data;
        let peak = 0;
        for (const channel of channels) {
            for (let i = 0; i < channel.length; i++) {
                const v = Math.abs(channel[i]);
                if (v > peak) {
                    peak = v;
                }
            }
        }

        const db = 20 * Math.log10(peak + 1e-12);
        const now = performance.now();
        meter.db = Math.max(db, meter.db);
        if (db >= meter.hold || now - meter.holdAt > PEAK_HOLD_MS) {
            meter.hold = db;
            meter.holdAt = now;
        }

        if (db >= CLIP_DBFS) {
            meter.clipAt = now;
        }

        if (recording) {
            recording.blocks.push(channels);
            recording.length += channels[0].length;
            const first = channels[0];
            for (let at = 0; at < first.length; at += RECORDING_PEAK_SAMPLES) {
                let low = 0, high = 0;
                for (let i = at; i < Math.min(first.length, at + RECORDING_PEAK_SAMPLES); i++) {
                    if (first[i] < low) {
                        low = first[i];
                    }

                    if (first[i] > high) {
                        high = first[i];
                    }
                }

                recording.lows.push(low);
                recording.highs.push(high);
            }

            isDirty = true;
        }
    }

    // ── recording ────────────────────────────────────────────────────────────

    async function toggleRecord() {
        if (recording) {
            await stopRecord();
        } else {
            startRecord();
        }
    }

    function startRecord() {
        if (!ctx || !stream) {
            return;
        }

        stopPlay();
        ctx.resume();
        recording = { blocks: [], length: 0, lows: [], highs: [] };
        dotnet?.invokeMethodAsync('OnRecording', true);
        isDirty = true;
    }

    async function stopRecord() {
        if (!recording) {
            return;
        }

        const done = recording;
        recording = null;
        dotnet?.invokeMethodAsync('OnRecording', false);
        await adopt(mono(done.blocks, done.length), ctx.sampleRate);
    }

    // A finished take, from the microphone or (tools/sfx-check.js) a synthetic buffer: saved by the panel, split into clips.
    async function adopt(samples, rate) {
        if (samples.length < rate * 0.1) {
            isDirty = true;
            return;
        }

        for (let i = 0; i < samples.length; i++) {
            if (!Number.isFinite(samples[i])) {
                samples[i] = 0;
            }
        }

        take = { samples, rate, noise: undefined };
        regions = [];
        selected = -1;
        rendered = null;
        renderKey = '';
        view = null;
        cache.clear();
        isDirty = true;
        try {
            const state = await dotnet?.invokeMethodAsync('OnTakeRecorded', new Uint8Array(samples.buffer, samples.byteOffset, samples.byteLength), rate);
            if (state) {
                setRegions(state.regions, state.selected);
            }
        } catch (e) {
            dotnet?.invokeMethodAsync('OnError', 'Saving the take failed: ' + (e?.message ?? e));
        }
    }

    function mono(blocks, length) {
        const count = blocks[0]?.length ?? 0;
        const channels = [];
        for (let c = 0; c < count; c++) {
            const channel = new Float32Array(length);
            let at = 0;
            for (const block of blocks) {
                channel.set(block[c], at);
                at += block[c].length;
            }

            channels.push(channel);
        }

        if (channels.length <= 1) {
            return channels[0] ?? new Float32Array(0);
        }

        const energies = channels.map(channel => channel.reduce((sum, v) => sum + v * v, 0));
        const loudest = energies.indexOf(Math.max(...energies));
        const isOneMic = energies.every(energy => energy >= energies[loudest] * SAME_MIC_RATIO);
        if (!isOneMic) {
            return channels[loudest];
        }

        const out = new Float32Array(length);
        for (const channel of channels) {
            for (let i = 0; i < length; i++) {
                out[i] += channel[i] / channels.length;
            }
        }

        return out;
    }

    // ── takes, clips and settings from Blazor ───────────────────────────────

    function loadTake(bytes, rate, list, chosen) {
        stopPlay();
        take = { samples: new Float32Array(bytes.slice().buffer), rate, noise: undefined };
        rendered = null;
        renderKey = '';
        view = null;
        cache.clear();
        setRegions(list, chosen);
    }

    function clearTake() {
        stopPlay();
        take = null;
        regions = [];
        selected = -1;
        rendered = null;
        renderKey = '';
        view = null;
        cache.clear();
        isDirty = true;
    }

    function setRegions(list, chosen) {
        regions = (list ?? []).map(r => ({ start: r.start, end: r.end }));
        selected = regions.length === 0 ? -1 : Math.max(0, Math.min(regions.length - 1, chosen ?? 0));
        isDirty = true;
        scheduleRender(0);
    }

    function setRecipe(values) {
        recipe = values ?? {};
        scheduleRender(RENDER_DELAY_MS);
    }

    function select(index) {
        if (index >= 0 && index < regions.length && index !== selected) {
            selected = index;
            stopPlay();
            isDirty = true;
            scheduleRender(0);
        }
    }

    function setLoop(isOn) {
        isLooping = !!isOn;
        if (player) {
            player.node.loop = isLooping;
        }

        dotnet?.invokeMethodAsync('OnLoop', isLooping);
    }

    function setOutView(mode) {
        outView = mode === 'spectrum' ? 'spectrum' : 'wave';
        isDirty = true;
    }

    function notifyRegions() {
        dotnet?.invokeMethodAsync('OnRegionsEdited', regions.map(r => ({ start: r.start, end: r.end })), selected);
    }

    // ── rendering ────────────────────────────────────────────────────────────

    function keyOf(index) {
        const region = regions[index];
        return region ? `${index}|${region.start}|${region.end}|${take?.samples.length}|${JSON.stringify(recipe)}` : '';
    }

    function scheduleRender(delay) {
        clearTimeout(renderTimer);
        if (!take || selected < 0) {
            rendered = null;
            renderKey = '';
            isDirty = true;
            return;
        }

        renderTimer = setTimeout(renderSelected, delay);
    }

    async function renderSelected() {
        if (isRendering) {
            renderAgain = true;
            return;
        }

        const key = keyOf(selected);
        if (!key || key === renderKey) {
            return;
        }

        const token = ++renderToken;
        isRendering = true;
        isDirty = true;
        const started = performance.now();
        try {
            const samples = await renderRegion(selected, true);
            if (token !== renderToken) {
                return;
            }

            rendered = { samples, rate: take.rate };
            renderKey = key;
            cache.delete('out');
            cache.delete('spectrogram');
            dotnet?.invokeMethodAsync('OnRendered', statsOf(samples, take.rate, performance.now() - started));
            if (playAfterRender) {
                playAfterRender = false;
                play('fx');
            } else if (player?.which === 'fx' && isLooping) {
                const at = ((ctx.currentTime - player.startedAt) % player.seconds) / player.seconds;
                startPlayer('fx', samples, 0, at * samples.length / take.rate);
            }
        } catch (e) {
            dotnet?.invokeMethodAsync('OnError', 'The effects failed: ' + (e?.message ?? e));
        } finally {
            isRendering = false;
            isDirty = true;
            if (renderAgain) {
                renderAgain = false;
                scheduleRender(0);
            }
        }
    }

    function statsOf(samples, rate, ms) {
        let peak = 0;
        let isBroken = false;
        for (let i = 0; i < samples.length; i++) {
            const v = samples[i];
            if (!Number.isFinite(v)) {
                isBroken = true;
                break;
            }

            peak = Math.max(peak, Math.abs(v));
        }

        return { seconds: samples.length / rate, peakDb: 20 * Math.log10(peak + 1e-12), ms: Math.round(ms), isBroken };
    }

    // The processed clip: called by the panel for an export (as bytes, with a variation's pitch offset and seed, and the
    // clip and knobs as they were when the export began, so a knob moved meanwhile cannot reach a later file) and here
    // for the preview.
    async function renderRegion(index, asSamples, variation, fixedRegion, fixedRecipe) {
        const region = fixedRegion ?? regions[index];
        const knobs = fixedRecipe ?? recipe;
        if (!take || !region) {
            return asSamples ? new Float32Array(0) : new Uint8Array(0);
        }

        const from = Math.max(0, Math.floor(region.start * take.rate));
        const to = Math.min(take.samples.length, Math.ceil(region.end * take.rate));
        if (take.noise === undefined && Number(knobs.denoise) > 0) {
            take.noise = noiseProfile(take.samples);
        }

        const samples = await renderSamples(take.samples.slice(from, to), take.rate, knobs, {
            noise: take.noise, seed: variation?.seed, pitchOffset: variation?.pitchOffset,
        });
        return asSamples ? samples : new Uint8Array(samples.buffer, samples.byteOffset, samples.byteLength);
    }

    // The export service's renders (SfxExporter, behind the sfx MCP tools): any take, kept apart from the one the recorder
    // shows, so an agent's export never touches the open take, its clips or its knobs. One take at a time: the service
    // loads a take, renders its clips, then loads the next.
    let exportTake = null;

    // The take comes as base64 text, which every interop path carries as it is.
    function loadForExport(base64, rate) {
        const text = atob(base64);
        const raw = new Uint8Array(text.length);
        for (let i = 0; i < text.length; i++) {
            raw[i] = text.charCodeAt(i);
        }

        const samples = new Float32Array(raw.buffer);
        exportTake = { samples, rate, noise: undefined };
        return samples.length;
    }

    async function renderForExport(region, knobs, variation) {
        const t = exportTake;
        if (!t || !region) {
            return new Uint8Array(0);
        }

        const from = Math.max(0, Math.floor(region.start * t.rate));
        const to = Math.min(t.samples.length, Math.ceil(region.end * t.rate));
        if (t.noise === undefined && Number(knobs?.denoise) > 0) {
            t.noise = noiseProfile(t.samples);
        }

        const samples = await renderSamples(t.samples.slice(from, to), t.rate, knobs, {
            noise: t.noise, seed: variation?.seed, pitchOffset: variation?.pitchOffset,
        });
        return new Uint8Array(samples.buffer, samples.byteOffset, samples.byteLength);
    }

    // ── the effect chain ─────────────────────────────────────────────────────
    // Per sample in script first (clean-up, pitch, throat, length, bend, wobble, textures), then a Web Audio graph for
    // what it does best (oversampled saturation, filters, compressor, echo, the room), then the peak, tail and fade.


    async function renderSamples(input, rate, r, extras) {
        const k = id => Number(r?.[id] ?? NEUTRAL[id] ?? 0);
        const mix = await prepareOffThread(input, rate, r, extras);
        const graphed = await graph(mix, rate, k, seeded((extras?.seed ?? RENDER_SEED) + 1));
        return polish(graphed, rate, k('peak'), k('fadeOut') / 1000);
    }

    // The per-sample stages run in sfx-worker.js, so a long render never freezes the page or a knob being dragged; only
    // the newest job's result is used (renderSelected).
    function prepareOffThread(input, rate, r, extras) {
        if (!worker) {
            try {
                worker = new Worker('js/sfx-worker.js');
                worker.onmessage = e => {
                    const job = jobs.get(e.data.id);
                    jobs.delete(e.data.id);
                    if (e.data.error) {
                        job?.reject(new Error(e.data.error));
                    } else {
                        job?.resolve(e.data.mix);
                    }
                };
                worker.onerror = e => {
                    jobs.forEach(job => job.reject(new Error(e.message || 'the effects worker failed')));
                    jobs.clear();
                    worker?.terminate();
                    worker = null;
                };
            } catch {
                return Promise.resolve(sfxDsp.prepare(input, rate, r, extras));
            }
        }

        return new Promise((resolve, reject) => {
            const id = ++jobCount;
            jobs.set(id, { resolve, reject });
            const copy = Float32Array.from(input);
            worker.postMessage({ id, input: copy, rate, recipe: r, extras }, [copy.buffer]);
        });
    }

    async function graph(mix, rate, k, random) {
        const reverbTail = k('reverb') > 0 ? k('room') : 0;
        const echoTail = k('echo') > 0 ? k('echoTime') / 1000 * Math.log(0.001) / Math.log(ECHO_FEEDBACK) : 0;
        const length = mix.length + Math.ceil((Math.max(reverbTail, echoTail) + 0.05) * rate);
        const off = new OfflineAudioContext(1, length, rate);
        const buffer = off.createBuffer(1, mix.length, rate);
        buffer.copyToChannel(normalised(mix, 0.9), 0);
        const src = off.createBufferSource();
        src.buffer = buffer;
        let node = src;
        const then = next => {
            node.connect(next);
            node = next;
        };

        if (k('drive') > 0) {
            const shaper = off.createWaveShaper();
            shaper.curve = driveCurve(k('drive'));
            shaper.oversample = '4x';
            then(shaper);
            then(filterNode(off, 'highpass', 35, 0.707));
        }

        if (k('air') < 19999) {
            then(filterNode(off, 'lowpass', k('air'), 0.707));
        }

        if (k('low') !== 0) {
            then(filterNode(off, 'lowshelf', 180, 0, k('low')));
        }

        if (k('mid') !== 0) {
            then(filterNode(off, 'peaking', 1100, 0.8, k('mid')));
        }

        if (k('high') !== 0) {
            then(filterNode(off, 'highshelf', 3800, 0, k('high')));
        }

        if (k('squash') > 0) {
            const squash = k('squash');
            const compressor = off.createDynamicsCompressor();
            compressor.threshold.value = -6 - 30 * squash;
            compressor.knee.value = 8;
            compressor.ratio.value = 1 + 9 * squash;
            compressor.attack.value = 0.004;
            compressor.release.value = 0.15;
            then(compressor);
        }

        const dry = off.createGain();
        dry.gain.value = 1 - 0.35 * k('reverb');
        node.connect(dry);
        dry.connect(off.destination);
        if (k('reverb') > 0) {
            const room = off.createConvolver();
            room.normalize = true;
            room.buffer = impulse(off, k('room'), rate, random);
            const wet = off.createGain();
            wet.gain.value = k('reverb') * 1.4;
            node.connect(room);
            room.connect(wet);
            wet.connect(off.destination);
        }

        if (k('echo') > 0) {
            const send = off.createGain();
            send.gain.value = k('echo');
            const delay = off.createDelay(1);
            delay.delayTime.value = k('echoTime') / 1000;
            const darker = filterNode(off, 'lowpass', 3500, 0.707);
            const feedback = off.createGain();
            feedback.gain.value = ECHO_FEEDBACK;
            node.connect(send);
            send.connect(delay);
            delay.connect(darker);
            darker.connect(feedback);
            feedback.connect(delay);
            darker.connect(off.destination);
        }

        src.start();
        const result = await off.startRendering();
        return result.getChannelData(0).slice();
    }

    function filterNode(off, type, frequency, q, gain) {
        const f = off.createBiquadFilter();
        f.type = type;
        f.frequency.value = frequency;
        if (q) {
            f.Q.value = q;
        }

        if (gain !== undefined) {
            f.gain.value = gain;
        }

        return f;
    }


    // Dark stone: a few early reflections, then noise that decays by 60 dB over the room's time and loses its top as it goes.
    function impulse(off, seconds, rate, random) {
        const pre = Math.round(0.012 * rate);
        const n = Math.round(seconds * rate);
        const buffer = off.createBuffer(1, pre + n, rate);
        const data = buffer.getChannelData(0);
        let low = 0;
        for (let i = 0; i < n; i++) {
            const t = i / n;
            const a = 0.8 - 0.75 * t;
            low += a * ((random() * 2 - 1) - low);
            data[pre + i] = low * Math.exp(-6.9 * t);
        }

        [[0.007, 0.6], [0.013, 0.45], [0.021, 0.35], [0.029, 0.25]].forEach(([at, gain]) => {
            data[Math.round(at * rate)] += gain;
        });
        return buffer;
    }









    // ── spectral: FFT, noise print, denoise ─────────────────────────────────





    // ── pitch, throat, length, bend, wobble ─────────────────────────────────









    // ── textures ─────────────────────────────────────────────────────────────






    // ── playback ─────────────────────────────────────────────────────────────

    function play(which) {
        if (!ctx || !take || recording) {
            return;
        }

        if (player && player.which === which) {
            stopPlay();
            return;
        }

        stopPlay();
        if (which === 'raw') {
            const region = regions[selected] ?? { start: 0, end: take.samples.length / take.rate };
            startPlayer('raw', take.samples.subarray(Math.floor(region.start * take.rate), Math.ceil(region.end * take.rate)), region.start, 0);
            return;
        }

        if (!rendered || renderKey !== keyOf(selected)) {
            playAfterRender = true;
            scheduleRender(0);
            return;
        }

        startPlayer('fx', rendered.samples, 0, 0);
    }

    function startPlayer(which, samples, takeOffset, startAt) {
        if (samples.length === 0) {
            return;
        }

        if (player) {
            const old = player.node;
            player = null;
            try {
                old.stop();
            } catch {
            }
        }

        ctx.resume();
        const buffer = ctx.createBuffer(1, samples.length, take.rate);
        buffer.copyToChannel(samples, 0);
        const node = ctx.createBufferSource();
        node.buffer = buffer;
        node.loop = isLooping;
        node.connect(ctx.destination);
        node.onended = () => {
            if (player?.node === node) {
                player = null;
                isDirty = true;
                dotnet?.invokeMethodAsync('OnPlaying', '');
            }
        };
        node.start(0, startAt);
        player = { node, which, startedAt: ctx.currentTime - startAt, seconds: samples.length / take.rate, offset: takeOffset };
        dotnet?.invokeMethodAsync('OnPlaying', which);
    }

    // A name box in the takes list or the transport: open with its text selected, so typing replaces it.
    function focusBox(box) {
        box?.focus();
        box?.select();
    }

    function scrollChat() {
        const chat = byId('sfx-chat');
        if (chat) {
            chat.scrollTop = chat.scrollHeight;
        }
    }

    // A new version from the SFX agent: whatever plays stops and the new knobs are heard as soon as they are rendered.
    function audition() {
        stopPlay();
        play('fx');
    }

    function stopPlay() {
        playAfterRender = false;
        if (!player) {
            return;
        }

        const node = player.node;
        player = null;
        try {
            node.stop();
        } catch {
        }

        isDirty = true;
        dotnet?.invokeMethodAsync('OnPlaying', '');
    }

    function playedFraction() {
        const elapsed = ctx.currentTime - player.startedAt;
        return isLooping ? (elapsed % player.seconds) / player.seconds : Math.min(1, elapsed / player.seconds);
    }

    // ── keys ─────────────────────────────────────────────────────────────────

    // Ahead of fx.js (capture phase): space, r, Delete and ctrl+z would otherwise act on the canvas behind the panel.
    function onKey(e) {
        const target = e.target;
        const isText = target && ((target.tagName === 'INPUT' && !['range', 'checkbox', 'button'].includes(target.type)) || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT' || target.isContentEditable);
        if (isText) {
            // A name box keeps its text on Enter (the blur makes the change) and goes back on Esc, before fx.js blurs it.
            if (target.classList.contains('sfx-rename')) {
                if (e.key === 'Enter') {
                    e.preventDefault();
                    target.blur();
                } else if (e.key === 'Escape') {
                    target.value = target.dataset.before ?? '';
                }
            }

            return;
        }

        const swallow = () => {
            e.preventDefault();
            e.stopImmediatePropagation();
        };
        if ((e.ctrlKey || e.metaKey) && !e.altKey) {
            const key = e.key.toLowerCase();
            if (key === 'z' || key === 'y') {
                swallow();
                dotnet?.invokeMethodAsync(key === 'y' || e.shiftKey ? 'OnRedo' : 'OnUndo');
            }

            return;
        }

        if (e.altKey) {
            return;
        }

        if (e.key === ' ') {
            swallow();
            if (!e.repeat) {
                play('fx');
            }
        } else if (e.key === 'r' || e.key === 'R') {
            swallow();
            if (!e.repeat) {
                toggleRecord();
            }
        } else if (e.key === 'o' || e.key === 'O') {
            swallow();
            if (!e.repeat) {
                play('raw');
            }
        } else if (e.key === 'l' || e.key === 'L') {
            swallow();
            setLoop(!isLooping);
        } else if (e.key === 'Escape' && recording) {
            swallow();
            stopRecord();
        } else if (e.key === 'Delete' && selected >= 0) {
            swallow();
            dotnet?.invokeMethodAsync('OnDeleteClip');
        } else if (/^[1-9]$/.test(e.key) && Number(e.key) <= regions.length) {
            swallow();
            dotnet?.invokeMethodAsync('OnSelectClip', Number(e.key) - 1);
        } else if (e.key.startsWith('Arrow') && target?.type === 'range') {
            e.stopImmediatePropagation();
        }
    }

    // ── the take canvas: select, crop, draw a new clip, zoom and pan ────────

    function duration() {
        return take.samples.length / take.rate;
    }

    function viewOf() {
        return view ?? { from: 0, to: duration() };
    }

    function timeAt(canvas, clientX) {
        const box = canvas.getBoundingClientRect();
        const v = viewOf();
        return Math.max(0, Math.min(duration(), v.from + (clientX - box.left) / box.width * (v.to - v.from)));
    }

    function xOf(canvas, seconds) {
        const box = canvas.getBoundingClientRect();
        const v = viewOf();
        return (seconds - v.from) / (v.to - v.from) * box.width + box.left;
    }

    function setView(from, to) {
        const total = duration();
        const span = Math.max(MIN_VIEW_SECONDS, Math.min(total, to - from));
        const start = Math.max(0, Math.min(total - span, from));
        view = span >= total - 1e-9 ? null : { from: start, to: start + span };
        isDirty = true;
    }

    function edgeAt(canvas, clientX) {
        const order = selected >= 0 ? [selected, ...regions.keys()] : [...regions.keys()];
        for (const i of order) {
            if (Math.abs(clientX - xOf(canvas, regions[i].start)) <= EDGE_GRAB_PX) {
                return { index: i, edge: 'start' };
            }

            if (Math.abs(clientX - xOf(canvas, regions[i].end)) <= EDGE_GRAB_PX) {
                return { index: i, edge: 'end' };
            }
        }

        return null;
    }

    function onWheel(e) {
        if (!take || recording) {
            return;
        }

        e.preventDefault();
        const canvas = e.currentTarget;
        const v = viewOf();
        const span = v.to - v.from;
        if (e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY)) {
            const delta = (Math.abs(e.deltaX) > Math.abs(e.deltaY) ? e.deltaX : e.deltaY) / canvas.clientWidth * span;
            setView(v.from + delta, v.to + delta);
            return;
        }

        const at = timeAt(canvas, e.clientX);
        const next = span * (e.deltaY > 0 ? WHEEL_ZOOM : 1 / WHEEL_ZOOM);
        const from = at - (at - v.from) * next / span;
        setView(from, from + next);
    }

    function onDoubleClick(e) {
        if (!take || recording) {
            return;
        }

        const t = timeAt(e.currentTarget, e.clientX);
        const inside = regions.find(r => t >= r.start && t <= r.end);
        if (inside && view === null) {
            const margin = (inside.end - inside.start) * 0.15;
            setView(inside.start - margin, inside.end + margin);
        } else {
            view = null;
            isDirty = true;
        }
    }

    function onPointerDown(e) {
        if (!take || recording) {
            return;
        }

        const canvas = e.currentTarget;
        if (e.button === 1) {
            e.preventDefault();
            canvas.setPointerCapture(e.pointerId);
            drag = { kind: 'pan', x: e.clientX, view: viewOf() };
            return;
        }

        if (e.button !== 0) {
            return;
        }

        canvas.setPointerCapture(e.pointerId);
        const edge = edgeAt(canvas, e.clientX);
        const t = timeAt(canvas, e.clientX);
        if (edge) {
            drag = { kind: 'edge', ...edge };
            select(edge.index);
            return;
        }

        const inside = regions.findIndex(r => t >= r.start && t <= r.end);
        if (inside >= 0) {
            drag = null;
            if (inside !== selected) {
                dotnet?.invokeMethodAsync('OnSelectClip', inside);
            }

            return;
        }

        drag = { kind: 'new', from: t, to: t };
    }

    function onPointerMove(e) {
        if (!take || recording) {
            return;
        }

        const canvas = e.currentTarget;
        const t = timeAt(canvas, e.clientX);
        if (!drag) {
            const edge = edgeAt(canvas, e.clientX);
            canvas.style.cursor = edge ? 'col-resize' : regions.some(r => t >= r.start && t <= r.end) ? 'pointer' : 'crosshair';
            const next = edge ? `${edge.index}${edge.edge}` : null;
            if (next !== hover) {
                hover = next;
                isDirty = true;
            }

            return;
        }

        if (drag.kind === 'pan') {
            const span = drag.view.to - drag.view.from;
            const delta = -(e.clientX - drag.x) / canvas.clientWidth * span;
            setView(drag.view.from + delta, drag.view.to + delta);
            return;
        }

        if (drag.kind === 'edge') {
            const region = regions[drag.index];
            const before = regions[drag.index - 1];
            const after = regions[drag.index + 1];
            if (drag.edge === 'start') {
                region.start = Math.max(before ? before.end : 0, Math.min(t, region.end - MIN_CLIP_SECONDS));
            } else {
                region.end = Math.min(after ? after.start : duration(), Math.max(t, region.start + MIN_CLIP_SECONDS));
            }
        } else {
            drag.to = t;
        }

        isDirty = true;
    }

    function onPointerUp() {
        if (!drag) {
            return;
        }

        const done = drag;
        drag = null;
        if (done.kind === 'edge') {
            notifyRegions();
            scheduleRender(0);
        } else if (done.kind === 'new') {
            const start = Math.min(done.from, done.to);
            const end = Math.max(done.from, done.to);
            if (end - start >= MIN_CLIP_SECONDS) {
                const kept = regions.filter(r => r.end <= start || r.start >= end);
                kept.push({ start, end });
                kept.sort((a, b) => a.start - b.start);
                regions = kept;
                selected = regions.findIndex(r => r.start === start);
                notifyRegions();
                scheduleRender(0);
            }
        }

        isDirty = true;
    }

    // ── drawing ──────────────────────────────────────────────────────────────

    function frame() {
        if (document.hidden) {
            return;
        }

        meter.db = Math.max(METER_FLOOR_DB - 6, meter.db - METER_FALL_DB_PER_FRAME);
        drawMeter();
        if (isDirty || player || recording) {
            isDirty = false;
            drawTake();
            drawOut();
        }
    }

    function prepare(canvas) {
        if (!canvas) {
            return null;
        }

        const ratio = window.devicePixelRatio || 1;
        const width = Math.max(1, Math.round(canvas.clientWidth * ratio));
        const height = Math.max(1, Math.round(canvas.clientHeight * ratio));
        if (canvas.width !== width || canvas.height !== height) {
            canvas.width = width;
            canvas.height = height;
        }

        const g = canvas.getContext('2d');
        g.setTransform(ratio, 0, 0, ratio, 0, 0);
        g.clearRect(0, 0, canvas.clientWidth, canvas.clientHeight);
        return { g, w: canvas.clientWidth, h: canvas.clientHeight, ratio };
    }

    // Min and max per pixel column of samples [from, to), kept until the samples, range or width change.
    function columnsOf(name, samples, from, to, width) {
        const key = `${width}|${samples.length}|${from}|${to}`;
        const cached = cache.get(name);
        if (cached?.key === key) {
            return cached.columns;
        }

        const columns = new Float32Array(width * 2);
        const step = (to - from) / width;
        for (let c = 0; c < width; c++) {
            let low = 0, high = 0;
            const first = from + Math.floor(c * step);
            const last = Math.max(first + 1, from + Math.floor((c + 1) * step));
            for (let i = first; i < last && i < samples.length; i++) {
                const v = samples[i];
                if (v < low) {
                    low = v;
                }

                if (v > high) {
                    high = v;
                }
            }

            columns[c * 2] = low;
            columns[c * 2 + 1] = high;
        }

        cache.set(name, { key, columns });
        return columns;
    }

    function wave(g, columns, x0, x1, h, colour) {
        const middle = h / 2;
        g.fillStyle = colour;
        for (let c = Math.max(0, Math.floor(x0)); c < Math.min(columns.length / 2, Math.ceil(x1)); c++) {
            const top = middle - columns[c * 2 + 1] * middle * 0.95;
            const bottom = middle - columns[c * 2] * middle * 0.95;
            g.fillRect(c, top, 1, Math.max(1, bottom - top));
        }
    }

    function drawTake() {
        const canvas = byId('sfx-take');
        const prepared = prepare(canvas);
        if (!prepared) {
            return;
        }

        const { g, w, h } = prepared;
        g.strokeStyle = colours.line;
        g.beginPath();
        g.moveTo(0, h / 2 + 0.5);
        g.lineTo(w, h / 2 + 0.5);
        g.stroke();
        if (recording) {
            drawRecording(g, w, h);
            return;
        }

        if (!take) {
            label(g, 'press r or ● rec, make the sound, press r again', w / 2, h / 2 - 10, colours.dim, 'center');
            return;
        }

        const v = viewOf();
        const span = v.to - v.from;
        const xAt = t => (t - v.from) / span * w;
        const columns = columnsOf('take', take.samples, Math.floor(v.from * take.rate), Math.ceil(v.to * take.rate), Math.round(w));
        wave(g, columns, 0, w, h, colours.dim2);
        regions.forEach((region, i) => {
            const x0 = xAt(region.start);
            const x1 = xAt(region.end);
            if (x1 < 0 || x0 > w) {
                return;
            }

            const isSelected = i === selected;
            g.fillStyle = isSelected ? colours.accentWash : colours.wash;
            g.fillRect(x0, 0, x1 - x0, h);
            wave(g, columns, x0, x1, h, isSelected ? colours.accent : colours.text);
            g.fillStyle = isSelected ? colours.bright : colours.dim;
            g.fillRect(x0, 0, 1, h);
            g.fillRect(x1 - 1, 0, 1, h);
            if (isSelected || hover === `${i}start`) {
                grip(g, x0, h, hover === `${i}start`);
            }

            if (isSelected || hover === `${i}end`) {
                grip(g, x1 - 1, h, hover === `${i}end`);
            }

            label(g, String(i + 1).padStart(2, '0'), Math.max(4, x0 + 4), 12, isSelected ? colours.bright : colours.dim, 'left');
        });
        if (drag?.kind === 'new') {
            const x0 = xAt(Math.min(drag.from, drag.to));
            const x1 = xAt(Math.max(drag.from, drag.to));
            g.fillStyle = colours.accentWash;
            g.fillRect(x0, 0, x1 - x0, h);
            g.strokeStyle = colours.accent;
            g.setLineDash([3, 3]);
            g.strokeRect(x0 + 0.5, 0.5, x1 - x0 - 1, h - 1);
            g.setLineDash([]);
        }

        ruler(g, w, h, v.from, v.to);
        if (view) {
            const total = duration();
            g.fillStyle = colours.line;
            g.fillRect(0, h - 2, w, 2);
            g.fillStyle = colours.accent;
            g.fillRect(v.from / total * w, h - 2, Math.max(2, span / total * w), 2);
            label(g, `zoom ×${(total / span).toFixed(1)}`, w - 6, 12, colours.dim, 'right');
        }

        if (player?.which === 'raw') {
            const t = player.offset + playedFraction() * player.seconds;
            g.fillStyle = colours.bright;
            g.fillRect(xAt(t), 0, 1, h);
        }
    }

    function drawRecording(g, w, h) {
        const length = recording.length;
        const seconds = Math.max(RECORDING_MIN_VIEW_SECONDS, length / ctx.sampleRate + 1);
        const perColumn = seconds * ctx.sampleRate / RECORDING_PEAK_SAMPLES / w;
        const middle = h / 2;
        const { lows, highs } = recording;
        g.fillStyle = colours.accent;
        let column = 0;
        for (let from = 0; from < lows.length; column++) {
            const to = Math.min(lows.length, Math.max(from + 1, Math.round((column + 1) * perColumn)));
            let low = 0, high = 0;
            for (let i = from; i < to; i++) {
                low = Math.min(low, lows[i]);
                high = Math.max(high, highs[i]);
            }

            g.fillRect(column, middle - high * middle * 0.95, 1, Math.max(1, (high - low) * middle * 0.95));
            from = to;
        }

        g.fillRect(column, 0, 1, h);
        ruler(g, w, h, 0, seconds);
        label(g, `● REC  ${(length / ctx.sampleRate).toFixed(1)} s`, 8, 14, colours.accent, 'left');
    }

    function grip(g, x, h, isHot) {
        g.fillStyle = isHot ? colours.bright : colours.accent;
        g.fillRect(x - 2, h / 2 - 9, 5, 18);
    }

    function ruler(g, w, h, from, to) {
        const span = to - from;
        const steps = [0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10];
        const step = steps.find(s => span / s <= 12) ?? 10;
        const digits = step < 0.1 ? 2 : step < 1 ? 1 : 0;
        g.fillStyle = colours.dim;
        g.font = '10px ' + colours.font;
        g.textAlign = 'left';
        for (let t = Math.ceil(from / step) * step; t < to; t += step) {
            if (t <= from + 1e-9) {
                continue;
            }

            const x = Math.round((t - from) / span * w);
            g.fillRect(x, h - 5, 1, 5);
            g.fillText(`${t.toFixed(digits)}s`, x + 3, h - 3);
        }
    }

    function label(g, text, x, y, colour, align) {
        g.fillStyle = colour;
        g.font = '11px ' + colours.font;
        g.textAlign = align;
        g.fillText(text, x, y);
    }

    function drawOut() {
        const prepared = prepare(byId('sfx-out'));
        if (!prepared) {
            return;
        }

        const { g, w, h, ratio } = prepared;
        if (!rendered || selected < 0) {
            g.strokeStyle = colours.line;
            g.beginPath();
            g.moveTo(0, h / 2 + 0.5);
            g.lineTo(w, h / 2 + 0.5);
            g.stroke();
            label(g, take ? (isRendering ? 'rendering…' : 'pick or drag a clip on the take above') : '', w / 2, h / 2 - 8, colours.dim, 'center');
            return;
        }

        const seconds = rendered.samples.length / rendered.rate;
        if (outView === 'spectrum') {
            g.drawImage(spectrogram(Math.round(w * ratio), Math.round(h * ratio)), 0, 0, w, h);
            [100, 1000, 10000].forEach(hz => {
                const y = h - Math.log(hz / SPECTROGRAM_LOW_HZ) / Math.log(SPECTROGRAM_HIGH_HZ / SPECTROGRAM_LOW_HZ) * h;
                g.fillStyle = colours.line;
                g.fillRect(0, y, w, 1);
                label(g, hz >= 1000 ? `${hz / 1000}k` : String(hz), 4, y - 2, colours.dim2, 'left');
            });
        } else {
            g.strokeStyle = colours.line;
            g.beginPath();
            g.moveTo(0, h / 2 + 0.5);
            g.lineTo(w, h / 2 + 0.5);
            g.stroke();
            const columns = columnsOf('out', rendered.samples, 0, rendered.samples.length, Math.round(w));
            wave(g, columns, 0, w, h, isRendering ? colours.dim : colours.accent);
        }

        ruler(g, w, h, 0, seconds);
        if (player?.which === 'fx') {
            g.fillStyle = colours.bright;
            g.fillRect(playedFraction() * w, 0, 1, h);
        }
    }

    // The processed clip as frequency over time on a log axis, brightness by level over the clip's loudest 80 dB.
    function spectrogram(width, height) {
        const key = `${width}|${height}|${rendered.samples.length}`;
        const cached = cache.get('spectrogram');
        if (cached?.key === key) {
            return cached.canvas;
        }

        const samples = rendered.samples;
        const n = SPECTROGRAM_FRAME;
        const window = new Float64Array(n);
        for (let i = 0; i < n; i++) {
            window[i] = 0.5 - 0.5 * Math.cos(2 * Math.PI * i / n);
        }

        const bins = n / 2;
        const columns = Math.max(1, width);
        const levels = new Float32Array(columns * bins);
        const re = new Float64Array(n), im = new Float64Array(n);
        let loudest = -Infinity;
        for (let c = 0; c < columns; c++) {
            const centre = Math.round((c + 0.5) / columns * samples.length);
            for (let i = 0; i < n; i++) {
                const at = centre - n / 2 + i;
                re[i] = at >= 0 && at < samples.length ? samples[at] * window[i] : 0;
                im[i] = 0;
            }

            fft(re, im, false);
            for (let b = 0; b < bins; b++) {
                const db = 20 * Math.log10(Math.hypot(re[b], im[b]) + 1e-9);
                levels[c * bins + b] = db;
                loudest = Math.max(loudest, db);
            }
        }

        const canvas = document.createElement('canvas');
        canvas.width = columns;
        canvas.height = Math.max(1, height);
        const g = canvas.getContext('2d');
        const image = g.createImageData(columns, canvas.height);
        const [r, gr, b] = rgbOf(colours.accent);
        const hzPerBin = rendered.rate / n;
        const span = Math.log(SPECTROGRAM_HIGH_HZ / SPECTROGRAM_LOW_HZ);
        for (let y = 0; y < canvas.height; y++) {
            const hz = SPECTROGRAM_LOW_HZ * Math.exp((1 - y / canvas.height) * span);
            const bin = Math.min(bins - 1, Math.round(hz / hzPerBin));
            for (let c = 0; c < columns; c++) {
                const level = Math.max(0, Math.min(1, (levels[c * bins + bin] - loudest + SPECTROGRAM_RANGE_DB) / SPECTROGRAM_RANGE_DB));
                const o = (y * columns + c) * 4;
                image.data[o] = r;
                image.data[o + 1] = gr;
                image.data[o + 2] = b;
                image.data[o + 3] = Math.round(255 * level ** 1.6);
            }
        }

        g.putImageData(image, 0, 0);
        cache.set('spectrogram', { key, canvas });
        return canvas;
    }


    function drawMeter() {
        const prepared = prepare(byId('sfx-meter'));
        if (!prepared) {
            return;
        }

        const { g, w, h } = prepared;
        const bar = w - 64;
        const fraction = db => Math.max(0, Math.min(1, (db - METER_FLOOR_DB) / -METER_FLOOR_DB));
        g.fillStyle = colours.line;
        g.fillRect(0, h / 2 - 3, bar, 6);
        const isClipping = performance.now() - meter.clipAt < CLIP_SHOW_MS;
        g.fillStyle = isClipping ? colours.red : colours.accent;
        g.fillRect(0, h / 2 - 3, bar * fraction(meter.db), 6);
        g.fillStyle = isClipping ? colours.red : colours.bright;
        g.fillRect(Math.max(0, bar * fraction(meter.hold) - 1), h / 2 - 5, 2, 10);
        [-24, -12, -6].forEach(db => {
            g.fillStyle = colours.bg;
            g.fillRect(Math.round(bar * fraction(db)), h / 2 - 3, 1, 6);
        });
        const shown = meter.hold <= METER_FLOOR_DB ? '-∞' : meter.hold.toFixed(1);
        label(g, isClipping ? 'CLIP' : `${shown} dB`, w, h / 2 + 4, isClipping ? colours.red : colours.text, 'right');
    }

    function readColours() {
        const css = getComputedStyle(document.documentElement);
        const v = name => css.getPropertyValue(name).trim();
        return {
            accent: v('--accent'), bright: v('--bright'), text: v('--text'), dim: v('--dim'), dim2: v('--dim2'), line: v('--line'),
            red: v('--red'), bg: v('--bg'), font: v('--font'), accentWash: `rgba(${rgbOf(v('--accent')).join(', ')}, .13)`, wash: 'rgba(255, 255, 255, .035)',
        };
    }

    function rgbOf(hex) {
        const match = /^#?([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(hex);
        return match ? [parseInt(match[1], 16), parseInt(match[2], 16), parseInt(match[3], 16)] : [159, 180, 212];
    }

    function byId(id) {
        return document.getElementById(id);
    }

    function state() {
        return {
            hasTake: !!take, regions: regions.length, selected, isRecording: !!recording, playing: player?.which ?? '', rendered: rendered?.samples.length ?? 0,
            isRendering, isLooping, outView, view, contextRate: ctx?.sampleRate ?? 0,
        };
    }

    return {
        open, useDevice, close, toggleRecord, stopRecord, adopt, loadTake, clearTake, setRegions, setRecipe, select, setLoop, setOutView, play, audition, stopPlay, scrollChat,
        focusBox, renderRegion, renderSamples, state, loadForExport, renderForExport,
    };
})();
