import { describe, expect, it } from 'vitest'
import { coreMap, cpuVerdict, mergeTimeline, type CpuTestReport } from '../lib/cputest'
import { identity, invertRigid, multiply, rigid } from '../lib/gputest/math'
import { fpsDrop, frameStats, intCheckReference, pcg, percentile, smoothIntervals, verdict } from '../lib/gputest/stats'
import { matchGpu, val, type GpuSensors } from '../lib/sensors'
import type { Field } from '../lib/types'

const f = <T>(value: T | null, confidence: Field<T>['confidence'] = 'exact'): Field<T> => ({ value, source: 'test', confidence, collected_at: '' } as Field<T>)

describe('GPU test statistics', () => {
  it('percentile interpolates between ranks', () => {
    expect(percentile([1, 2, 3, 4], 50)).toBe(2.5)
    expect(percentile([10], 99)).toBe(10)
    expect(percentile([], 50)).toBeNull()
  })

  it('1 % low follows the average and the frame-time spread', () => {
    const even = frameStats(Array(100).fill(10), 1, 100)
    expect(even.avgFps).toBe(100)
    expect(even.low1Fps).toBe(100)
    expect(even.stability).toBe(100)
    // a few slow frames: the low drops below the average, never above it
    const spiky = frameStats([...Array(98).fill(10), 30, 30], 1.04, 100)
    expect(spiky.low1Fps!).toBeLessThan(spiky.avgFps!)
    expect(frameStats([], 0, 0).avgFps).toBeNull()
  })

  it('smoothing removes the burst artefact of completion intervals', () => {
    // pairs reported together: 20 ms, ~0 ms, 20 ms, ~0 ms… really 10 ms each
    const raw = Array.from({ length: 40 }, (_, i) => (i % 2 ? 0.2 : 19.8))
    const s = smoothIntervals(raw)
    expect(Math.max(...s) - Math.min(...s)).toBeLessThan(0.01)
    expect(s[0]).toBeCloseTo(10, 5)
  })

  it('fps drop needs three minutes and compares the first and last minute', () => {
    const pts = Array.from({ length: 200 }, (_, t) => ({ t, fps: t < 100 ? 100 : 80 }))
    expect(fpsDrop(pts)).toBe(20)
    expect(fpsDrop(pts.slice(0, 120))).toBeNull()
  })

  it('PCG and the integer check reference are stable (the GPU must give the same numbers)', () => {
    expect(pcg(0)).toBe(pcg(0))
    expect(pcg(1)).not.toBe(pcg(2))
    expect(pcg(0xFFFFFFFF)).toBeGreaterThanOrEqual(0)
    expect(intCheckReference(64, 32)).toBe(intCheckReference(64, 32))
    expect(intCheckReference(64, 32)).not.toBe(intCheckReference(64, 33))
  })

  it('verdict: errors and a driver reset outrank throttling', () => {
    expect(verdict({ errors: 0, deviceLost: false, fpsDrop: 3, frames: 100 })).toBe('stable')
    expect(verdict({ errors: 0, deviceLost: false, fpsDrop: 12, frames: 100 })).toBe('throttling')
    expect(verdict({ errors: 2, deviceLost: false, fpsDrop: 12, frames: 100 })).toBe('errors')
    expect(verdict({ errors: 2, deviceLost: true, fpsDrop: null, frames: 100 })).toBe('device_lost')
    expect(verdict({ errors: 0, deviceLost: false, fpsDrop: null, frames: 0 })).toBe('unknown')
  })

  it('rigid transforms invert', () => {
    const m = rigid([0.3, 1, 0.2], 1.1, [1, -2, 0.5])
    const p = multiply(m, invertRigid(m))
    const id = identity()
    p.forEach((v, i) => expect(v).toBeCloseTo(id[i]!, 5))
  })
})

describe('sensors', () => {
  const none = () => f<number>(null, 'unavailable')
  const gpu = (vendor: string, load: number | null): GpuSensors => ({
    id: vendor, name: f(vendor), vendor_id: f(vendor), load_percent: f<number>(load, load === null ? 'unavailable' : 'exact'),
    temperature_c: none(), core_clock_mhz: none(), core_clock_max_mhz: none(), memory_clock_mhz: none(), memory_clock_max_mhz: none(),
    voltage_mv: none(), power_percent: none(), fan_rpm: none(), dedicated_used_bytes: none(), shared_used_bytes: none(),
  })

  it('matches the WebGPU adapter by PCI vendor, the busiest one among several', () => {
    const list = [gpu('0x1002', 5), gpu('0x10DE', 97), gpu('0x10DE', 3)]
    expect(matchGpu(list, 'amd')?.id).toBe('0x1002')
    expect(matchGpu(list, 'nvidia')?.load_percent.value).toBe(97)
    expect(matchGpu(list, 'intel')).toBeNull()
    expect(matchGpu(list, '')?.load_percent.value).toBe(97)
  })

  it('val() hides unavailable values', () => {
    expect(val(f(5))).toBe(5)
    expect(val(f(5, 'unavailable'))).toBeNull()
    expect(val(null)).toBeNull()
  })
})

describe('CPU test helpers', () => {
  const s = (t_ms: number) => ({ t_ms, clock_mhz: 3000, max_clock_mhz: 3100, load_percent: 100, temperature_c: null, power_w: null })

  it('timeline grows from the index the agent answered from', () => {
    const have = [s(0), s(1000)]
    expect(mergeTimeline(have, { timeline: [s(2000)], timeline_from: 2 })).toHaveLength(3)
    expect(mergeTimeline(have, { timeline: [s(1000), s(2000)], timeline_from: 1 })).toHaveLength(3) // overlap replaced
    expect(mergeTimeline(have, { timeline: [s(9000)], timeline_from: 5 })).toHaveLength(2) // gap: wait for the next poll
  })

  it('core map groups logical processors', () => {
    const w = (index: number, core: number, errors = 0) => ({ index, cpu: index, core, efficiency_class: 1, units: 10, errors, active: index === 3 })
    const m = coreMap([w(0, 0), w(1, 0), w(2, 1, 2), w(3, 1)])
    expect(m).toHaveLength(2)
    expect(m[1]).toMatchObject({ core: 1, cpus: [2, 3], units: 20, errors: 2, active: true })
  })

  it('verdict', () => {
    const r = (o: Partial<CpuTestReport>) => ({ state: 'done', mode: 'stress', errors: 0, summary: { clock_drop_percent: null }, ...o }) as CpuTestReport
    expect(cpuVerdict(r({}))).toBe('stable')
    expect(cpuVerdict(r({ errors: 1 }))).toBe('errors')
    expect(cpuVerdict(r({ summary: { clock_drop_percent: 14 } as CpuTestReport['summary'] }))).toBe('throttling')
    expect(cpuVerdict(r({ state: 'stopped', mode: 'benchmark' }))).toBe('stopped')
    expect(cpuVerdict(r({ state: 'failed', errors: 3 }))).toBe('failed')
  })
})
