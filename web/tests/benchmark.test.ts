import { describe, expect, it } from 'vitest'
import { barPercent, toGbps } from '../lib/benchmark'
import { field } from '../lib/field'
import { formatValue } from '../lib/format'
import type { SpdProfile } from '../lib/types'

const t = (k: string) => k.replace('unit.', '')
const has = () => false

describe('memory benchmark helpers', () => {
  it('bandwidth is decimal GB/s with one decimal', () => {
    expect(toGbps(89_600_000_000)).toBe(89.6)
    expect(toGbps(38_440_000_000)).toBe(38.4)
  })

  it('bar is a clamped share of the theoretical peak', () => {
    expect(barPercent(44_800_000_000, 89_600_000_000)).toBe(50)
    expect(barPercent(120e9, 89.6e9)).toBe(100)
    expect(barPercent(10e9, null)).toBe(0)
    expect(barPercent(null, 89.6e9)).toBe(0)
  })
})

describe('memory formats', () => {
  it('bps', () => {
    expect(formatValue(field(89_600_000_000, 'derived', 'detected'), 'bps', t, has, 'en')).toBe('89.6 gbps')
  })

  it('spd profiles', () => {
    const p: SpdProfile[] = [
      { kind: 'jedec', name: 'JEDEC', speed_mts: 4800, timings: '40-39-39-77', voltage_mv: 1100 },
      { kind: 'xmp', name: 'XMP 1', speed_mts: 6000, timings: '30-38-38-96', voltage_mv: 1350 },
    ]
    expect(formatValue(field(p, 'SPD', 'exact'), 'profiles', t, has, 'en')).toBe('JEDEC 4,800 mts 40-39-39-77 1.10 v; XMP 1 6,000 mts 30-38-38-96 1.35 v')
  })
})
