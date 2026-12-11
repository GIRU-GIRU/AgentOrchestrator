export type Mode = 'requesting' | 'responding' | 'thinking' | 'tool-input' | 'tool-use'
export type Effort = 'low' | 'medium' | 'high' | 'xhigh' | 'max' | number | undefined

type Rgb = [number, number, number]

const DEFAULT_COLOR = 0x01000000
const SPACE = 0x20

const PHRASES: Record<Mode, readonly string[]> = {
  thinking: ['PONDERING', 'DIVINING', 'RECKONING', 'MUSING', 'DELIBERATING'],
  'tool-use': ['FORGING', 'SMITHING', 'HAMMERING', 'TEMPERING', 'QUENCHING'],
  'tool-input': ['SMELTING', 'CASTING', 'RIVETING'],
  responding: ['SCRIBING', 'INKING', 'ILLUMINATING'],
  requesting: ['SUMMONING', 'AWAITING', 'HERALDING'],
}

const RUNES = 'ᚠᚢᚦᚨᚱᚲᚷᚹᚺᚾᛁᛃᛇᛈᛉᛊᛏᛒᛖᛗᛚᛜᛞᛟ'
const GOLD: Rgb = [184, 150, 62]
const GOLD_DIM: Rgb = [112, 92, 42]
const IRON: Rgb = [138, 143, 148]
const IRON_LIGHT: Rgb = [190, 194, 198]
const IRON_DIM: Rgb = [70, 73, 77]

const CROSS = 0x2720
const POMMEL = 0x25c6
const GRIP = 0x2550
const GUARD = 0x256c
const BLADE = 0x2501
const TIP = 0x25b8

const STEPS_PER_SECOND = 20
const MAX_STEPS_PER_FRAME = 10
const WRITE_CHARS_PER_STEP = 2
const ERASE_CHARS_PER_STEP = 3
const DECODE_LAG = 3
const HOLD_STEPS = 44
const LABEL_START = 2
const LABEL_WIDTH = 12
const HILT_START = LABEL_START + LABEL_WIDTH + 1
const BLADE_START = HILT_START + 3
const BLADE_LENGTH = 16
const TIP_AT = BLADE_START + BLADE_LENGTH
const GLINT_PERIOD = BLADE_LENGTH + 8
const EFFORT_START = TIP_AT + 3
const EFFORT_WIDTH = 6
const CLOCK_START = EFFORT_START + EFFORT_WIDTH + 2
const CLOCK_WIDTH = 7

const rgb = (c: Rgb) => ((c[0] & 255) << 16) | ((c[1] & 255) << 8) | (c[2] & 255)
const pick = (set: string) => set.charCodeAt(Math.floor(Math.random() * set.length))

const BASE64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/'

function toBase64(bytes: Uint8Array): string {
  const native = (bytes as unknown as { toBase64?: () => string }).toBase64
  if (typeof native === 'function') {
    return native.call(bytes)
  }
  let out = ''
  let i = 0
  for (; i + 2 < bytes.length; i += 3) {
    const n = (bytes[i]! << 16) | (bytes[i + 1]! << 8) | bytes[i + 2]!
    out += BASE64[n >> 18]! + BASE64[(n >> 12) & 63]! + BASE64[(n >> 6) & 63]! + BASE64[n & 63]!
  }
  if (i < bytes.length) {
    const n = (bytes[i]! << 16) | ((i + 1 < bytes.length ? bytes[i + 1]! : 0) << 8)
    out += BASE64[n >> 18]! + BASE64[(n >> 12) & 63]!
    out += i + 1 < bytes.length ? BASE64[(n >> 6) & 63]! + '=' : '=='
  }
  return out
}

// A numeric effort is a thinking budget in tokens, so it reads as one ("32K").
export function effortLabel(effort: Effort): string {
  if (effort === undefined) {
    return ''
  }
  if (typeof effort === 'number') {
    return effort >= 1000 ? `${Math.round(effort / 1000)}K` : String(Math.round(effort))
  }
  return effort.toUpperCase()
}

function clockLabel(elapsedMs: number): string {
  let seconds = Math.max(0, Math.floor(elapsedMs / 1000))
  if (seconds < 60) {
    return `${seconds}s`
  }
  return `${Math.floor(seconds / 60)}m ${String(seconds % 60).padStart(2, '0')}s`
}

type Phase = 'writing' | 'holding' | 'erasing'

