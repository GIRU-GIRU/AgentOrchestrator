// The SFX recorder's takes list check: characters, folders and take names, beside sfx-check-session.js. Run it like
// that one, muted on a scratch AGENTMANAGER_DATA (it needs a microphone only to open the panel; its takes are synthetic).
// It makes a character and a folder in it and another character, names the loaded take (shortcut keys typed in the box
// must only type; Esc must put the name back), files it from its box, drags another take onto a character, records into
// the open folder and into unfiled, renames a folder by double-click, Escs out of a rename, folds a character, removes
// one (its take goes unfiled), then closes and reopens the panel and reads the list back. A window run by --screenshot
// has no focus, so the page sends no blur: Enter's change and Esc's keydown are what close a name box there.
(async () => {
    const RATE = 48000;
    const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
    const until = async (test, ms = 8000) => {
        const end = performance.now() + ms;
        while (performance.now() < end) {
            if (test()) {
                return true;
            }

            await wait(25);
        }

        return false;
    };
    const out = {};
    const keep = () => {
        if (window.__shot) {
            window.__shot.value = JSON.stringify(out, null, 1);
        }
    };
    const key = (k, target = document.body, extra) => target.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...extra }));
    const groan = (seconds, hz) => {
        const x = new Float32Array(Math.round(seconds * RATE));
        for (let i = 0; i < x.length; i++) {
            const t = i / x.length;
            x[i] = (t > 0.2 && t < 0.8 ? 0.3 * Math.sin(Math.PI * (t - 0.2) / 0.6) * Math.sign(Math.sin(2 * Math.PI * hz * i / RATE)) : 0) + ((i * 7919) % 13 - 6) * 0.00005;
        }

        return x;
    };
    // Typing as a person does (execCommand counts as the user's edit, so the blur makes a change event).
    const type = async (box, text, finish = 'Enter') => {
        box.focus();
        box.select();
        document.execCommand('insertText', false, text);
        await wait(50);
        key(finish, box);
        await wait(250);
    };
    const tree = () => [...document.querySelectorAll('.sfx-takes > .sfx-group, .sfx-takes > .sfx-take-row')].map(group => group.classList.contains('sfx-take-row') ? 'take: ' + group.querySelector('.sfx-take-when').textContent : {
        name: group.querySelector(':scope > .sfx-group-row .sfx-group-name')?.textContent,
        open: group.querySelector(':scope > .sfx-group-row')?.classList.contains('open'),
        takes: [...group.querySelectorAll(':scope > .sfx-take-row .sfx-take-when')].map(t => t.textContent),
        folders: [...group.querySelectorAll(':scope > .sfx-group.folder')].map(f => ({
            name: f.querySelector('.sfx-group-name')?.textContent, open: f.querySelector('.sfx-group-row')?.classList.contains('open'), takes: [...f.querySelectorAll('.sfx-take-when')].map(t => t.textContent),
        })),
    });
    const groupRow = name => [...document.querySelectorAll('.sfx-group-row')].find(r => r.querySelector('.sfx-group-name')?.textContent === name);
    const blazorError = () => getComputedStyle(document.getElementById('blazor-error-ui') ?? document.body).display !== 'none' && !!document.getElementById('blazor-error-ui');

    try {
    key('s');
    await until(() => document.querySelectorAll('.sfx-device option').length > 1, 10000);
    for (const hz of [90, 110, 130]) {
        const before = document.querySelectorAll('.sfx-take-row').length;
        await sfx.adopt(groan(1.5, hz), RATE);
        await until(() => document.querySelectorAll('.sfx-take-row').length === before + 1);
        await wait(1100);
    }

    out.start = { tree: tree(), into: document.querySelector('.sfx-rec-into')?.textContent ?? null, place: !!document.querySelector('.sfx-place') };
    keep();

    document.querySelector('.sfx-add').click();
    await until(() => document.querySelector('.sfx-name-box'));
    await wait(100);
    out.newBoxFocused = document.activeElement?.classList.contains('sfx-name-box');
    await type(document.querySelector('.sfx-name-box'), 'OLD  GOLEM ');
    groupRow('OLD GOLEM')?.querySelector('.sfx-group-tools button').click();
    await until(() => document.querySelector('.sfx-name-box.in-folder'));
    await wait(100);
    await type(document.querySelector('.sfx-name-box.in-folder'), 'attacks');
    document.querySelector('.sfx-add').click();
    await until(() => document.querySelector('.sfx-name-box'));
    await wait(100);
    await type(document.querySelector('.sfx-name-box'), 'ZOMBIE');
    out.afterMaking = { tree: tree(), into: document.querySelector('.sfx-rec-into')?.textContent };
    keep();

    // Name the loaded take; a shortcut key typed in the box does nothing but type.
    const nameBox = document.querySelector('.sfx-take-name');
    nameBox.focus();
    for (const k of ['r', 's', ' ', '1', 'o', 'Delete']) {
        key(k, nameBox);
    }

    await wait(300);
    out.keysInBox = { recording: sfx.state().isRecording, panelOpen: !!document.querySelector('.sfx-panel'), playing: sfx.state().playing, regions: sfx.state().regions };
    await type(nameBox, 'wraith groan 1');
    out.named = { box: document.querySelector('.sfx-take-name')?.value, current: document.querySelector('.sfx-take-row.current .sfx-take-when')?.textContent };
    await type(document.querySelector('.sfx-take-name'), 'never kept', 'Escape');
    out.escapeKeepsName = { box: document.querySelector('.sfx-take-name')?.value, current: document.querySelector('.sfx-take-row.current .sfx-take-when')?.textContent, panelOpen: !!document.querySelector('.sfx-panel') };
    keep();

    // File the loaded take from its box; the recorder follows it.
    const place = document.querySelector('.sfx-place');
    out.placeOptions = [...place.options].map(o => o.textContent);
    place.value = [...place.options].find(o => o.textContent === 'OLD GOLEM / attacks').value;
    place.dispatchEvent(new Event('change', { bubbles: true }));
    await wait(300);
    out.placed = { tree: tree(), into: document.querySelector('.sfx-rec-into')?.textContent, shown: document.querySelector('.sfx-place').selectedOptions[0]?.textContent };
    keep();

    // Drag another take onto ZOMBIE.
    const row = [...document.querySelectorAll('.sfx-take-row')].find(r => !r.classList.contains('current'));
    const dragged = row.querySelector('.sfx-take-when').textContent;
    const data = new DataTransfer();
    row.dispatchEvent(new DragEvent('dragstart', { bubbles: true, dataTransfer: data }));
    await wait(100);
    const target = groupRow('ZOMBIE');
    for (const type of ['dragenter', 'dragover', 'drop']) {
        target.dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: data }));
        await wait(60);
    }

    row.dispatchEvent(new DragEvent('dragend', { bubbles: true, dataTransfer: data }));
    await wait(300);
    out.dragged = { dragged, tree: tree() };
    keep();

    // The open place is where a new take goes.
    groupRow('unfiled').click();
    await wait(150);
    let before = document.querySelectorAll('.sfx-take-row').length;
    await sfx.adopt(groan(1.2, 100), RATE);
    await until(() => document.querySelectorAll('.sfx-take-row').length === before + 1);
    await wait(1100);
    groupRow('attacks').click();
    await wait(150);
    out.intoAttacks = document.querySelector('.sfx-rec-into')?.textContent;
    before = document.querySelectorAll('.sfx-take-row').length;
    await sfx.adopt(groan(1.2, 120), RATE);
    await until(() => document.querySelectorAll('.sfx-take-row').length === before + 1);
    await wait(300);
    out.recordedInto = { tree: tree(), place: document.querySelector('.sfx-place')?.selectedOptions[0]?.textContent };
    keep();

    // Rename a folder by double-click, Esc out of a rename, fold a character, remove one.
    groupRow('attacks').dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await until(() => document.querySelector('.sfx-name-box'));
    await wait(100);
    await type(document.querySelector('.sfx-name-box'), 'swings');
    groupRow('ZOMBIE').dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await until(() => document.querySelector('.sfx-name-box'));
    await wait(100);
    await type(document.querySelector('.sfx-name-box'), 'nope', 'Escape');
    out.renamed = { tree: tree(), into: document.querySelector('.sfx-rec-into')?.textContent, boxLeft: !!document.querySelector('.sfx-name-box'), panelOpen: !!document.querySelector('.sfx-panel') };
    keep();
    groupRow('OLD GOLEM').querySelector('.sfx-caret').click();
    await wait(300);
    out.folded = tree();
    const remove = () => [...groupRow('ZOMBIE').querySelectorAll('.sfx-group-tools button')].at(-1);
    remove().click();
    await wait(200);
    out.armed = remove().textContent;
    remove().click();
    await wait(300);
    out.removed = tree();
    keep();

    key('s');
    await until(() => !document.querySelector('.sfx-panel'), 3000);
    key('s');
    await until(() => sfx.state().hasTake, 8000);
    await wait(500);
    out.reopened = { tree: tree(), name: document.querySelector('.sfx-take-name')?.value, place: document.querySelector('.sfx-place')?.selectedOptions[0]?.textContent, into: document.querySelector('.sfx-rec-into')?.textContent };
    groupRow('OLD GOLEM').querySelector('.sfx-caret').click();
    await wait(300);

    // A click on a filed take loads it and opens its folder; a filed take trashed and restored comes back to its folder.
    groupRow('unfiled').click();
    await wait(150);
    const inSwings = () => [...document.querySelectorAll('.sfx-group.folder .sfx-take-row')];
    const other = inSwings().find(r => !r.classList.contains('current'));
    const otherName = other.querySelector('.sfx-take-when').textContent;
    other.click();
    await until(() => document.querySelector('.sfx-take-row.current .sfx-take-when')?.textContent === otherName, 5000);
    await wait(300);
    out.clickedRow = { current: document.querySelector('.sfx-take-row.current .sfx-take-when')?.textContent, expected: otherName, into: document.querySelector('.sfx-rec-into')?.textContent, place: document.querySelector('.sfx-place')?.selectedOptions[0]?.textContent };
    const victim = inSwings().find(r => !r.classList.contains('current'));
    const victimName = victim.querySelector('.sfx-take-when').textContent;
    victim.querySelector('.sfx-take-delete').click();
    await wait(150);
    inSwings().find(r => r.querySelector('.sfx-take-when').textContent === victimName).querySelector('.sfx-take-delete').click();
    await wait(300);
    const trashedOut = !inSwings().some(r => r.querySelector('.sfx-take-when').textContent === victimName);
    document.querySelector('.sfx-trash-toggle').click();
    await wait(200);
    [...document.querySelectorAll('.sfx-take-row.trashed')].find(r => r.querySelector('.sfx-take-when').textContent === victimName)?.querySelector('.sfx-take-restore').click();
    await wait(300);
    out.trashAndRestore = { victimName, trashedOut, backInSwings: inSwings().some(r => r.querySelector('.sfx-take-when').textContent === victimName) };
    keep();

    // Two fast clicks on ✕ (how "remove?" is confirmed) remove the character and open no rename box.
    document.querySelector('.sfx-add').click();
    await until(() => document.querySelector('.sfx-name-box'));
    await wait(100);
    await type(document.querySelector('.sfx-name-box'), 'DOOMED');
    const doomedRemove = () => [...(groupRow('DOOMED')?.querySelectorAll('.sfx-group-tools button') ?? [])].at(-1);
    doomedRemove().click();
    await wait(120);
    doomedRemove()?.click();
    doomedRemove()?.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await wait(400);
    out.fastRemove = { gone: !groupRow('DOOMED'), renameBox: !!document.querySelector('.sfx-name-box') };
    out.error = document.querySelector('.sfx-error')?.textContent ?? null;
    out.blazorError = blazorError();
    } catch (e) {
        out.failed = String(e?.stack ?? e);
        out.failedTree = tree();
        out.blazorError = blazorError();
    }

    return JSON.stringify(out, null, 1);
})()
