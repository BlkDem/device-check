import { describe, expect, it } from 'vitest'
import { diskVerdict, mergeSamples, pcieLabel, testVolumes, type DiskTestReport } from '../lib/disktest'
import type { StorageHealthReport } from '../lib/storage'

const f = <T>(value: T | null) => ({ value, source: 't', confidence: value === null ? 'unavailable' : 'exact', collected_at: '' }) as never

describe('drive test helpers', () => {
  it('lists fixed and removable volumes with a letter, once', () => {
    const vol = (letter: string | null, type: string, free = 100) => ({ id: letter ?? 'x', letter: f(letter), label: f(null), filesystem: f('NTFS'), drive_type: f(type), total_bytes: f(1000), free_bytes: f(free) })
    const report = {
      storage_health: {
        devices: [
          { model: f('CT1000P3PSSD8'), bus_type: f('nvme'), volumes: [vol('C:', 'fixed'), vol(null, 'fixed'), vol('C:', 'fixed')] },
          { model: f('USB Stick'), bus_type: f('usb'), volumes: [vol('E:', 'removable'), vol('Z:', 'remote')] },
        ],
        other_volumes: [vol('G:', 'fixed')], // a cloud drive: no physical disk
      },
    } as unknown as StorageHealthReport
    const v = testVolumes(report)
    expect(v.map((x) => x.letter)).toEqual(['C:', 'E:'])
    expect(v[0]).toMatchObject({ model: 'CT1000P3PSSD8', bus: 'nvme', driveType: 'fixed' })
    expect(testVolumes(null)).toEqual([])
  })

  it('verdict: data errors first, then the link, then USB 2.0 speeds', () => {
    const base = {
      state: 'done', verify_errors: 0, link: null, results: [], target: { bus_type: 'nvme' }, limitations: [],
      summary: { avg_read_mbps: null },
    } as unknown as DiskTestReport
    const r = (o: Partial<DiskTestReport>) => ({ ...base, ...o }) as DiskTestReport
    expect(diskVerdict(base)).toBe('good')
    expect(diskVerdict(r({ verify_errors: 3, state: 'failed' }))).toBe('errors')
    expect(diskVerdict(r({ link: { current_gen: 3, current_width: 4, max_gen: 4, max_width: 4, current_mbps: 3938, max_mbps: 7877, downgraded: true } }))).toBe('link_downgraded')
    expect(diskVerdict(r({ target: { bus_type: 'usb' } as DiskTestReport['target'], results: [{ test: 'seq1m_q8t1', op: 'read', mbps: 38, iops: 38, latency_us: 1, bytes: 1, ms: 1 }] }))).toBe('usb2')
    expect(diskVerdict(r({ state: 'stopped' }))).toBe('stopped')
    const seq = (read: number, write: number) => [
      { test: 'seq1m_q8t1', op: 'read', mbps: read, iops: 1, latency_us: 1, bytes: 1, ms: 1 },
      { test: 'seq1m_q8t1', op: 'write', mbps: write, iops: 1, latency_us: 1, bytes: 1, ms: 1 },
    ] as DiskTestReport['results']
    const full = [{ section: 'disk_test', code: 'ssd_low_free_space' }]
    expect(diskVerdict(r({ results: seq(4700, 80), limitations: full }))).toBe('low_space')
    expect(diskVerdict(r({ results: seq(4700, 3000), limitations: full }))).toBe('good')
    expect(diskVerdict(r({ results: seq(4700, 80), limitations: [] }))).toBe('good')
  })

  it('PCIe label and timeline merge', () => {
    expect(pcieLabel(4, 4)).toBe('PCIe 4.0 ×4')
    expect(pcieLabel(3, null)).toBe('PCIe 3.0')
    expect(pcieLabel(null, 4)).toBeNull()
    expect(mergeSamples([1, 2], { timeline: [3], timeline_from: 2 })).toEqual([1, 2, 3])
    expect(mergeSamples([1, 2], { timeline: [9], timeline_from: 5 })).toEqual([1, 2])
  })
})
