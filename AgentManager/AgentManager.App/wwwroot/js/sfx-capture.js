// The SFX recorder's microphone tap (AudioWorklet). Posts each channel separately, BLOCK samples at a time: the page
// decides at the end of a take whether the channels are one mic twice (average) or a mic beside a silent input (the louder).
const BLOCK = 2048;

class SfxCapture extends AudioWorkletProcessor {
    constructor() {
        super();
        this.blocks = null;
        this.filled = 0;
    }

    process(inputs) {
        const input = inputs[0];
        if (!input || input.length === 0) {
            return true;
        }

        if (!this.blocks || this.blocks.length !== input.length) {
            this.blocks = input.map(() => new Float32Array(BLOCK));
            this.filled = 0;
        }

        const frames = input[0].length;
        let read = 0;
        while (read < frames) {
            const take = Math.min(frames - read, BLOCK - this.filled);
            for (let c = 0; c < input.length; c++) {
                this.blocks[c].set(input[c].subarray(read, read + take), this.filled);
            }

            this.filled += take;
            read += take;
            if (this.filled === BLOCK) {
                const full = this.blocks;
                this.port.postMessage(full, full.map(block => block.buffer));
                this.blocks = input.map(() => new Float32Array(BLOCK));
                this.filled = 0;
            }
        }

        return true;
    }
}

registerProcessor('sfx-capture', SfxCapture);
