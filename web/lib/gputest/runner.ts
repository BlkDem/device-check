import { FurRenderer, PRESETS, RESOLUTIONS, type CheckResult, type GpuAdapterLite, type Preset, type ResolutionKey } from './renderer'
import { INT_CHECK } from './shaders'
import { fpsDrop, frameStats, intCheckReference, smoothIntervals, verdict, type TimelinePoint, type Verdict } from './stats'

export type GpuMode = 'benchmark' | 'stress'

export interface GpuRunConfig {
  mode: GpuMode
  preset: Preset
  resolution: ResolutionKey
  /** Stress: seconds, null = until stopped. The benchmark always measures 60 s. */
  durationS: number | null
}

export interface GpuLive {
  phase: 'warmup' | 'running'
  /** Measured seconds (after the warm-up). */
  elapsed: number
  remaining: number | null
  fps: number | null
  frameMs: number | null
  frames: number
  errors: number
  checks: number
  width: number
  height: number
}

export interface GpuSensorsNow {
  temp: number | null
  clock: number | null
  load: number | null
  power: number | null
}

export interface GpuResult {
  mode: GpuMode
  preset: Preset
  resolution: ResolutionKey
  width: number
  height: number
  strands: number
  seconds: number
  frames: number
  avgFps: number | null
  low1Fps: number | null
  stability: number | null
  /** Benchmark: frames rendered in the 60 s of measurement. */
  score: number | null
  errors: number
  checks: number
  deviceLost: boolean
  /** benchmark interrupted because the tab was hidden, or the user pressed Stop */
  interrupted: 'hidden' | 'stopped' | null
  fpsDrop: number | null
  verdict: Verdict
  timeline: TimelinePoint[]
  adapter: GpuAdapterLite
  finishedAt: string
}

export const BENCHMARK_SECONDS = 60
const WARMUP_SECONDS = 3
const CHECK_EVERY_MS = 5000
const IN_FLIGHT = 3

/**
 * Drives the renderer. Measurement is not tied to the display: frames are submitted as fast as the GPU completes them
 * (up to three in flight), and the time between two completions is the GPU frame time. The canvas is refreshed once
 * per display frame with the latest picture. A check job runs every 5 s; its hashes must never change.
 */
export class GpuTestRunner {
  private running = false
  private stopRequested = false
  private previewing = false
  private raf = 0
  private lost = false
  private intRef: number | null = null
  /** Interval of the check job (ms). */
  checkEveryMs = CHECK_EVERY_MS
  /** Frame times of the last run (ms): completion intervals and GPU timestamps, for diagnostics. */
  lastFrameMs: number[] = []
  lastGpuMs: number[] = []

  constructor(readonly renderer: FurRenderer, private readonly canvas: HTMLCanvasElement) {
    renderer.onLost = () => { this.lost = true }
  }

  get busy() { return this.running }
  get deviceLost() { return this.lost }

  /** Canvas backing store = its CSS size × device pixel ratio (at most 4K). */
  fitCanvas() {
    const dpr = Math.min(window.devicePixelRatio || 1, 2)
    const w = Math.min(3840, Math.max(64, Math.round(this.canvas.clientWidth * dpr)))
    const h = Math.min(2160, Math.max(64, Math.round(this.canvas.clientHeight * dpr)))
    if (this.canvas.width !== w || this.canvas.height !== h) {
      this.canvas.width = w
      this.canvas.height = h
    }
    return [w, h] as const
  }

  private sizeFor(key: ResolutionKey): [number, number] {
    if (key === 'window') return [...this.fitCanvas()] as [number, number]
    return RESOLUTIONS[key]
  }

  /** Live scene at the display refresh rate (one frame in flight at most). */
  startPreview(preset: Preset) {
    if (this.running) return
    this.stopPreview()
    this.renderer.setPreset(preset)
    this.previewing = true
    let last = performance.now()
    let pending = false
    const tick = (now: number) => {
      if (!this.previewing || this.lost) return
      if (!pending) {
        const [w, h] = this.fitCanvas()
        this.renderer.resize(w, h)
        this.renderer.render(Math.min(1 / 30, Math.max(1 / 240, (now - last) / 1000)))
        this.renderer.present()
        last = now
        pending = true
        this.renderer.device.queue.onSubmittedWorkDone().then(() => { pending = false })
      }
      this.raf = requestAnimationFrame(tick)
    }
    this.raf = requestAnimationFrame(tick)
  }

  stopPreview() {
    this.previewing = false
    cancelAnimationFrame(this.raf)
  }

  stop() {
    this.stopRequested = true
  }

