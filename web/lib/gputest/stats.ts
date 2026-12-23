// Pure measurement helpers of the GPU test (unit-tested).

/** p in 0..100, linear interpolation between ranks. */
export function percentile(values: readonly number[], p: number): number | null {
  if (!values.length) return null
  const s = [...values].sort((a, b) => a - b)
  const k = (s.length - 1) * Math.min(100, Math.max(0, p)) / 100
  const lo = Math.floor(k), hi = Math.ceil(k)
  return s[lo]! + (s[hi]! - s[lo]!) * (k - lo)
}

export interface FrameStats {
  frames: number
  avgFps: number | null
  /** "1 % low": the average FPS scaled by how much slower the 99th-percentile frame is than the median one. */
  low1Fps: number | null
  /** Median / 99th-percentile frame time, %: 100 = perfectly even frame pacing. */
  stability: number | null
}

/**
 * Throughput comes from the wall clock (frames / seconds); pacing from the frame-time distribution. GPU timestamps
 * measure only the frame's own passes, so the 1 % low is derived as avgFps × median / p99 rather than 1000 / p99:
 * it stays consistent with the average whatever the overhead between frames.
 * @param paceMs per-frame times for the distribution (GPU timestamps, or smoothed completion intervals)
 */
export function frameStats(paceMs: readonly number[], seconds: number, frames: number): FrameStats {
  const avgFps = seconds > 0 && frames > 0 ? frames / seconds : null
  const p50 = percentile(paceMs, 50)
  const p99 = percentile(paceMs, 99)
  const ratio = p50 && p99 && p99 > 0 ? Math.min(1, p50 / p99) : null
  return {
    frames,
    avgFps,
    low1Fps: avgFps !== null && ratio !== null ? avgFps * ratio : null,
    stability: ratio !== null ? Math.round(ratio * 1000) / 10 : null,
  }
}

/**
 * Completion intervals as the browser reports them come in bursts (two frames finished in one event-loop turn look
 * like a long and a near-zero interval); a moving average over a few frames restores a usable distribution.
 */
export function smoothIntervals(ms: readonly number[], window = 4): number[] {
  const out: number[] = []
  for (let i = window - 1; i < ms.length; i++) {
    let sum = 0
    for (let k = 0; k < window; k++) sum += ms[i - k]!
    out.push(sum / window)
  }
  return out
}

export interface TimelinePoint {
  /** seconds since the start of the test */
  t: number
  fps: number | null
  temp?: number | null
  clock?: number | null
  load?: number | null
  power?: number | null
}

/**
 * Throttling: average FPS of the last minute against the first minute (after a 15 s warm-up), for runs of at least
 * three minutes; null when too short. Positive = the card got slower as it heated up.
 */
export function fpsDrop(points: readonly TimelinePoint[]): number | null {
  const p = points.filter((x) => x.fps !== null && x.fps > 0 && x.t >= 15)
  if (p.length < 2 || p[p.length - 1]!.t - p[0]!.t < 150) return null
  const t0 = p[0]!.t, t1 = p[p.length - 1]!.t
  const avg = (xs: TimelinePoint[]) => xs.reduce((s, x) => s + x.fps!, 0) / xs.length
  const head = avg(p.filter((x) => x.t < t0 + 60))
  const tail = avg(p.filter((x) => x.t > t1 - 60))
  return head > 0 ? Math.max(0, Math.round(((head - tail) / head) * 1000) / 10) : null
}

export const maxOf = (xs: readonly (number | null | undefined)[]): number | null => {
  const v = xs.filter((x): x is number => typeof x === 'number')
  return v.length ? Math.max(...v) : null
}

export const avgOf = (xs: readonly (number | null | undefined)[]): number | null => {
  const v = xs.filter((x): x is number => typeof x === 'number')
  return v.length ? v.reduce((a, b) => a + b, 0) / v.length : null
}

/** PCG hash (Jarzynski & Olano), identical to the WGSL one: the integer check compares the GPU with this. */
export function pcg(v: number): number {
  const state = (Math.imul(v >>> 0, 747796405) + 2891336453) >>> 0
  const word = Math.imul(((state >>> ((state >>> 28) + 4)) ^ state) >>> 0, 277803737) >>> 0
  return ((word >>> 22) ^ word) >>> 0
}

/** CPU reference of the GPU integer check: sum (mod 2^32) over invocations of a PCG chain. */
export function intCheckReference(invocations: number, iterations: number): number {
  let sum = 0
  for (let id = 0; id < invocations; id++) {
    let x = (Math.imul(id, 2654435761) + 1) >>> 0
    for (let i = 0; i < iterations; i++) x = pcg((x ^ i) >>> 0)
    sum = (sum + x) >>> 0
  }
  return sum
}

export type Verdict = 'stable' | 'errors' | 'device_lost' | 'throttling' | 'unknown'

/** Overall outcome for the result card. Errors and a driver reset outrank throttling. */
export function verdict(r: { errors: number; deviceLost: boolean; fpsDrop: number | null; frames: number }): Verdict {
  if (r.deviceLost) return 'device_lost'
  if (r.errors > 0) return 'errors'
  if (r.frames === 0) return 'unknown'
  if (r.fpsDrop !== null && r.fpsDrop >= 10) return 'throttling'
  return 'stable'
}
