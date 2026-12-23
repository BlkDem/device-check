import type { StorageHealthReport } from './storage'
import type { Limitation } from './types'

/** DiskTestReport v1.0 — drive speed / sustained write test run by the Windows Agent (agent ≥ 0.9, /api/disk/test). */
export interface DiskTestReport {
  schema_version: '1.0'
  kind: 'disk_test'
  id: string
  mode: DiskMode
  state: 'running' | 'done' | 'stopped' | 'failed'
  phase: 'prepare' | 'measure' | 'write' | 'verify' | 'done'
  /** user | no_viewer | agent_exit | error */
  stop_reason: string | null
  started_at: string
  finished_at: string | null
  elapsed_ms: number
  progress: number | null
  agent_version: string
  target: {
    volume: string
    label: string | null
    filesystem: string | null
    drive_type: string | null
    total_bytes: number | null
    free_bytes: number | null
    disk_number: number | null
    model: string | null
    bus_type: string | null
    media_type: string | null
  }
  link: { current_gen: number | null; current_width: number | null; max_gen: number | null; max_width: number | null; current_mbps: number | null; max_mbps: number | null; downgraded: boolean } | null
  file_bytes: number
  /** "seq1m_q8t1:read" while that measurement runs */
  current: string | null
  results: DiskResult[]
  written_bytes: number
  verified_bytes: number
  verify_errors: number
  cache: { exhausted: boolean; cache_bytes: number | null; before_mbps: number | null; after_mbps: number | null } | null
  timeline: DiskSample[]
  timeline_from: number
  timeline_total: number
  summary: { max_temperature_c: number | null; seq_read_percent_of_link: number | null; avg_write_mbps: number | null; avg_read_mbps: number | null }
  limitations: Limitation[]
  /** failure detail; "disk_full" when the volume ran out of space */
  error: string | null
}

export type DiskMode = 'speed' | 'sustained'
export interface DiskResult { test: string; op: 'read' | 'write'; mbps: number; iops: number; latency_us: number; bytes: number; ms: number }
export interface DiskSample { t_ms: number; phase: string; bytes: number; mbps: number; temperature_c: number | null }

export const DISK_TESTS = ['seq1m_q8t1', 'seq1m_q1t1', 'rnd4k_q32t1', 'rnd4k_q1t1'] as const
export const DISK_OPS = ['read', 'write'] as const

export const diskResult = (r: DiskTestReport | null, test: string, op: string) => r?.results.find((x) => x.test === test && x.op === op) ?? null

/** Appends the new part of a timeline (GET ?since=N returns samples from index N). */
export function mergeSamples<T>(have: readonly T[], r: { timeline: T[]; timeline_from: number }): T[] {
  if (r.timeline_from > have.length) return [...have]
  return [...have.slice(0, r.timeline_from), ...r.timeline]
}

export interface TestVolume {
  letter: string
  label: string | null
  filesystem: string | null
  driveType: string
  total: number | null
  free: number | null
  model: string | null
  bus: string | null
}

/**
 * Volumes the agent can test: on a physical drive (cloud and virtual drives such as Google Drive are "other volumes"),
 * with a letter, fixed or removable.
 */
export function testVolumes(report: StorageHealthReport | null): TestVolume[] {
  if (!report) return []
  const sh = report.storage_health
  const out: TestVolume[] = []
  const add = (v: (typeof sh.other_volumes)[number], model: string | null, bus: string | null) => {
    const letter = v.letter.value
    const type = v.drive_type.value
    if (!letter || (type !== 'fixed' && type !== 'removable') || out.some((x) => x.letter === letter)) return
    out.push({ letter, label: v.label.value, filesystem: v.filesystem.value, driveType: type, total: v.total_bytes.value, free: v.free_bytes.value, model, bus })
  }
  for (const d of sh.devices) for (const v of d.volumes) add(v, d.model.value, d.bus_type.value)
  return out.sort((a, b) => a.letter.localeCompare(b.letter))
}

export type DiskVerdict = 'good' | 'errors' | 'link_downgraded' | 'low_space' | 'usb2' | 'stopped' | 'failed'

/** Outcome for the result card; data errors outrank everything, then a slow link, then an almost full SSD. */
export function diskVerdict(r: DiskTestReport): DiskVerdict {
  if (r.verify_errors > 0) return 'errors'
  if (r.state === 'failed') return 'failed'
  if (r.state === 'stopped') return 'stopped'
  if (r.link?.downgraded) return 'link_downgraded'
  const seq = diskResult(r, 'seq1m_q8t1', 'read')?.mbps ?? r.summary.avg_read_mbps
  const write = diskResult(r, 'seq1m_q8t1', 'write')?.mbps ?? r.summary.avg_write_mbps
  // Writes several times slower than reads on an almost full SSD: its fast cache has no room.
  if (r.limitations.some((l) => l.code === 'ssd_low_free_space') && seq && write && write < seq / 4) return 'low_space'
  if (r.target.bus_type === 'usb' && seq !== null && seq !== undefined && seq < 45) return 'usb2'
  return 'good'
}

/** "PCIe 4.0 ×4". */
export function pcieLabel(gen: number | null, width: number | null): string | null {
  if (!gen) return null
  const v = ['1.0', '2.0', '3.0', '4.0', '5.0', '6.0'][gen - 1] ?? String(gen)
  return width ? `PCIe ${v} ×${width}` : `PCIe ${v}`
}
