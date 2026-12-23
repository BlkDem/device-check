import type { Limitation } from './types'

/** CpuTestReport v1.0 — CPU benchmark / stress test run by the Windows Agent (agent ≥ 0.8, /api/cpu/test). */
export interface CpuTestReport {
  schema_version: '1.0'
  kind: 'cpu_test'
  id: string
  mode: CpuMode
  load: CpuLoad | null
  state: 'running' | 'done' | 'stopped' | 'failed'
  phase: 'reference' | 'multi_thread' | 'single_thread' | 'stress' | 'done'
  /** user | no_viewer | agent_exit | error */
  stop_reason: string | null
  started_at: string
  finished_at: string | null
  elapsed_ms: number
  duration_s: number | null
  progress: number | null
  threads: number
  instruction_set: string
  agent_version: string
  cpu_model: string | null
  image: {
    width: number
    height: number
    tile: number
    tiles_x: number
    tiles_y: number
    tiles_done: number
    version: number
    active: number[]
    error_tiles: number[]
  }
  benchmark: {
    single_thread_score: number | null
    multi_thread_score: number | null
    scaling: number | null
    single_thread_samples_per_sec: number | null
    multi_thread_samples_per_sec: number | null
  } | null
  stress: { units: number; active_core: number | null; core_round: number | null; cores: number | null } | null
  errors: number
  first_error_ms: number | null
  workers: { index: number; cpu: number; core: number; efficiency_class: number; units: number; errors: number; active: boolean }[]
  timeline: CpuSample[]
  timeline_from: number
  timeline_total: number
  summary: {
    avg_clock_mhz: number | null
    min_clock_mhz: number | null
    max_clock_mhz: number | null
    max_temperature_c: number | null
    avg_power_w: number | null
    max_power_w: number | null
    clock_drop_percent: number | null
  }
  limitations: Limitation[]
  error: string | null
}

export type CpuMode = 'benchmark' | 'stress'
export type CpuLoad = 'render' | 'heat' | 'cycle'

export interface CpuSample {
  t_ms: number
  clock_mhz: number | null
  max_clock_mhz: number | null
  load_percent: number | null
  temperature_c: number | null
  power_w: number | null
}

/** Appends the new part of the timeline (GET ?since=N returns samples from index N). */
export function mergeTimeline(have: readonly CpuSample[], r: Pick<CpuTestReport, 'timeline' | 'timeline_from'>): CpuSample[] {
  if (r.timeline_from > have.length) return [...have] // a gap: keep what we have, the next poll asks again
  return [...have.slice(0, r.timeline_from), ...r.timeline]
}

/** Per physical core: its logical processors, units and errors (for the core map). */
export function coreMap(workers: CpuTestReport['workers']) {
  const cores = new Map<number, { core: number; cpus: number[]; units: number; errors: number; active: boolean; efficiency: number }>()
  for (const w of workers) {
    const c = cores.get(w.core) ?? { core: w.core, cpus: [], units: 0, errors: 0, active: false, efficiency: w.efficiency_class }
    c.cpus.push(w.cpu)
    c.units += w.units
    c.errors += w.errors
    c.active ||= w.active
    cores.set(w.core, c)
  }
  return [...cores.values()].sort((a, b) => a.core - b.core)
}

export type CpuVerdict = 'stable' | 'errors' | 'throttling' | 'stopped' | 'failed'

export function cpuVerdict(r: CpuTestReport): CpuVerdict {
  if (r.state === 'failed') return 'failed'
  if (r.errors > 0) return 'errors'
  if (r.state === 'stopped' && r.mode === 'benchmark') return 'stopped'
  if ((r.summary.clock_drop_percent ?? 0) >= 10) return 'throttling'
  return 'stable'
}