// One row of cells: [codePoint, fg, bg] per cell, as a Raster takes them.
export class Hud {
  static readonly COLUMNS = CLOCK_START + CLOCK_WIDTH
  mode: Mode = 'thinking'
  effort: Effort = undefined
  elapsedMs = 0
  private words = new Uint32Array(Hud.COLUMNS * 3)
  private phraseMode: Mode | null = null
  private phrase = ''
  private phase: Phase = 'writing'
  private written = 0
  private holdLeft = 0
  private time = 0
  private lastStep = -1
  private glintStep = 0
  private scramble = new Uint16Array(LABEL_WIDTH)

  step(dt: number) {
    this.time += dt
    let step = Math.floor(this.time * STEPS_PER_SECOND)
    if (step !== this.lastStep) {
      let advanced = this.lastStep < 0 ? 1 : Math.min(MAX_STEPS_PER_FRAME, step - this.lastStep)
      this.lastStep = step
      for (let n = 0; n < advanced; n++) {
        this.advance()
      }
    }
    this.draw()
  }

  encode(): string {
    return toBase64(new Uint8Array(this.words.buffer))
  }

  private put(x: number, glyph: number, fg: Rgb) {
    if (x < 0 || x >= Hud.COLUMNS) {
      return
    }
    this.words[x * 3] = glyph
    this.words[x * 3 + 1] = rgb(fg)
  }

  private putText(x: number, text: string, width: number, fg: Rgb) {
    for (let i = 0; i < text.length && i < width; i++) {
      this.put(x + i, text.charCodeAt(i), fg)
    }
  }

  private nextPhrase() {
    let pool = PHRASES[this.mode]
    let next = pool[Math.floor(Math.random() * pool.length)]!
    if (next === this.phrase && pool.length > 1) {
      next = pool[(pool.indexOf(next) + 1) % pool.length]!
    }
    this.phrase = next
    this.phraseMode = this.mode
    this.phase = 'writing'
    this.written = 0
  }

  private advance() {
    if (this.phraseMode === null) {
      this.nextPhrase()
    }
    else if (this.mode !== this.phraseMode && this.phase !== 'erasing') {
      this.phase = 'erasing'
    }
    if (this.phase === 'writing') {
      this.written = Math.min(this.phrase.length + DECODE_LAG, this.written + WRITE_CHARS_PER_STEP)
      if (this.written >= this.phrase.length + DECODE_LAG) {
        this.phase = 'holding'
        this.holdLeft = HOLD_STEPS
      }
    }
    else if (this.phase === 'holding') {
      this.holdLeft -= 1
      if (this.holdLeft <= 0) {
        this.phase = 'erasing'
        this.written = Math.min(this.written, this.phrase.length)
      }
    }
    else {
      this.written -= ERASE_CHARS_PER_STEP
      if (this.written <= 0) {
        this.nextPhrase()
      }
    }
    for (let i = 0; i < this.scramble.length; i++) {
      this.scramble[i] = pick(RUNES)
    }
    this.glintStep += 1
  }

  private draw() {
    const w = this.words
    for (let i = 0; i < w.length; i += 3) {
      w[i] = SPACE
      w[i + 1] = DEFAULT_COLOR
      w[i + 2] = DEFAULT_COLOR
    }
    this.put(0, CROSS, GOLD)
    let shown = Math.min(this.phrase.length, Math.max(0, this.written))
    let decoded = this.phase === 'writing' ? this.written - DECODE_LAG : shown
    for (let i = 0; i < shown; i++) {
      let isDecoded = i < decoded
      this.put(LABEL_START + i, isDecoded ? this.phrase.charCodeAt(i) : this.scramble[i]!, isDecoded ? GOLD : GOLD_DIM)
    }
    this.put(HILT_START, POMMEL, GOLD_DIM)
    this.put(HILT_START + 1, GRIP, IRON_DIM)
    this.put(HILT_START + 2, GUARD, GOLD_DIM)
    let glint = this.glintStep % GLINT_PERIOD
    for (let i = 0; i < BLADE_LENGTH; i++) {
      this.put(BLADE_START + i, BLADE, i === glint || i === glint - 1 ? IRON_LIGHT : IRON)
    }
    this.put(TIP_AT, TIP, glint === BLADE_LENGTH ? IRON_LIGHT : IRON)
    this.putText(EFFORT_START, effortLabel(this.effort), EFFORT_WIDTH, GOLD_DIM)
    this.putText(CLOCK_START, clockLabel(this.elapsedMs), CLOCK_WIDTH, IRON)
  }
}
