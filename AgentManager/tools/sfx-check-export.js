// The SFX recorder's export-by-prompt check: the real SFX agent through the panel, on the user's Claude Code login (five short
// requests). Run it like sfx-check-agent.js, muted, on a scratch AGENTMANAGER_DATA, so it starts no game agent and only writes
// the hand-off's brief. It feeds a synthetic three-groan take, types "raspy and evil" (v1), "export it as wraith groan, 2 of
// each" (six files, v1 kept as ▲, no new version), "more ghostly" (v2, and no export: an earlier export must not repeat), "a bit
// more rasp and export it all" (v3 and six files from it, v3 kept as ▲), then
// "export just this clip and put it in the game as the old golem's swing grunt" (two files and a brief). What it measured so
// far is kept in window.__shot.value.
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
    const cardsAtStart = cards();

    const ask = async words => {
        const box = document.querySelector('.sfx-describe');
        box.value = words;
        box.dispatchEvent(new Event('input', { bubbles: true }));
        await wait(100);
        const before = document.querySelectorAll('.sfx-turn:not(.asking)').length;
        const started = performance.now();
        box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
        await until(() => document.querySelector('.sfx-turn.asking'), 5000);
        const answered = await until(() => document.querySelector('.sfx-ask')?.dataset.busy === '0' || document.querySelector('.sfx-error'), 150000);
        await wait(300);
        const turns = [...document.querySelectorAll('.sfx-turn:not(.asking)')];
        const last = turns[turns.length - 1];
        return {
            answered, newTurns: turns.length - before, seconds: +((performance.now() - started) / 1000).toFixed(1), error: document.querySelector('.sfx-error')?.textContent ?? null,
            said: last?.querySelector('.sfx-said')?.textContent, reply: last?.querySelector('.sfx-reply')?.textContent,
            version: last?.querySelector('.sfx-version')?.textContent, done: [...(last?.querySelectorAll('.sfx-done') ?? [])].map(d => d.textContent),
            liked: [...document.querySelectorAll('.sfx-like.on')].map(b => b.closest('.sfx-turn')?.querySelector('.sfx-version')?.textContent),
            nameBox: document.querySelector('.sfx-name')?.value, cards: cards(),
        };
    };

    try {
        out.first = await ask('raspy and evil');
        keep();
        out.export = await ask('export it as wraith groan, 2 of each');
        keep();
        out.change = await ask('more ghostly');
        keep();
        out.changeAndExport = await ask('a bit more rasp and export it all');
        keep();
        document.querySelectorAll('.sfx-clip, .sfx-region-tab')[0]?.click();
        out.game = await ask("export just this clip and put it in the game as the old golem's swing grunt");
        out.cardsAtStart = cardsAtStart;
        keep();
    } catch (e) {
        out.failed = String(e?.stack ?? e);
    }

    return JSON.stringify(out, null, 1);
})()
