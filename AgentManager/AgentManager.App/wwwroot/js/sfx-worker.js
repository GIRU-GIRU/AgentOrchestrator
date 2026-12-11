// Runs the SFX recorder's per-sample effects (sfx-dsp.js `prepare`) off the page's thread; sfx.js posts one job per
// render and builds the Web Audio graph on the result.
importScripts('sfx-dsp.js');

self.onmessage = e => {
    const { id, input, rate, recipe, extras } = e.data;
    try {
        const mix = self.sfxDsp.prepare(input, rate, recipe, extras);
        self.postMessage({ id, mix }, [mix.buffer]);
    } catch (error) {
        self.postMessage({ id, error: String(error?.message ?? error) });
    }
};
