import type { EngineInterface, Register } from 'claude-code'

import { Hud } from './hud'

const FRAME_MS = 33
const MAX_STEP_SECONDS = 0.1
const SPINNER_DENIES_BEFORE_DROP = 30

const hud = new Hud()
const spinnerSites = new Map<string, number>()
let isTurnRunning = false
let ticker: { cancel: () => void } | null = null
let lastTick = 0
let turnStartedAt = Date.now()

function tick($: EngineInterface) {
  try {
    drawFrame($)
  }
  catch (error) {
    $.ui.log(`slayer-think frame failed: ${String(error)}`)
  }
}

function drawFrame($: EngineInterface) {
  let now = Date.now()
  let dt = Math.min(MAX_STEP_SECONDS, (now - lastTick) / 1000)
  lastTick = now
  if (spinnerSites.size === 0) {
    return
  }
  hud.elapsedMs = now - turnStartedAt
  hud.step(dt)
  let cells = hud.encode()
  for (const site of spinnerSites.keys()) {
    void $.ui.blit({ requestId: site, key: 'hud', cells }).then(result => {
      let denies = result.deny ? (spinnerSites.get(site) ?? 0) + 1 : 0
      if (denies >= SPINNER_DENIES_BEFORE_DROP) {
        spinnerSites.delete(site)
      }
      else if (spinnerSites.has(site)) {
        spinnerSites.set(site, denies)
      }
    })
  }
}

function syncTicker($: EngineInterface) {
  if (isTurnRunning && !ticker) {
    lastTick = Date.now()
    ticker = $.clock.every(FRAME_MS, () => tick($))
  }
  else if (!isTurnRunning && ticker) {
    ticker.cancel()
    ticker = null
    spinnerSites.clear()
  }
}

export const register: Register = on => {
  on('turn.start', ($, e, next) => {
    if (e.agentId === undefined) {
      isTurnRunning = true
      turnStartedAt = Date.now()
      syncTicker($)
    }

    return next(e)
  })

  on('turn.complete', ($, e, next) => {
    if (e.agentId === undefined) {
      isTurnRunning = false
      syncTicker($)
    }

    return next(e)
  })

  on('turn.step', async function* ($, e, next) {
    if (e.agentId === undefined) {
      hud.effort = e.effort
    }

    return yield* next(e)
  })

  on('ui.render', { component: 'Spinner' }, async ($, e, next) => {
    if (e.surface !== 'terminal' || (e.viewport !== undefined && e.viewport.columns <= Hud.COLUMNS)) {
      return next(e)
    }
    hud.mode = e.props.mode
    if (!spinnerSites.has(e.requestId)) {
      spinnerSites.set(e.requestId, 0)
    }
    hud.elapsedMs = Date.now() - turnStartedAt
    hud.step(0)
    const { Box, Raster, Text } = $.ui.resolve(e)
    const line = <Raster key="hud" columns={Hud.COLUMNS} rows={1} cells={hud.encode()} />
    // The engine's own line holds the word, time and tokens this one replaces; it is kept only for a status such as compacting.
    const status = e.props.message === null ? null : await next(e)

    return (
      <Box flexDirection="column">
        <Text> </Text>
        <Box flexDirection="row">
          {line}
          {status === null ? null : <Text> </Text>}
          {status}
        </Box>
      </Box>
    )
  })
}
