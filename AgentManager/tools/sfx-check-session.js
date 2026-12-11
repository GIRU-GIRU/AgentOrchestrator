// The SFX recorder's session check: what the user does in their first minutes, beside sfx-check.js (which renders and
// exports). Run it like that one, on a scratch AGENTMANAGER_DATA, and with WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--mute-audio
// so the playback it tests is not heard. It records a short real take, adopts a synthetic one, plays fx and raw to their
// end, loops while a knob moves, switches the microphone away and back, loads the other take from the list, closes and
// reopens the panel, then times a two-minute take: saving it, splitting it, loading it on reopen and rendering it whole,
// and the longest the page stalls meanwhile (the effects run in sfx-worker.js, so it should stay small).
(async () => {
    const RATE = 48000;
    const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
    const until = async (test, ms = 15000) => {
        const end = performance.now() + ms;
        while (performance.now() < end) {
            if (test()) {
                return true;
            }

            await wait(25);
        }

        return false;
    };
    const key = (k, extra) => document.body.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, ...extra }));
    const groans = seconds => {
        const n = Math.round(seconds * RATE);
        const x = new Float32Array(n);
        let seed = 5;
        const random = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
        for (let i = 0; i < n; i++) {
            x[i] = (random() * 2 - 1) * 0.0005;
        }

        for (let from = 0.3; from + 1.2 < seconds; from += 2) {
            const to = from + 0.6 + 0.6 * random();
            for (let i = Math.floor(from * RATE); i < Math.floor(to * RATE); i++) {
                const t = (i / RATE - from) / (to - from);
                x[i] += 0.3 * Math.max(0, Math.sin(Math.PI * t)) ** 0.6 * Math.sign(Math.sin(2 * Math.PI * 110 * i / RATE)) * 0.5;
            }
        }

        return x;
    };
    const out = {};
    // --eval gives a script 30 s; what was measured so far is kept where the capture reads it if this runs longer.
    const keep = () => {
        if (window.__shot) {
            window.__shot.value = JSON.stringify(out, null, 1);
        }
    };
    key('s');
    await until(() => document.querySelectorAll('.sfx-device option').length > 1, 10000);

    key('r');
    await wait(1200);
    key('r');
    await until(() => document.querySelectorAll('.sfx-take-row').length === 1, 5000);
    await sfx.adopt(groans(4), RATE);
    await until(() => sfx.state().regions > 0 && document.querySelectorAll('.sfx-take-row').length === 2, 5000);
    await until(() => sfx.state().rendered > 0 && !sfx.state().isRendering, 10000);

    const playTo = async which => {
        const started = performance.now();
        sfx.play(which);
        const began = await until(() => sfx.state().playing === which, 3000);
        const ended = await until(() => sfx.state().playing === '', 8000);
        return { began, ended, seconds: +((performance.now() - started) / 1000).toFixed(2), button: document.querySelector('.sfx-go')?.textContent.trim() };
    };
    out.playFx = await playTo('fx');
    keep();
    out.playRaw = await playTo('raw');
    keep();

    key('l');
    await until(() => sfx.state().isLooping, 2000);
    sfx.play('fx');
    await until(() => sfx.state().playing === 'fx', 3000);
    const lengthBefore = sfx.state().rendered;
    if (!document.querySelector('.sfx-knob')) {
        document.querySelector('.sfx-knobs-toggle')?.click();
        await wait(200);
    }

    const pitch = [...document.querySelectorAll('.sfx-knob')].find(k => k.querySelector('.sfx-knob-name')?.textContent === 'pitch').querySelector('input');
    pitch.value = '-10';
    pitch.dispatchEvent(new Event('input', { bubbles: true }));
    pitch.dispatchEvent(new Event('change', { bubbles: true }));
    await until(() => sfx.state().rendered !== lengthBefore && !sfx.state().isRendering, 8000);
    await wait(300);
    out.loopWhileTweaking = { lengthBefore, lengthAfter: sfx.state().rendered, stillPlaying: sfx.state().playing, looping: sfx.state().isLooping, loopButtonOn: [...document.querySelectorAll('.sfx-play .mini')].some(b => b.textContent.includes('loop') && b.classList.contains('on')) };
    keep();
    key(' ');
    key('l');
    await until(() => sfx.state().playing === '' && !sfx.state().isLooping, 3000);
    key('z', { ctrlKey: true });

    const select = document.querySelector('.sfx-device');
    const home = select.value;
    const other = [...select.options].find(o => o.value !== home && !/voicemeeter/i.test(o.textContent)) ?? [...select.options].find(o => o.value !== home);
    select.value = other.value;
    select.dispatchEvent(new Event('change', { bubbles: true }));
    await wait(1500);
    const awayName = select.selectedOptions[0]?.textContent;
    const awayError = document.querySelector('.sfx-error')?.textContent ?? null;
    select.value = home;
    select.dispatchEvent(new Event('change', { bubbles: true }));
    await wait(1500);
    out.deviceSwitch = { away: awayName, awayError, back: select.selectedOptions[0]?.textContent, options: select.options.length, error: document.querySelector('.sfx-error')?.textContent ?? null };
    keep();

    const rows = document.querySelectorAll('.sfx-take-row');
    rows[1].click();
    await until(() => document.querySelector('.sfx-take-row.current') === document.querySelectorAll('.sfx-take-row')[1] && !sfx.state().isRendering, 5000);
    out.loadOther = { title: document.querySelector('.sfx-take-title')?.textContent, state: sfx.state() };
    keep();
    document.querySelectorAll('.sfx-take-row')[0].click();
    await until(() => document.querySelector('.sfx-take-row.current') === document.querySelectorAll('.sfx-take-row')[0], 5000);

    [...document.querySelectorAll('.sfx-play .mini')].find(b => b.textContent.includes('spectrogram'))?.click();
    key('l');
    await wait(300);
    key('s');
    await until(() => !document.querySelector('.sfx-panel'), 3000);
    const reopened = performance.now();
    key('s');
    await until(() => sfx.state().hasTake && sfx.state().rendered > 0 && !sfx.state().isRendering, 10000);
    out.reopen = {
        ms: Math.round(performance.now() - reopened), state: sfx.state(), title: document.querySelector('.sfx-take-title')?.textContent,
        loopButtonOn: [...document.querySelectorAll('.sfx-play .mini')].some(b => b.textContent.includes('loop') && b.classList.contains('on')),
        spectrogramButtonOn: [...document.querySelectorAll('.sfx-play .mini')].some(b => b.textContent.includes('spectrogram') && b.classList.contains('on')),
    };
    keep();

    const long = groans(120);
    let started = performance.now();
    await sfx.adopt(long, RATE);
    out.longTake = { saveAndSplitMs: Math.round(performance.now() - started), clips: sfx.state().regions, megabytes: +(long.byteLength / 1048576).toFixed(1) };
    keep();
    await until(() => !sfx.state().isRendering, 10000);
    started = performance.now();
    [...document.querySelectorAll('.sfx-transport .mini')].find(b => b.textContent.includes('whole take'))?.click();
    await until(() => sfx.state().regions === 1 && sfx.state().isRendering, 3000);
    let longestStall = 0;
    let last = performance.now();
    const watch = setInterval(() => {
        const now = performance.now();
        longestStall = Math.max(longestStall, now - last - 20);
        last = now;
    }, 20);
    await until(() => !sfx.state().isRendering && sfx.state().rendered > RATE * 100, 60000);
    clearInterval(watch);
    out.longTake.wholeRenderMs = Math.round(performance.now() - started);
    out.longTake.longestPageStallMs = Math.round(longestStall);
    keep();
    out.longTake.renderLine = document.querySelector('.sfx-stats')?.textContent;
    keep();
    key('s');
    await until(() => !document.querySelector('.sfx-panel'), 3000);
    started = performance.now();
    key('s');
    await until(() => sfx.state().hasTake && sfx.state().regions === 1, 20000);
    out.longTake.reopenLoadMs = Math.round(performance.now() - started);
    keep();
    await until(() => !sfx.state().isRendering && sfx.state().rendered > 0, 60000);
    out.longTake.reopenRenderedMs = Math.round(performance.now() - started);
    keep();
    out.error = document.querySelector('.sfx-error')?.textContent ?? null;
    return JSON.stringify(out, null, 1);
})()