  async run(cfg: GpuRunConfig, hooks: { onLive?: (l: GpuLive) => void; onPoint?: (p: TimelinePoint) => void; sensors?: () => GpuSensorsNow | null } = {}): Promise<GpuResult> {
    if (this.running) throw new Error('already running')
    this.stopPreview()
    this.running = true
    this.stopRequested = false
    const r = this.renderer
    r.setPreset(cfg.preset)
    const [w, h] = this.sizeFor(cfg.resolution)
    r.resize(w, h)
    this.intRef ??= intCheckReference(INT_CHECK.invocations, INT_CHECK.iterations)
    const limit = cfg.mode === 'benchmark' ? BENCHMARK_SECONDS : cfg.durationS

    const frameMs: number[] = []
    const gpuMs: number[] = []
    const timeline: TimelinePoint[] = []
    let errors = 0, checks = 0
    let reference: CheckResult | null = null
    let interrupted: GpuResult['interrupted'] = null
    const inflight: Promise<void>[] = []
    const started = performance.now()
    let measureStart = 0, lastDone = 0, avgDt = 1 / 60
    let secStart = 0, secFrames = 0, secMs = 0, lastLive = 0
    let nextCheck = started + 2000

    const present = () => {
      if (!this.running) return
      if (cfg.resolution === 'window') this.fitCanvas()
      r.present()
      this.raf = requestAnimationFrame(present)
    }
    this.raf = requestAnimationFrame(present)

    const onCheck = (c: CheckResult | null) => {
      if (!c) return
      checks++
      if (c.int !== this.intRef) errors++ // the integer chain is also compared with the CPU, absolutely
      if (!reference) reference = c
      else if (c.image !== reference.image || c.sim !== reference.sim) errors++
    }

    try {
      while (!this.stopRequested && !this.lost) {
        r.render(Math.min(1 / 30, Math.max(1 / 240, avgDt)))
        inflight.push(r.device.queue.onSubmittedWorkDone())
        if (inflight.length < IN_FLIGHT) continue
        await inflight.shift()
        const now = performance.now()
        if (lastDone) {
          const ms = now - lastDone
          avgDt = avgDt * 0.9 + (ms / 1000) * 0.1
          if (measureStart) {
            frameMs.push(ms)
            secFrames++
            secMs += ms
          }
        }
        lastDone = now

        if (!measureStart && now - started >= WARMUP_SECONDS * 1000) {
          measureStart = now
          secStart = now
          r.takeGpuTimes() // drop the warm-up frames
        }
        if (measureStart) for (const g of r.takeGpuTimes()) gpuMs.push(g)
        if (document.hidden && cfg.mode === 'benchmark') { interrupted = 'hidden'; break }

        const elapsed = measureStart ? (now - measureStart) / 1000 : 0
        if (measureStart && now - secStart >= 1000) {
          const s = hooks.sensors?.() ?? null
          const point: TimelinePoint = { t: Math.round(elapsed), fps: secFrames / ((now - secStart) / 1000), temp: s?.temp, clock: s?.clock, load: s?.load, power: s?.power }
          timeline.push(point)
          hooks.onPoint?.(point)
          secStart = now
          secFrames = 0
          secMs = 0
        }
        if (now - lastLive >= 250) {
          lastLive = now
          const last = frameMs.slice(-30)
          const mean = last.length ? last.reduce((a, b) => a + b, 0) / last.length : null
          hooks.onLive?.({
            phase: measureStart ? 'running' : 'warmup', elapsed, remaining: limit ? Math.max(0, limit - elapsed) : null,
            fps: mean ? 1000 / mean : null, frameMs: mean, frames: frameMs.length, errors, checks, width: w, height: h,
          })
        }
        if (now >= nextCheck) {
          nextCheck = now + this.checkEveryMs
          void r.check().then(onCheck).catch(() => {})
        }
        if (limit && elapsed >= limit) break
      }
      if (this.stopRequested && !(limit && frameMs.length && (performance.now() - measureStart) / 1000 >= limit)) interrupted ??= 'stopped'
      await Promise.allSettled(inflight)
      for (const g of r.takeGpuTimes()) gpuMs.push(g)
      // One last check so short runs are verified too.
      if (!this.lost) onCheck(await r.check().catch(() => null))
    } finally {
      cancelAnimationFrame(this.raf)
      this.running = false
    }

    this.lastFrameMs = frameMs
    this.lastGpuMs = gpuMs
    const seconds = measureStart ? frameMs.reduce((a, b) => a + b, 0) / 1000 : 0
    // Throughput from the wall clock; frame pacing (1 % low) from GPU timestamps when most frames have one (completion
    // intervals are quantized by the browser's event loop), else from smoothed intervals.
    const stats = frameStats(gpuMs.length >= frameMs.length * 0.5 ? gpuMs : smoothIntervals(frameMs), seconds, frameMs.length)
    const drop = fpsDrop(timeline)
    return {
      mode: cfg.mode, preset: cfg.preset, resolution: cfg.resolution, width: w, height: h, strands: PRESETS[cfg.preset].strands,
      seconds: Math.round(seconds * 10) / 10, frames: stats.frames, avgFps: stats.avgFps, low1Fps: stats.low1Fps, stability: stats.stability,
      score: cfg.mode === 'benchmark' && !interrupted && !this.lost ? stats.frames : null,
      errors, checks, deviceLost: this.lost, interrupted, fpsDrop: drop,
      verdict: verdict({ errors, deviceLost: this.lost, fpsDrop: drop, frames: stats.frames }),
      timeline, adapter: r.info, finishedAt: new Date().toISOString(),
    }
  }
}
