// The SFX recorder's agent check: the real SFX agent through the panel, on the user's Claude Code login (six short
// requests). Run it like sfx-check.js, muted, on a scratch AGENTMANAGER_DATA. It feeds a synthetic three-groan take,
// types "raspy and evil", waits for v1, types "more ghostly", waits for v2, goes back to v1, and counts the grid's cards
// while the agent works (its own session must never be one). Then the learning: ▼ on v2 (a new version by another
// approach, and a lesson), ▲ on the version that made (no version, a lesson), a direction typed into learned, and a
// last request that must obey it. --eval gives a script 30 s, so what was measured so far is
// kept in window.__shot.value.
(async () => {
    const RATE = 48000;
    const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
    const until = async (test, ms) => {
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
    const keep = () => {
        if (window.__shot) {
            window.__shot.value = JSON.stringify(out, null, 1);
        }
    };
    const cards = () => document.querySelectorAll('.card').length;
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 's', bubbles: true }));
    await until(() => document.querySelectorAll('.sfx-device option').length > 1, 10000);

    const n = RATE * 4;
    const take = new Float32Array(n);
    let seed = 9;
    const random = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
    for (let i = 0; i < n; i++) {
        take[i] = (random() * 2 - 1) * 0.0005;
    }

    for (const [from, to, hz] of [[0.4, 1.4, 110], [1.9, 2.6, 130], [3.0, 3.8, 95]]) {
        let phase = 0;
        for (let i = Math.floor(from * RATE); i < Math.floor(to * RATE); i++) {
            const t = Math.max(0, (i / RATE - from) / (to - from));
            phase += hz / RATE;
            take[i] += 0.4 * Math.sin(Math.PI * t) ** 0.6 * (phase % 1 < 0.1 ? 1 : -0.11);
        }
    }

    await sfx.adopt(take, RATE);
    await until(() => sfx.state().regions > 0, 5000);

    const ask = async words => {
        const box = document.querySelector('.sfx-describe');
        box.value = words;
        box.dispatchEvent(new Event('input', { bubbles: true }));
        await wait(100);
        const before = document.querySelectorAll('.sfx-turn:not(.asking)').length;
        const cardsBefore = cards();
        const started = performance.now();
        box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
        let mostCards = cardsBefore;
        const watch = setInterval(() => { mostCards = Math.max(mostCards, cards()); }, 200);
        const answered = await until(() => document.querySelectorAll('.sfx-turn:not(.asking)').length > before || document.querySelector('.sfx-error'), 120000);
        clearInterval(watch);
        const turns = document.querySelectorAll('.sfx-turn:not(.asking)');
        const last = turns[turns.length - 1];
        await until(() => sfx.state().playing === 'fx' || document.querySelector('.sfx-error'), 10000);
        return {
            answered, seconds: +((performance.now() - started) / 1000).toFixed(1), error: document.querySelector('.sfx-error')?.textContent ?? null,
            said: last?.querySelector('.sfx-said')?.textContent, reply: last?.querySelector('.sfx-reply')?.textContent,
            version: document.querySelector('.sfx-chat-head .dim')?.textContent, playing: sfx.state().playing, cardsBefore, mostCardsDuring: mostCards,
        };
    };

    out.first = await ask('raspy and evil');
    keep();
    document.querySelector('.sfx-knobs-toggle')?.click();
    await wait(200);
    const knob = id => {
        const row = [...document.querySelectorAll('.sfx-knob, .sfx-switch')].find(k => (k.querySelector('.sfx-knob-name')?.textContent ?? k.textContent.replace(/[■□]/g, '').trim()) === id);
        return row?.querySelector('.sfx-knob-value')?.textContent ?? (row ? (row.classList.contains('on') ? 'on' : 'off') : undefined);
    };
    out.firstKnobs = Object.fromEntries(['pitch', 'throat', 'fry', 'rasp', 'drive', 'voice', 'wobble', 'reverb', 'gate'].map(id => [id, knob(id)]));
    keep();
    out.second = await ask('more ghostly');
    out.secondKnobs = Object.fromEntries(['pitch', 'throat', 'fry', 'rasp', 'drive', 'voice', 'wobble', 'reverb', 'gate'].map(id => [id, knob(id)]));
    keep();
    document.querySelectorAll('.sfx-version')[0]?.click();
    await wait(600);
    out.backToV1 = { version: document.querySelector('.sfx-chat-head .dim')?.textContent, pitch: knob('pitch'), voice: knob('voice') };

    // Learning: ▼ on v2 must bring a new version by another approach and a lesson, ▲ on it no version and a lesson,
    // and a direction the user types must hold through the next request and survive the agent's rewrite.
    const turnCount = () => document.querySelectorAll('.sfx-turn:not(.asking)').length;
    const rate = async (versionIndex, which) => {
        const before = turnCount();
        const started = performance.now();
        const rows = [...document.querySelectorAll('.sfx-turn')].filter(row => row.querySelector('button.sfx-version'));
        rows[versionIndex].querySelector(which === 'up' ? '.sfx-like' : '.sfx-dislike').click();
        await until(() => turnCount() > before || document.querySelector('.sfx-error'), 120000);
        const turns = document.querySelectorAll('.sfx-turn:not(.asking)');
        const last = turns[turns.length - 1];
        return {
            seconds: +((performance.now() - started) / 1000).toFixed(1), said: last?.querySelector('.sfx-said')?.textContent, reply: last?.querySelector('.sfx-reply')?.textContent,
            learned: [...(last?.querySelectorAll('.sfx-learned') ?? [])].map(l => l.textContent), madeVersion: !!last?.querySelector('button.sfx-version'),
            versions: document.querySelectorAll('button.sfx-version').length, error: document.querySelector('.sfx-error')?.textContent ?? null,
        };
    };
    out.dislikeV2 = await rate(1, 'down');
    out.afterDislikeKnobs = Object.fromEntries(['pitch', 'throat', 'fry', 'rasp', 'drive', 'voice', 'wobble', 'reverb', 'throats', 'high'].map(id => [id, knob(id)]));
    keep();
    out.likeV3 = await rate(2, 'up');
    keep();
    document.querySelector('.sfx-chat-head .mini')?.click();
    await until(() => document.querySelector('.sfx-teach'), 3000);
    const teach = document.querySelector('.sfx-teach');
    teach.value = 'never slow my voice down';
    teach.dispatchEvent(new Event('input', { bubbles: true }));
    await wait(100);
    teach.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await wait(300);
    out.deeper = await ask('deeper and bigger');
    out.deeperKnobs = Object.fromEntries(['pitch', 'tape', 'length', 'throat', 'sub', 'low'].map(id => [id, knob(id)]));
    out.lessons = [...document.querySelectorAll('.sfx-lesson-text')].map(l => l.textContent);
    out.error = document.querySelector('.sfx-error')?.textContent ?? null;
    return JSON.stringify(out, null, 1);
})()
