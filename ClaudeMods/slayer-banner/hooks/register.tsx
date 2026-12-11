import type { Register } from 'claude-code'

// A horned helmet in block characters: a rounded skull with a
// comb ridge, an eye slit with a lit lip, a visor that comes to a pointed chin,
// and two thick horns sweeping out and up to pale tips, set just off the helmet.
// Mirrored character for character about the middle column, the ridge (lit
// left, shadowed right), so it stays symmetric even where colours are lost.
const STEEL = '#a7aeb8'
const DOME_SHADOW = '#858c96'
const SHADOW = '#6f7680'
const HORN = '#8c5a2b'
const HORN_MID = '#b8844c'
const HORN_TIP = '#dcc29a'

type Segment = { text: string; color?: string }

// Every row is SPRITE_WIDTH cells; rows are kept as segments, never as JSX
// text, so their leading spaces survive.
const SPRITE_WIDTH = 18

const SPRITE: readonly (readonly Segment[])[] = [
  [{ text: '  ' }, { text: '▟', color: HORN_TIP }, { text: '           ' }, { text: '▐▖', color: HORN_TIP }],
  [
    { text: '▗█▛', color: HORN_MID },
    { text: '  ' },
    { text: '▗▄▄', color: STEEL },
    { text: '▌', color: STEEL },
    { text: '▙▄▄', color: DOME_SHADOW },
    { text: '  ' },
    { text: '▝█▙', color: HORN_MID },
  ],
  [
    { text: '██', color: HORN },
    { text: '  ' },
    { text: '▟███', color: STEEL },
    { text: '▌', color: STEEL },
    { text: '████▖', color: DOME_SHADOW },
    { text: ' ' },
    { text: '▐█▌', color: HORN },
  ],
  [
    { text: '▝▜█▌', color: HORN },
    { text: '████', color: STEEL },
    { text: '▌', color: STEEL },
    { text: '████', color: DOME_SHADOW },
    { text: '▌', color: DOME_SHADOW },
    { text: '██▀', color: HORN },
  ],
  [{ text: '    ' }, { text: '▙▄▄▄▄▄▄▄▄▌', color: STEEL }],
  [
    { text: '    ' },
    { text: '▝███', color: STEEL },
    { text: '▌', color: STEEL },
    { text: '███▛', color: SHADOW },
  ],
  [
    { text: '      ' },
    { text: '▀▜', color: STEEL },
    { text: '▌', color: STEEL },
    { text: '█▀▘', color: SHADOW },
  ],
]

export const register: Register = on => {
  // Synchronous on purpose: the stock logo stays up until the first answer.
  on('ui.render', { component: 'Welcome' }, ($, e) => {
    const { Box, Text } = $.ui.resolve(e)
    const { version, model, plan, cwd, agent } = e.props
    let modelLine = model

    if (plan) {
      modelLine = `${model} · ${plan}`
    }

    return (
      <Box flexDirection="row" alignItems="center" gap={2}>
        <Box flexDirection="column" width={SPRITE_WIDTH} flexShrink={0}>
          {SPRITE.map(row => (
            <Box flexDirection="row">
              {row.map(segment => (
                <Text color={segment.color}>
                  {segment.text}
                </Text>
              ))}
            </Box>
          ))}
        </Box>
        <Box flexDirection="column" flexShrink={1}>
          <Text wrap="truncate-end">
            <Text bold>Claude Code</Text>
            <Text dimColor>{` v${version}`}</Text>
          </Text>
          <Text dimColor wrap="truncate-end">
            {modelLine}
          </Text>
          {agent ? (
            <Text dimColor wrap="truncate-end">
              {`Agent: ${agent}`}
            </Text>
          ) : null}
          {cwd ? (
            <Text dimColor wrap="truncate-end">
              {cwd}
            </Text>
          ) : null}
        </Box>
      </Box>
    )
  })
}
