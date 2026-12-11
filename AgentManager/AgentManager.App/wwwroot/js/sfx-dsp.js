// The SFX recorder's per-sample effects (sfx.js renders with them): pure functions on Float32Arrays, loaded both by the
// page and by sfx-worker.js, which runs `prepare` off the page's thread. `prepare` is every stage before the Web Audio
// graph; `polish` the peak, tail and fade after it. Knob ids are SfxKnobs.All's (a contract).
self.sfxDsp = (() => {
    const MIN_FADE_IN_SECONDS = 0.003;
    const SOURCE_FADE_OUT_SECONDS = 0.008;
    const TAIL_FLOOR_DB = -66;
    const RENDER_SEED = 1337;
    const STFT_FRAME = 2048;
    const STFT_HOP = 512;

    const NEUTRAL = {
        gate: -90, denoise: 0, lowCut: 60, fadeIn: 3, fadeOut: 15, pitch: 0, tape: 0, length: 1, throat: 0, bend: 0, wobble: 0, wobbleHz: 5,
        voice: 1, sub: 0, throats: 0, spread: 18, growl: 0, growlHz: 40, fry: 0, fryHz: 30, rasp: 0, drive: 0, crush: 0, low: 0, mid: 0,
        high: 0, air: 20000, squash: 0, reverb: 0, room: 1.2, echo: 0, echoTime: 220, reverse: 0, peak: -3, vary: 1,
    };

    function prepare(input, rate, r, extras) {
        const k = id => Number(r?.[id] ?? NEUTRAL[id] ?? 0);
        const random = seeded(extras?.seed ?? RENDER_SEED);
        let x = Float32Array.from(input);
        fade(x, rate, Math.max(MIN_FADE_IN_SECONDS, k('fadeIn') / 1000), SOURCE_FADE_OUT_SECONDS);
        if (k('reverse') >= 0.5) {
            x.reverse();
        }

        x = biquad(x, 'hp', k('lowCut'), 0.707, rate);
        if (k('denoise') > 0) {
            x = denoise(x, k('denoise'), extras?.noise ?? noiseProfile(x));
        }

        if (k('gate') > -89.5) {
            x = gate(x, rate, k('gate'));
        }

        const p = 2 ** ((k('pitch') + (extras?.pitchOffset ?? 0)) / 12);
        const throat = 2 ** (k('throat') / 12);
        const length = k('tape') >= 0.5 ? 1 / p : k('length');
        // PSOLA moves the pitch and keeps the throat; the shift after it moves both. Together: pitch p, throat p * throat.
        const base = Math.abs(throat - 1) > 1e-4 ? psola(x, 1 / throat, rate) : x;
        const voice = shift(base, p * throat, length, rate);
        let mix = new Float32Array(voice.length + Math.ceil(0.03 * rate));
        add(mix, voice, k('voice'), 0);
        if (k('sub') > 0) {
            add(mix, shift(base, p * throat / 2, length, rate), k('sub') * 0.8, 0);
        }

        if (k('throats') > 0) {
            const cents = k('spread');
            add(mix, resample(voice, 2 ** (cents / 1200), rate), k('throats') * 0.6, Math.round(0.011 * rate));
            add(mix, resample(voice, 2 ** (-cents / 1200), rate), k('throats') * 0.6, Math.round(0.017 * rate));
        }

        if (k('bend') !== 0) {
            mix = bend(mix, k('bend'), rate);
        }

        if (k('wobble') > 0) {
            mix = vibrato(mix, rate, k('wobble'), k('wobbleHz'), random);
        }

        const modulator = mix;
        if (k('growl') > 0) {
            mix = growl(mix, rate, k('growl'), k('growlHz'), random);
        }

        if (k('fry') > 0) {
            mix = fry(mix, rate, k('fry'), k('fryHz'), random);
        }

        if (k('rasp') > 0) {
            add(mix, rasp(modulator, rate, random), k('rasp'), 0);
        }

        if (k('crush') > 0) {
            mix = crush(mix, k('crush'));
        }

        return mix;
    }

    function seeded(seed) {
        let s = seed;
        return () => {
            s = (s + 0x6D2B79F5) | 0;
            let t = Math.imul(s ^ (s >>> 15), 1 | s);
            t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
            return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
        };
    }

    // RBJ cookbook biquad over a whole buffer.
    function biquad(x, type, frequency, q, rate) {
        const w = 2 * Math.PI * Math.min(frequency, rate * 0.49) / rate;
        const cos = Math.cos(w);
        const alpha = Math.sin(w) / (2 * q);
        let b0, b1, b2;
        if (type === 'lp') {
            b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = (1 - cos) / 2;
        } else if (type === 'hp') {
            b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = (1 + cos) / 2;
        } else {
            b0 = alpha; b1 = 0; b2 = -alpha;
        }

        const a0 = 1 + alpha;
        const a1 = -2 * cos / a0;
        const a2 = (1 - alpha) / a0;
        b0 /= a0; b1 /= a0; b2 /= a0;
        const y = new Float32Array(x.length);
        let x1 = 0, x2 = 0, y1 = 0, y2 = 0;
        for (let i = 0; i < x.length; i++) {
            const v = x[i];
            const out = b0 * v + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            x2 = x1; x1 = v; y2 = y1; y1 = out;
            y[i] = out;
        }

        return y;
    }

    function cubicAt(x, position) {
        const last = x.length - 1;
        const j = Math.floor(position);
        const t = position - j;
        const p0 = x[Math.max(0, j - 1)], p1 = x[Math.min(last, j)], p2 = x[Math.min(last, j + 1)], p3 = x[Math.min(last, j + 2)];
        return p1 + 0.5 * t * (p2 - p0 + t * (2 * p0 - 5 * p1 + 4 * p2 - p3 + t * (3 * (p1 - p2) + p3 - p0)));
    }

    // Looks a few milliseconds ahead, so a word's first consonant is open before it arrives.
    function gate(x, rate, thresholdDb) {
        const threshold = 10 ** (thresholdDb / 20);
        const attack = Math.exp(-1 / (0.0005 * rate));
        const release = Math.exp(-1 / (0.04 * rate));
        const opening = Math.exp(-1 / (0.002 * rate));
        const closing = Math.exp(-1 / (0.05 * rate));
        const hold = Math.round(0.06 * rate);
        const look = Math.round(0.004 * rate);
        const gains = new Float32Array(x.length);
        let envelope = 0, g = 0, held = 0;
        for (let i = 0; i < x.length; i++) {
            const a = Math.abs(x[i]);
            envelope = a > envelope ? attack * envelope + (1 - attack) * a : release * envelope + (1 - release) * a;
            held = envelope > threshold ? hold : Math.max(0, held - 1);
            const target = held > 0 ? 1 : 0;
            g = target > g ? opening * g + (1 - opening) * target : closing * g + (1 - closing) * target;
            gains[i] = g;
        }

        const y = new Float32Array(x.length);
        for (let i = 0; i < x.length; i++) {
            y[i] = x[i] * gains[Math.min(x.length - 1, i + look)];
        }

        return y;
    }

    function fft(re, im, isInverse) {
        const n = re.length;
        for (let i = 1, j = 0; i < n; i++) {
            let bit = n >> 1;
            for (; j & bit; bit >>= 1) {
                j ^= bit;
            }

            j ^= bit;
            if (i < j) {
                [re[i], re[j]] = [re[j], re[i]];
                [im[i], im[j]] = [im[j], im[i]];
            }
        }

        for (let size = 2; size <= n; size <<= 1) {
            const angle = (isInverse ? 2 : -2) * Math.PI / size;
            const wr = Math.cos(angle), wi = Math.sin(angle);
            const half = size >> 1;
            for (let i = 0; i < n; i += size) {
                let cr = 1, ci = 0;
                for (let k = 0; k < half; k++) {
                    const a = i + k, b = a + half;
                    const tr = re[b] * cr - im[b] * ci;
                    const ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                    const next = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = next;
                }
            }
        }

        if (isInverse) {
            for (let i = 0; i < n; i++) {
                re[i] /= n;
                im[i] /= n;
            }
        }
    }

    function sqrtHann(n) {
        const w = new Float64Array(n);
        for (let i = 0; i < n; i++) {
            w[i] = Math.sqrt(0.5 - 0.5 * Math.cos(2 * Math.PI * i / n));
        }

        return w;
    }

    // The take's own room: the mean spectrum of its quietest frames (at least eight, a seventh of them at most).
    function noiseProfile(x) {
        if (x.length < STFT_FRAME * 2) {
            return null;
        }

        const frames = [];
        for (let at = 0; at + STFT_FRAME <= x.length; at += STFT_HOP) {
            let power = 0;
            for (let i = at; i < at + STFT_FRAME; i += 4) {
                power += x[i] * x[i];
            }

            frames.push({ at, power });
        }

        frames.sort((a, b) => a.power - b.power);
        const quiet = frames.slice(0, Math.max(8, Math.floor(frames.length / 7)));
        const window = sqrtHann(STFT_FRAME);
        const profile = new Float64Array(STFT_FRAME / 2 + 1);
        const re = new Float64Array(STFT_FRAME), im = new Float64Array(STFT_FRAME);
        for (const { at } of quiet) {
            for (let i = 0; i < STFT_FRAME; i++) {
                re[i] = x[at + i] * window[i];
                im[i] = 0;
            }

            fft(re, im, false);
            for (let b = 0; b < profile.length; b++) {
                profile[b] += Math.hypot(re[b], im[b]) / quiet.length;
            }
        }

        return profile;
    }

    // Spectral subtraction against the noise print, over-subtracting as the knob rises, with a floor and a slow release
    // per band so the leftover hiss does not twinkle.
    function denoise(x, amount, profile) {
        if (!profile) {
            return x;
        }

        const n = STFT_FRAME;
        const pad = n;
        const padded = new Float32Array(x.length + 2 * pad);
        padded.set(x, pad);
        const out = new Float64Array(padded.length);
        const weight = new Float64Array(padded.length);
        const window = sqrtHann(n);
        const over = 1 + 3 * amount;
        const floor = 10 ** (-(6 + 24 * amount) / 20);
        const previous = new Float64Array(n / 2 + 1).fill(1);
        const re = new Float64Array(n), im = new Float64Array(n);
        for (let at = 0; at + n <= padded.length; at += STFT_HOP) {
            for (let i = 0; i < n; i++) {
                re[i] = padded[at + i] * window[i];
                im[i] = 0;
            }

            fft(re, im, false);
            for (let b = 0; b <= n / 2; b++) {
                const magnitude = Math.hypot(re[b], im[b]) + 1e-12;
                let g = Math.max(floor, 1 - over * profile[b] / magnitude);
                g = Math.max(g, previous[b] * 0.7);
                previous[b] = g;
                re[b] *= g;
                im[b] *= g;
                if (b > 0 && b < n / 2) {
                    re[n - b] *= g;
                    im[n - b] *= g;
                }
            }

            fft(re, im, true);
            for (let i = 0; i < n; i++) {
                out[at + i] += re[i] * window[i];
                weight[at + i] += window[i] * window[i];
            }
        }

        const y = new Float32Array(x.length);
        for (let i = 0; i < x.length; i++) {
            const w = weight[pad + i];
            y[i] = w > 1e-6 ? out[pad + i] / w : 0;
        }

        return y;
    }

    // Pitch by p and length by `length`, as WSOLA to length * p and then a resample by p: the throat moves with the
    // pitch. With length = 1 / p (tape) the WSOLA pass is skipped and it is a pure varispeed.
    function shift(x, p, length, rate) {
        const stretched = wsola(x, length * p, rate);
        return Math.abs(p - 1) < 1e-4 ? stretched : resample(stretched, p, rate);
    }

    // Waveform-similarity overlap-add: 46 ms Hann frames at half overlap, each placed where it best continues the last
    // one within ±10 ms. The search compares every fourth sample, which costs nothing audible on a voice.
    function wsola(x, factor, rate) {
        if (Math.abs(factor - 1) < 1e-3 || x.length === 0) {
            return Float32Array.from(x);
        }

        const frame = Math.round(0.046 * rate) & ~1;
        const hop = frame >> 1;
        const analysisHop = hop / factor;
        const tolerance = Math.round(0.01 * rate);
        const pad = tolerance + frame;
        const padded = new Float32Array(x.length + 2 * pad + frame);
        padded.set(x, pad);
        const outLength = Math.ceil(x.length * factor);
        const y = new Float32Array(outLength + frame);
        const weight = new Float32Array(outLength + frame);
        const window = new Float32Array(frame);
        for (let i = 0; i < frame; i++) {
            window[i] = 0.5 - 0.5 * Math.cos(2 * Math.PI * i / frame);
        }

        let previous = pad;
        for (let k = 0, at = 0; at < outLength; k++, at += hop) {
            const nominal = Math.min(padded.length - frame - tolerance - 1, pad + Math.round(k * analysisHop));
            let best = nominal;
            if (k > 0) {
                const natural = previous + hop;
                let bestScore = -Infinity;
                for (let candidate = nominal - tolerance; candidate <= nominal + tolerance; candidate += 2) {
                    let dot = 0, energy = 1e-9;
                    for (let j = 0; j < hop; j += 4) {
                        const c = padded[candidate + j];
                        dot += c * padded[natural + j];
                        energy += c * c;
                    }

                    const score = dot / Math.sqrt(energy);
                    if (score > bestScore) {
                        bestScore = score;
                        best = candidate;
                    }
                }
            }

            for (let i = 0; i < frame; i++) {
                y[at + i] += padded[best + i] * window[i];
                weight[at + i] += window[i];
            }

            previous = best;
        }

        const out = new Float32Array(outLength);
        for (let i = 0; i < outLength; i++) {
            out[i] = weight[i] > 1e-3 ? y[i] / weight[i] : 0;
        }

        return out;
    }

    // Reads x at `speed` samples per sample (speed below 1 lowers and lengthens), with cubic interpolation; going up,
    // a low-pass first keeps what would fold over the new Nyquist out.
    function resample(x, speed, rate) {
        const source = speed > 1 ? antiAlias(x, speed, rate) : x;
        const n = Math.max(0, Math.floor((source.length - 1) / speed));
        const y = new Float32Array(n);
        for (let i = 0; i < n; i++) {
            y[i] = cubicAt(source, i * speed);
        }

        return y;
    }

    function antiAlias(x, speed, rate) {
        const cutoff = 0.45 * rate / speed;
        return biquad(biquad(x, 'lp', cutoff, 0.707, rate), 'lp', cutoff, 0.707, rate);
    }

    // The voice's period every 10 ms, 0 where it is not voiced: normalised autocorrelation on a 12 kHz copy, taking the
    // shortest lag near the best (so an octave error goes up, not down), median-smoothed over five frames.
    function pitchTrack(x, rate) {
        const decimation = 4;
        const low = biquad(biquad(x, 'lp', rate / decimation * 0.45, 0.707, rate), 'lp', rate / decimation * 0.45, 0.707, rate);
        const r = rate / decimation;
        const y = new Float32Array(Math.floor(low.length / decimation));
        for (let i = 0; i < y.length; i++) {
            y[i] = low[i * decimation];
        }

        const window = Math.round(0.04 * r);
        const hop = Math.round(0.01 * r);
        const minLag = Math.floor(r / 500);
        const maxLag = Math.ceil(r / 60);
        let loudest = 0;
        for (let i = 0; i < y.length; i++) {
            loudest = Math.max(loudest, Math.abs(y[i]));
        }

        const quiet = (loudest * 0.03) ** 2 * window;
        const count = Math.ceil(y.length / hop);
        const raw = new Float32Array(count);
        const scores = new Float32Array(maxLag + 2);
        for (let f = 0; f < count; f++) {
            const start = Math.min(Math.max(0, f * hop - (window >> 1)), Math.max(0, y.length - window - maxLag - 1));
            let energy = 0;
            for (let i = 0; i < window; i++) {
                energy += y[start + i] * y[start + i];
            }

            if (energy < quiet || start + window + maxLag >= y.length) {
                continue;
            }

            let best = 0;
            for (let lag = minLag; lag <= maxLag; lag++) {
                let dot = 0, lagged = 0;
                for (let i = 0; i < window; i++) {
                    const v = y[start + i + lag];
                    dot += y[start + i] * v;
                    lagged += v * v;
                }

                scores[lag] = dot / Math.sqrt(energy * lagged + 1e-12);
                best = Math.max(best, scores[lag]);
            }

            if (best < 0.5) {
                continue;
            }

            for (let lag = minLag + 1; lag < maxLag; lag++) {
                if (scores[lag] >= 0.85 * best && scores[lag] >= scores[lag - 1] && scores[lag] >= scores[lag + 1]) {
                    const a = scores[lag - 1], b = scores[lag], c = scores[lag + 1];
                    const shiftBy = (a - c) / (2 * (a - 2 * b + c) || 1);
                    raw[f] = (lag + Math.max(-0.5, Math.min(0.5, shiftBy))) * decimation;
                    break;
                }
            }
        }

        const periods = new Float32Array(count);
        for (let f = 0; f < count; f++) {
            if (raw[f] === 0) {
                continue;
            }

            const around = [];
            for (let g = Math.max(0, f - 2); g <= Math.min(count - 1, f + 2); g++) {
                if (raw[g] > 0) {
                    around.push(raw[g]);
                }
            }

            around.sort((a, b) => a - b);
            periods[f] = around[around.length >> 1];
        }

        return { hop: hop * decimation, periods };
    }

    // TD-PSOLA: two-period Hann grains cut at pitch marks and laid at a new spacing, which moves the pitch and leaves the
    // throat where it was. Unvoiced stretches are copied through at a fixed 10 ms spacing.
    function psola(x, factor, rate) {
        if (Math.abs(factor - 1) < 1e-3 || x.length === 0) {
            return Float32Array.from(x);
        }

        const track = pitchTrack(x, rate);
        const unvoiced = Math.round(0.01 * rate);
        const periodAt = i => track.periods[Math.min(track.periods.length - 1, Math.floor(i / track.hop))] || 0;
        const marks = [];
        for (let at = 0; at < x.length;) {
            const voiced = periodAt(at);
            const period = Math.max(16, Math.round(voiced || unvoiced));
            let mark = at;
            if (voiced) {
                const reach = Math.round(period / 5);
                let best = -Infinity;
                for (let i = Math.max(0, at - reach); i <= Math.min(x.length - 1, at + reach); i++) {
                    if (x[i] > best) {
                        best = x[i];
                        mark = i;
                    }
                }
            }

            marks.push({ at: mark, period, isVoiced: voiced > 0 });
            at = Math.max(at + 1, mark + period);
        }

        const longest = marks.reduce((m, mark) => Math.max(m, mark.period), 0);
        const y = new Float32Array(x.length + 2 * longest);
        const weight = new Float32Array(y.length);
        let m = 0;
        for (let t = marks[0].at; t < x.length;) {
            while (m + 1 < marks.length && Math.abs(marks[m + 1].at - t) <= Math.abs(marks[m].at - t)) {
                m++;
            }

            const { at, period, isVoiced } = marks[m];
            for (let k = -period; k < period; k++) {
                const from = at + k;
                const to = t + k;
                if (from < 0 || from >= x.length || to < 0 || to >= y.length) {
                    continue;
                }

                const w = 0.5 - 0.5 * Math.cos(Math.PI * (k + period) / period);
                y[to] += x[from] * w;
                weight[to] += w;
            }

            t += isVoiced ? Math.max(8, Math.round(period / factor)) : period;
        }

        const out = new Float32Array(x.length);
        for (let i = 0; i < x.length; i++) {
            out[i] = y[i] / Math.max(1, weight[i]);
        }

        return out;
    }

    // A glide: the reading speed moves from 1 to 2^(semitones/12) across the clip.
    function bend(x, semitones, rate) {
        const top = 2 ** (Math.max(0, semitones) / 12);
        const source = top > 1 ? antiAlias(x, top, rate) : x;
        const n = source.length;
        const y = new Float32Array(Math.ceil(n * Math.max(1, 2 ** (-semitones / 12))) + 4);
        let written = 0;
        for (let position = 0; position < n - 1 && written < y.length; written++) {
            y[written] = cubicAt(source, position);
            position += 2 ** (semitones * (position / n) / 12);
        }

        return y.subarray(0, written);
    }

    // Vibrato from a moving delay; its rate wanders a little so it shakes like a voice, not a synth.
    function vibrato(x, rate, cents, hz, random) {
        const deviation = 2 ** (cents / 1200) - 1;
        const amplitude = deviation / (2 * Math.PI * hz) * rate;
        const base = amplitude + 2;
        const settle = Math.exp(-1 / (0.15 * rate));
        const y = new Float32Array(x.length);
        let phase = 0, wander = 0, target = 0;
        for (let i = 0; i < x.length; i++) {
            if (i % 4800 === 0) {
                target = random() * 2 - 1;
            }

            wander = settle * wander + (1 - settle) * target;
            phase += 2 * Math.PI * hz * (1 + 0.1 * wander) / rate;
            const position = i - base - amplitude * Math.sin(phase);
            y[i] = position < 0 ? 0 : cubicAt(x, position);
        }

        return y;
    }

    // A tremolo in the audio range, its rate wandering a little so it is a throat, not a machine.
    function growl(x, rate, depth, hz, random) {
        const y = new Float32Array(x.length);
        const settle = Math.exp(-1 / (0.06 * rate));
        const compensate = 1 / (1 - depth / 2);
        let phase = 0, wander = 0, target = 0;
        for (let i = 0; i < x.length; i++) {
            if (i % 2400 === 0) {
                target = random() * 2 - 1;
            }

            wander = settle * wander + (1 - settle) * target;
            phase += 2 * Math.PI * hz * (1 + 0.15 * wander) / rate;
            y[i] = x[i] * (1 - depth * (0.5 - 0.5 * Math.sin(phase))) * compensate;
        }

        return y;
    }

    // Creaky voice: the sound gated by ragged glottal pulses, each period and height jittered.
    function fry(x, rate, depth, hz, random) {
        const pulses = new Float32Array(x.length);
        const attack = Math.max(1, Math.round(0.0008 * rate));
        for (let t = 0; t < x.length;) {
            const period = Math.max(attack + 1, Math.round(rate / hz * (1 + 0.35 * (random() * 2 - 1))));
            const height = 0.55 + 0.45 * random();
            const decay = period * 0.3;
            for (let i = 0; i < period && t + i < x.length; i++) {
                pulses[t + i] = i < attack ? height * i / attack : height * Math.exp(-(i - attack) / decay);
            }

            t += period;
        }

        let power = 0;
        for (let i = 0; i < pulses.length; i++) {
            power += pulses[i] * pulses[i];
        }

        const lift = Math.min(4, 1 / Math.sqrt(power / Math.max(1, pulses.length) + 1e-9));
        const y = new Float32Array(x.length);
        for (let i = 0; i < x.length; i++) {
            y[i] = x[i] * ((1 - depth) + depth * pulses[i] * lift);
        }

        return y;
    }

    // A noise vocoder: breath noise in sixteen bands, each following the voice's own level in that band, so the hiss
    // carries the vowels. Weighted toward the top, where rasp lives; levelled to the voice.
    function rasp(voice, rate, random) {
        const n = voice.length;
        const noise = new Float32Array(n);
        for (let i = 0; i < n; i++) {
            noise[i] = random() * 2 - 1;
        }

        const bands = 16;
        const low = 250;
        const high = Math.min(9500, rate * 0.45);
        const q = 4.5;
        const follow = Math.exp(-1 / (0.005 * rate));
        const out = new Float32Array(n);
        for (let b = 0; b < bands; b++) {
            const centre = low * (high / low) ** (b / (bands - 1));
            const band = biquad(biquad(voice, 'bp', centre, q, rate), 'bp', centre, q, rate);
            const carrier = biquad(biquad(noise, 'bp', centre, q, rate), 'bp', centre, q, rate);
            const weight = (centre / 1000) ** 0.35;
            let envelope = 0;
            for (let i = 0; i < n; i++) {
                envelope = follow * envelope + (1 - follow) * Math.abs(band[i]);
                out[i] += carrier[i] * envelope * weight;
            }
        }

        const target = rms(voice);
        const got = rms(out);
        if (got > 1e-9) {
            const gain = target / got;
            for (let i = 0; i < n; i++) {
                out[i] *= gain;
            }
        }

        return out;
    }

    function crush(x, amount) {
        const levels = 2 ** (16 - 12 * amount) / 2;
        const hold = 1 + Math.floor(amount * 9);
        const y = new Float32Array(x.length);
        let held = 0;
        for (let i = 0; i < x.length; i++) {
            if (i % hold === 0) {
                held = x[i];
            }

            y[i] = Math.round(held * levels) / levels;
        }

        return y;
    }

    function rms(x) {
        let sum = 0;
        for (let i = 0; i < x.length; i++) {
            sum += x[i] * x[i];
        }

        return Math.sqrt(sum / Math.max(1, x.length));
    }

    function add(into, x, gain, offset) {
        const n = Math.min(x.length, into.length - offset);
        for (let i = 0; i < n; i++) {
            into[offset + i] += x[i] * gain;
        }
    }

    function fade(x, rate, inSeconds, outSeconds) {
        const fadeIn = Math.min(x.length, Math.round(inSeconds * rate));
        for (let i = 0; i < fadeIn; i++) {
            x[i] *= i / fadeIn;
        }

        const fadeOut = Math.min(x.length, Math.round(outSeconds * rate));
        for (let i = 0; i < fadeOut; i++) {
            x[x.length - 1 - i] *= i / fadeOut;
        }
    }

    function normalised(x, to) {
        let peak = 0;
        for (let i = 0; i < x.length; i++) {
            peak = Math.max(peak, Math.abs(x[i]));
        }

        const out = Float32Array.from(x);
        if (peak > 1e-7) {
            const gain = to / peak;
            for (let i = 0; i < out.length; i++) {
                out[i] *= gain;
            }
        }

        return out;
    }

    function polish(y, rate, peakDb, fadeOutSeconds) {
        let peak = 0;
        for (let i = 0; i < y.length; i++) {
            peak = Math.max(peak, Math.abs(y[i]));
        }

        if (peak < 1e-7) {
            return y;
        }

        const floor = peak * 10 ** (TAIL_FLOOR_DB / 20);
        let end = y.length;
        while (end > 0 && Math.abs(y[end - 1]) < floor) {
            end--;
        }

        const out = y.slice(0, Math.min(y.length, end + Math.round(0.02 * rate)));
        const gain = 10 ** (peakDb / 20) / peak;
        for (let i = 0; i < out.length; i++) {
            out[i] *= gain;
        }

        fade(out, rate, 0, fadeOutSeconds);
        return out;
    }

    // Lopsided tanh: the bias adds even harmonics, which read as a throat rather than a fuzz pedal.
    function driveCurve(drive) {
        const n = 4096;
        const curve = new Float32Array(n);
        const k = 1 + drive * 24;
        const bias = 0.25 * drive;
        let biggest = 0;
        for (let i = 0; i < n; i++) {
            const x = (i / (n - 1)) * 2 - 1;
            curve[i] = Math.tanh(k * x + bias) - Math.tanh(bias);
            biggest = Math.max(biggest, Math.abs(curve[i]));
        }

        for (let i = 0; i < n; i++) {
            curve[i] /= biggest;
        }

        return curve;
    }

    return {
        NEUTRAL, RENDER_SEED, prepare, polish, seeded, fft, noiseProfile, normalised, driveCurve,
    };
})();
