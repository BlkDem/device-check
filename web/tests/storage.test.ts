import { describe, expect, it } from 'vitest'
import { severityRank, spaceLevel } from '../lib/storage'

const GIB = 1024 ** 3

// Same cases as the agent's HealthEngineTests.Space_levels: the bar colour must match the alert.
describe('spaceLevel', () => {
  it.each([
    [50, 500, 'normal'],
    [20, 49, 'warning'],
    [15, 60, 'normal'],
    [8, 45, 'warning'],
    [8, 20, 'critical'],
    [4, 140, 'warning'],
    [4, 20, 'critical'],
    [4, 9, 'emergency'],
  ] as const)('%d%% and %d GiB free → %s', (pct, gib, level) => {
    expect(spaceLevel(pct, gib * GIB)).toBe(level)
  })
})

describe('severityRank', () => {
  it('orders from the most severe', () => {
    expect(['info', 'critical', 'warning', 'emergency'].sort((a, b) => severityRank(a) - severityRank(b))).toEqual(['emergency', 'critical', 'warning', 'info'])
    expect(severityRank('other')).toBe(4)
  })
})
