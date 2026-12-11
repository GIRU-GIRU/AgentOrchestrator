import { expect, test } from 'claude-code/testing'

const WELCOME = {
  plugin: 'slayer-banner',
  surface: 'terminal',
  component: 'Welcome',
} as const

test('the helmet keeps the version, model, plan and folder lines', async $ => {
  const ui = await $.ui.mount({
    ...WELCOME,
    props: {
      version: '2.1.335',
      model: 'Opus 5.5',
      plan: 'Claude Max',
      cwd: 'C:\\Work\\MyProject',
      agent: null,
      isLive: true,
    },
  })

  expect(await ui.find({ type: 'Text', text: /v2\.1\.335/ })).toBeDefined()
  expect(await ui.find({ type: 'Text', text: 'Opus 5.5 · Claude Max' })).toBeDefined()
  expect(await ui.find({ type: 'Text', text: 'C:\\Work\\MyProject' })).toBeDefined()
  expect(await ui.find({ type: 'Text', text: '▙▄▄▄▄▄▄▄▄▌' })).toBeDefined()
  expect(await ui.find({ type: 'Text', text: '▝█▙' })).toBeDefined()
  expect(await ui.find({ type: 'Text', text: '████▖' })).toBeDefined()
  expect(await ui.find({ type: 'Text', text: /Agent:/ })).toBeUndefined()
  await ui.unmount()
})

test('an empty folder drops its line and an agent gets one', async $ => {
  const ui = await $.ui.mount({
    ...WELCOME,
    props: {
      version: '2.1.335',
      model: 'Opus 5.5',
      plan: '',
      cwd: '',
      agent: 'reviewer',
      isLive: true,
    },
  })

  expect(await ui.find({ type: 'Text', text: 'Opus 5.5' })).toBeDefined()
  expect(await ui.find({ type: 'Text', text: 'Agent: reviewer' })).toBeDefined()
  await ui.unmount()
})
