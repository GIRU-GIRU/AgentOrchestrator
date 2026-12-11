import { expect, test } from 'claude-code/testing'

import { effortLabel, Hud } from './hud'

const SPINNER = { word: 'Sauteing', message: null, suffix: '…', mode: 'thinking' } as const

function decode(b64: string): Uint32Array {
  let binary = atob(b64)
  let bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i)
  }
  return new Uint32Array(bytes.buffer)
}

function lineOf(hud: Hud): string {
  let words = decode(hud.encode())
  let line = ''
  for (let i = 0; i < words.length; i += 3) {
    line += String.fromCodePoint(words[i]!)
  }
  return line
}

function runFor(hud: Hud, seconds: number) {
  for (let t = 0; t < seconds; t += 1 / 30) {
    hud.step(1 / 30)
  }
}

test('the line is one row of its width, cross first and sword in it', async () => {
  let hud = new Hud()
  runFor(hud, 1.5)
  let words = decode(hud.encode())
  expect(words.length).toBe(Hud.COLUMNS * 3)
  let line = lineOf(hud)
  expect(line.startsWith('✠ ')).toBe(true)
  expect(line.includes('◆═╬')).toBe(true)
  expect(line.includes('▸')).toBe(true)
  ;(globalThis as unknown as { console: { log: (t: string) => void } }).console.log(line)
})

test('the word decodes into one of its mode\'s words', async () => {
  let hud = new Hud()
  hud.mode = 'tool-use'
  runFor(hud, 1.2)
  let line = lineOf(hud)
  expect(['FORGING', 'SMITHING', 'HAMMERING', 'TEMPERING', 'QUENCHING'].some(word => line.includes(word))).toBe(true)
})

test('the effort shows as a level, a token budget, or nothing', async () => {
  expect(effortLabel('high')).toBe('HIGH')
  expect(effortLabel('xhigh')).toBe('XHIGH')
  expect(effortLabel(32000)).toBe('32K')
  expect(effortLabel(512)).toBe('512')
  expect(effortLabel(undefined)).toBe('')
  let hud = new Hud()
  hud.effort = 'medium'
  hud.elapsedMs = 75000
  hud.step(0)
  let line = lineOf(hud)
  expect(line.includes('MEDIUM')).toBe(true)
  expect(line.includes('1m 15s')).toBe(true)
  hud.effort = undefined
  hud.step(0)
  expect(lineOf(hud).includes('MEDIUM')).toBe(false)
})

test('the thinking line draws in place of the engine line', async $ => {
  const ui = await $.ui.mount({
    plugin: 'slayer-think',
    surface: 'terminal',
    component: 'Spinner',
    requestId: 'main',
    props: SPINNER,
    viewport: { columns: 120, rows: 40 },
  })
  await ui.drawn()
  expect(await ui.find({ type: 'Raster', key: 'hud' })).toBeDefined()
  await ui.unmount()
})

test('a status message keeps the engine line beside the thinking line', async $ => {
  const ui = await $.ui.mount({
    plugin: 'slayer-think',
    surface: 'terminal',
    component: 'Spinner',
    requestId: 'status',
    props: { ...SPINNER, message: 'Compacting conversation' },
    viewport: { columns: 120, rows: 40 },
  })
  await ui.drawn()
  expect(await ui.find({ type: 'Raster', key: 'hud' })).toBeDefined()
  await ui.unmount()
})

test('a window too narrow for the line keeps the engine line', async $ => {
  const ui = await $.ui.mount({
    plugin: 'slayer-think',
    surface: 'terminal',
    component: 'Spinner',
    requestId: 'narrow',
    props: SPINNER,
    viewport: { columns: Hud.COLUMNS - 4, rows: 40 },
  })
  await ui.drawn()
  expect(await ui.find({ type: 'Raster', key: 'hud' })).toBeUndefined()
  await ui.unmount()
})
