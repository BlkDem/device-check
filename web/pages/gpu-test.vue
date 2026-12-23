<script setup lang="ts">
import { agentSensors } from '~/lib/agent'
import { FurRenderer, GpuTestError, PRESETS, PRESET_KEYS, type GpuAdapterLite, type Preset, type ResolutionKey } from '~/lib/gputest/renderer'
import { BENCHMARK_SECONDS, GpuTestRunner, type GpuLive, type GpuMode, type GpuResult } from '~/lib/gputest/runner'
import { avgOf, maxOf, type TimelinePoint } from '~/lib/gputest/stats'
import { matchGpu, val, type SensorsSnapshot } from '~/lib/sensors'
import type { ChartSeries } from '~/components/TestChart.vue'

const { t, locale } = useI18n()
const { agent, report } = useScan()

useSeoMeta({
  title: () => t('seo.gpu.title'),
  description: () => t('seo.gpu.desc'),
  ogTitle: () => `${t('seo.gpu.title')} — Device Check`,
  ogDescription: () => t('seo.gpu.desc'),
})

const canvas = ref<HTMLCanvasElement | null>(null)
const stage = ref<HTMLElement | null>(null)
const status = ref<'init' | 'ready' | 'running' | 'unsupported' | 'lost'>('init')
const unsupported = ref<string>('')
const adapter = ref<GpuAdapterLite | null>(null)
const fullscreen = ref(false)

const mode = ref<GpuMode>('benchmark')
const preset = ref<Preset>('medium')
const resolution = ref<ResolutionKey>('1080p')
const duration = ref<number | null>(600)
const live = ref<GpuLive | null>(null)
const points = ref<TimelinePoint[]>([])
const result = ref<GpuResult | null>(null)

let renderer: FurRenderer | null = null
let runner: GpuTestRunner | null = null

const modeOpts = computed(() => [
  { value: 'benchmark' as GpuMode, label: t('gt.mode.benchmark') },
  { value: 'stress' as GpuMode, label: t('gt.mode.stress') },
])
const presetOpts = computed(() => PRESET_KEYS.map((p) => ({ value: p, label: t(`gt.preset.${p}`), hint: t('gt.strands', { n: PRESETS[p].strands.toLocaleString(locale.value) }) })))
const resOpts = computed(() => (['window', '1080p', '1440p', '4k'] as ResolutionKey[]).map((r) => ({ value: r, label: r === 'window' ? t('gt.res.window') : r })))
const durOpts = computed(() => [300, 900, 1800, null].map((s) => ({ value: s, label: s ? t('tst.minutes', { n: s / 60 }) : t('tst.until_stop') })))

// ---------------------------------------------------------------- sensors (Windows Agent)

const sensors = ref<SensorsSnapshot | null>(null)
const hasSensors = computed(() => !!agent.value?.features.includes('sensors'))
const gpu = computed(() => (sensors.value ? matchGpu(sensors.value.gpus, adapter.value?.vendor) : null))
let sensorTimer: ReturnType<typeof setInterval> | undefined

async function pollSensors() {
  const a = agent.value
  if (!a?.features.includes('sensors') || document.hidden) return
  try { sensors.value = await agentSensors(a.link) } catch {}
}

/** The browser picked the integrated GPU although the agent saw a discrete one. */
const wrongGpu = computed(() => {
  const a = adapter.value
  const gpus = report.value?.gpu ?? []
  const discrete = gpus.find((g) => g.adapter_type.value === 'discrete')
  if (!a?.vendor || !discrete) return null
  const vendor = (discrete.vendor.value ?? '').toLowerCase()
  return vendor && !vendor.includes(a.vendor.toLowerCase()) ? discrete.model.value : null
})

// ---------------------------------------------------------------- lifecycle

onMounted(async () => {
  history.value = loadHistory()
  document.addEventListener('fullscreenchange', onFullscreen)
  document.addEventListener('visibilitychange', onVisibility)
  sensorTimer = setInterval(pollSensors, 1000)
  try {
    renderer = await FurRenderer.create(canvas.value!)
    adapter.value = renderer.info
    runner = new GpuTestRunner(renderer, canvas.value!)
    const runnerLost = renderer.onLost // the runner stops its loop on a lost device: keep its handler
    renderer.onLost = (reason, message) => {
      runnerLost?.(reason, message)
      status.value = 'lost'
    }
    status.value = 'ready'
    runner.startPreview(preset.value)
  } catch (e) {
    unsupported.value = e instanceof GpuTestError ? e.code : 'error'
    status.value = 'unsupported'
  }
})

onBeforeUnmount(() => {
  document.removeEventListener('fullscreenchange', onFullscreen)
  document.removeEventListener('visibilitychange', onVisibility)
  clearInterval(sensorTimer)
  runner?.stop()
  runner?.stopPreview()
  renderer?.destroy()
})

watch(preset, (p) => { if (status.value === 'ready') runner?.startPreview(p) })

function onVisibility() {
  if (status.value !== 'ready') return
  if (document.hidden) runner?.stopPreview()
  else runner?.startPreview(preset.value)
}

function onFullscreen() {
  fullscreen.value = document.fullscreenElement === stage.value
}

function toggleFullscreen() {
  if (document.fullscreenElement) document.exitFullscreen()
  else stage.value?.requestFullscreen?.().catch(() => {})
}

async function start() {
  if (!runner || status.value !== 'ready') return
  result.value = null
  points.value = []
  live.value = null
  status.value = 'running'
  try {
    const res = await runner.run(
      { mode: mode.value, preset: preset.value, resolution: resolution.value, durationS: mode.value === 'stress' ? duration.value : null },
      {
        onLive: (l) => { live.value = l },
        onPoint: (p) => { points.value = [...points.value, p] },
        sensors: () => {
          const g = gpu.value
          return g ? { temp: val(g.temperature_c), clock: val(g.core_clock_mhz), load: val(g.load_percent), power: val(g.power_percent) } : null
        },
      },
    )
    result.value = res
    saveHistory(res)
  } finally {
    if (runner?.deviceLost) status.value = 'lost'
    else {
      status.value = 'ready'
      runner?.startPreview(preset.value)
    }
  }
}

function stop() { runner?.stop() }

// ---------------------------------------------------------------- display helpers

const n0 = (v: number | null | undefined, d = 0) => (typeof v === 'number' ? v.toLocaleString(locale.value, { maximumFractionDigits: d, minimumFractionDigits: d }) : '—')
const clock = (s: number) => `${Math.floor(s / 60)}:${String(Math.floor(s % 60)).padStart(2, '0')}`
const running = computed(() => status.value === 'running')
const adapterName = computed(() => {
  const g = gpu.value
  if (g && val(g.name)) return val(g.name)!
  const a = adapter.value
  return a ? [a.vendor.toUpperCase(), a.architecture, a.description].filter(Boolean).join(' · ') : ''
})

const chartX = computed(() => points.value.map((p) => p.t))
const chartSeries = computed(() => {
  const p = points.value
  const s: ChartSeries[] = [{ key: 'fps', label: t('gt.fps'), color: '#19e6ff', unit: 'FPS', values: p.map((x) => x.fps), min: 0 }]
  if (p.some((x) => typeof x.temp === 'number')) s.push({ key: 'temp', label: t('tst.temp'), color: '#ff2ec4', unit: '°C', values: p.map((x) => x.temp) })
  if (p.some((x) => typeof x.clock === 'number')) s.push({ key: 'clock', label: t('gt.core_clock'), color: '#f6e94a', unit: t('unit.mhz'), values: p.map((x) => x.clock) })
  return s
})

const summary = computed(() => {
  const r = result.value
  if (!r) return null
  return {
    maxTemp: maxOf(r.timeline.map((p) => p.temp)),
    avgClock: avgOf(r.timeline.map((p) => p.clock)),
    maxLoad: maxOf(r.timeline.map((p) => p.load)),
  }
})

// ---------------------------------------------------------------- history (this browser only)

interface HistoryEntry {
  at: string
  mode: GpuMode
  preset: Preset
  w: number
  h: number
  score: number | null
  avgFps: number | null
  low1Fps: number | null
  errors: number
  seconds: number
  gpu: string
}
const HISTORY_KEY = 'dc:gpu-history'
const history = ref<HistoryEntry[]>([])

function loadHistory(): HistoryEntry[] {
  try { return JSON.parse(localStorage.getItem(HISTORY_KEY) ?? '[]') } catch { return [] }
}

function saveHistory(r: GpuResult) {
  if (!r.frames) return
  const e: HistoryEntry = {
    at: r.finishedAt, mode: r.mode, preset: r.preset, w: r.width, h: r.height, score: r.score,
    avgFps: r.avgFps, low1Fps: r.low1Fps, errors: r.errors, seconds: r.seconds, gpu: adapterName.value,
  }
  history.value = [e, ...history.value].slice(0, 12)
  try { localStorage.setItem(HISTORY_KEY, JSON.stringify(history.value)) } catch {}
}

function clearHistory() {
  history.value = []
  try { localStorage.removeItem(HISTORY_KEY) } catch {}
}
</script>

<template>
  <article class="gt">
    <section class="hero">
      <span class="kicker">{{ t('gt.kicker') }}</span>
      <h1>{{ t('gt.h1') }}</h1>
      <p class="dim">{{ t('gt.lead') }}</p>
    </section>

    <section class="card main">
      <div ref="stage" class="stage" :class="{ fs: fullscreen }">
        <canvas ref="canvas" />
        <div v-if="status === 'unsupported'" class="overlay">
          <HwIcon name="alert" :size="22" />
          <strong>{{ t(`gt.unsupported.${unsupported}`) }}</strong>
          <span class="dim">{{ t('gt.unsupported.hint') }}</span>
        </div>
        <div v-else-if="status === 'lost'" class="overlay bad">
          <HwIcon name="alert" :size="22" />
          <strong>{{ t('gt.lost') }}</strong>
          <span class="dim">{{ t('gt.lost_hint') }}</span>
        </div>
        <div v-if="status === 'ready' || status === 'running'" class="hud">
          <div class="tl">
            <template v-if="running && live">
              <span class="big mono">{{ n0(live.fps) }}</span><span class="u">FPS</span>
              <span class="sub mono">{{ n0(live.frameMs, 1) }} {{ t('unit.ms') }} · {{ live.width }}×{{ live.height }}</span>
            </template>
            <span v-else class="tag mono">{{ t('gt.preview') }} · {{ t(`gt.preset.${preset}`) }}</span>
          </div>
          <div v-if="running && live" class="tr mono">
            <span>{{ live.phase === 'warmup' ? t('gt.warmup') : clock(live.elapsed) }}</span>
            <span v-if="live.remaining !== null" class="dim">−{{ clock(live.remaining) }}</span>
          </div>
          <div v-if="gpu" class="bl mono">
            <span v-if="val(gpu.temperature_c) !== null" class="chip hot">{{ n0(val(gpu.temperature_c)) }} °C</span>
            <span v-if="val(gpu.core_clock_mhz) !== null" class="chip">{{ n0(val(gpu.core_clock_mhz)) }} {{ t('unit.mhz') }}</span>
            <span v-if="val(gpu.load_percent) !== null" class="chip">{{ t('tst.load_short') }} {{ n0(val(gpu.load_percent)) }}%</span>
            <span v-if="val(gpu.fan_rpm) !== null" class="chip">{{ n0(val(gpu.fan_rpm)) }} {{ t('tst.rpm') }}</span>
          </div>
          <div v-if="running && live" class="br mono" :class="{ bad: live.errors > 0 }">
            {{ t('gt.checks', { n: live.checks }) }} · {{ t('gt.errors', { n: live.errors }) }}
          </div>
          <button v-if="fullscreen && running" class="btn fsstop" @click="stop">{{ t('tst.stop') }}</button>
        </div>
      </div>

      <div class="controls">
        <SegPick v-model="mode" :options="modeOpts" :label="t('tst.mode')" :disabled="running" />
        <SegPick v-model="preset" :options="presetOpts" :label="t('gt.load')" :disabled="running" />
        <SegPick v-model="resolution" :options="resOpts" :label="t('gt.resolution')" :disabled="running" />
        <SegPick v-if="mode === 'stress'" v-model="duration" :options="durOpts" :label="t('tst.duration')" :disabled="running" />
      </div>
      <div class="actions">
        <button v-if="!running" class="btn primary" :disabled="status !== 'ready'" @click="start">
          <HwIcon name="gpu" :size="16" />{{ mode === 'benchmark' ? t('gt.run_bench', { s: BENCHMARK_SECONDS }) : t('gt.run_stress') }}
        </button>
        <button v-else class="btn danger" @click="stop"><HwIcon name="stop" :size="16" />{{ t('tst.stop') }}</button>
        <button class="btn" :disabled="status === 'unsupported'" @click="toggleFullscreen"><HwIcon name="fullscreen" :size="16" />{{ t('gt.fullscreen') }}</button>
        <span v-if="adapterName" class="adapter mono" :title="t('gt.adapter_hint')">{{ adapterName }}</span>
      </div>
      <p v-if="wrongGpu" class="notice warn"><HwIcon name="alert" :size="16" /><span>{{ t('gt.wrong_gpu', { gpu: wrongGpu }) }}</span></p>
      <p v-if="!agent" class="notice"><HwIcon name="info" :size="16" /><span>{{ t('gt.no_agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
      <p v-else-if="!hasSensors" class="notice"><HwIcon name="info" :size="16" /><span>{{ t('tst.update_agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
      <p v-if="mode === 'stress'" class="muted small">{{ t('gt.stress_note') }}</p>
    </section>

    <section v-if="points.length > 1" class="card">
      <h3>{{ t('tst.timeline') }}</h3>
      <TestChart :x="chartX" :series="chartSeries" :span="mode === 'benchmark' ? BENCHMARK_SECONDS : duration" />
    </section>

    <section v-if="result && summary" class="card result" :class="result.verdict">
      <div class="verdict">
        <HwIcon :name="result.verdict === 'stable' ? 'check' : 'alert'" :size="22" />
        <div>
          <strong>{{ t(`gt.verdict.${result.verdict}`) }}</strong>
          <p class="dim">{{ t(`gt.verdict_text.${result.verdict}`, { drop: n0(result.fpsDrop, 1) }) }}</p>
        </div>
      </div>
      <div class="tiles">
        <div v-if="result.score !== null" class="tile main-tile">
          <div class="tk">{{ t('gt.score') }}</div><div class="tv mono">{{ n0(result.score) }}</div><div class="ts">{{ t('gt.score_hint', { s: BENCHMARK_SECONDS }) }}</div>
        </div>
        <div class="tile"><div class="tk">{{ t('gt.avg_fps') }}</div><div class="tv mono">{{ n0(result.avgFps, 1) }}</div></div>
        <div class="tile"><div class="tk">{{ t('gt.low1') }}</div><div class="tv mono">{{ n0(result.low1Fps, 1) }}</div><div class="ts">{{ t('gt.low1_hint') }}</div></div>
        <div class="tile" :class="{ bad: result.errors > 0 }"><div class="tk">{{ t('gt.errors_title') }}</div><div class="tv mono">{{ result.errors }}</div><div class="ts">{{ t('gt.checks', { n: result.checks }) }}</div></div>
        <div v-if="summary.maxTemp !== null" class="tile"><div class="tk">{{ t('tst.max_temp') }}</div><div class="tv mono">{{ n0(summary.maxTemp) }} °C</div></div>
        <div v-if="summary.avgClock !== null" class="tile"><div class="tk">{{ t('gt.avg_clock') }}</div><div class="tv mono">{{ n0(summary.avgClock) }} {{ t('unit.mhz') }}</div></div>
        <div v-if="result.fpsDrop !== null" class="tile"><div class="tk">{{ t('gt.drop') }}</div><div class="tv mono">{{ n0(result.fpsDrop, 1) }}%</div></div>
      </div>
      <p class="meta muted">
        {{ t(`gt.preset.${result.preset}`) }} · {{ result.width }}×{{ result.height }} · {{ t('gt.strands', { n: result.strands.toLocaleString(locale) }) }} ·
        {{ clock(result.seconds) }} · {{ adapterName }}
        <template v-if="result.interrupted"> · {{ t(`gt.interrupted.${result.interrupted}`) }}</template>
      </p>
    </section>

    <section class="card how">
      <h3>{{ t('gt.how') }}</h3>
      <ul>
        <li v-for="i in 4" :key="i">{{ t(`gt.how${i}`) }}</li>
      </ul>
    </section>

    <section v-if="history.length" class="card">
      <div class="hist-head">
        <h3>{{ t('tst.history') }}</h3>
        <button class="btn small-btn" @click="clearHistory">{{ t('tst.clear') }}</button>
      </div>
      <div class="table-wrap">
        <table class="hist">
          <thead><tr><th>{{ t('tst.when') }}</th><th>{{ t('tst.mode') }}</th><th>{{ t('gt.load') }}</th><th>{{ t('gt.resolution') }}</th><th>{{ t('gt.score') }}</th><th>{{ t('gt.avg_fps') }}</th><th>{{ t('gt.low1') }}</th><th>{{ t('gt.errors_title') }}</th></tr></thead>
          <tbody>
            <tr v-for="h in history" :key="h.at">
              <td>{{ new Date(h.at).toLocaleString(locale, { dateStyle: 'short', timeStyle: 'short' }) }}</td>
              <td>{{ t(`gt.mode.${h.mode}`) }}</td>
              <td>{{ t(`gt.preset.${h.preset}`) }}</td>
              <td class="mono">{{ h.w }}×{{ h.h }}</td>
              <td class="mono">{{ n0(h.score) }}</td>
              <td class="mono">{{ n0(h.avgFps, 1) }}</td>
              <td class="mono">{{ n0(h.low1Fps, 1) }}</td>
              <td class="mono" :class="{ bad: h.errors > 0 }">{{ h.errors }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>
  </article>
</template>

<style scoped>
.gt { display: grid; grid-template-columns: minmax(0, 1fr); gap: 16px; padding: 30px 0 0; }
.hero { display: grid; gap: 8px; }
.hero .dim { max-width: 760px; }
.card { padding: 16px 18px 18px; display: grid; gap: 14px; }

.stage { position: relative; aspect-ratio: 16 / 9; background: #000; box-shadow: inset 0 0 0 1px var(--border); overflow: hidden; }
.stage canvas { position: absolute; inset: 0; width: 100%; height: 100%; display: block; }
.stage.fs { aspect-ratio: auto; width: 100vw; height: 100vh; }
.overlay {
  position: absolute; inset: 0; display: grid; place-content: center; justify-items: center; gap: 8px; padding: 24px; text-align: center;
  background: radial-gradient(circle at 50% 40%, rgba(25, 230, 255, .08), rgba(0, 0, 0, .85)); color: var(--text);
}
.overlay :deep(svg) { color: var(--c-approximate); }
.overlay.bad :deep(svg) { color: var(--danger); }
.hud { position: absolute; inset: 0; pointer-events: none; font-size: 12px; color: var(--text); text-shadow: 0 1px 3px #000; }
.hud > * { position: absolute; }
.tl { left: 14px; top: 10px; display: grid; grid-template-columns: auto auto; align-items: baseline; column-gap: 6px; }
.tl .big { font-size: clamp(28px, 4vw, 46px); font-weight: 700; color: var(--accent); text-shadow: 0 0 14px rgba(25, 230, 255, .6), 0 1px 3px #000; }
.tl .u { font: 700 12px var(--mono); color: var(--text-2); }
.tl .sub { grid-column: 1 / -1; color: var(--text-2); }
.tag { padding: 4px 8px; background: rgba(0, 0, 0, .5); box-shadow: inset 0 0 0 1px var(--border); color: var(--text-2); text-transform: uppercase; letter-spacing: .1em; font-size: 11px; }
.tr { right: 14px; top: 12px; display: grid; justify-items: end; font-size: 15px; }
.bl { left: 14px; bottom: 12px; display: flex; flex-wrap: wrap; gap: 6px; max-width: 70%; }
.chip { padding: 3px 8px; background: rgba(0, 0, 0, .55); box-shadow: inset 0 0 0 1px var(--accent-line); }
.chip.hot { box-shadow: inset 0 0 0 1px var(--magenta-line); color: #ffd1f2; }
.br { right: 14px; bottom: 12px; padding: 3px 8px; background: rgba(0, 0, 0, .55); box-shadow: inset 0 0 0 1px rgba(54, 245, 154, .45); color: var(--c-exact); }
.br.bad { box-shadow: inset 0 0 0 1px var(--danger); color: var(--danger); }
.fsstop { pointer-events: auto; right: 14px; top: 56px; }

.controls { display: flex; flex-wrap: wrap; gap: 14px 22px; }
.actions { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }
.adapter { margin-left: auto; font-size: 12px; color: var(--text-3); }
.btn.danger { background: linear-gradient(180deg, #ff7a93, var(--danger)); color: #1a0006; font-weight: 700; box-shadow: none; }
.small { font-size: 12.5px; }

.result { --bracket: var(--c-exact); }
.result.errors, .result.device_lost { --bracket: var(--danger); }
.result.throttling { --bracket: var(--c-approximate); }
.verdict { display: flex; gap: 12px; align-items: flex-start; }
.verdict strong { font: 700 16px var(--display); text-transform: uppercase; letter-spacing: .06em; }
.verdict :deep(svg) { flex: none; margin-top: 2px; color: var(--c-exact); }
.result.errors .verdict :deep(svg), .result.device_lost .verdict :deep(svg) { color: var(--danger); }
.result.throttling .verdict :deep(svg) { color: var(--c-approximate); }
.tiles { display: grid; grid-template-columns: repeat(auto-fill, minmax(160px, 1fr)); gap: 8px; }
.tile { padding: 10px 12px; background: rgba(8, 12, 20, .6); box-shadow: inset 2px 0 0 var(--accent), inset 0 0 0 1px var(--border); min-width: 0; }
.tile.main-tile { box-shadow: inset 2px 0 0 var(--magenta), inset 0 0 0 1px var(--magenta-line); }
.tile.bad { box-shadow: inset 2px 0 0 var(--danger), inset 0 0 0 1px rgba(255, 77, 109, .5); }
.tk { font: 600 10.5px/1.3 var(--mono); text-transform: uppercase; letter-spacing: .1em; color: var(--text-3); }
.tv { margin-top: 4px; font-size: 22px; color: var(--text); }
.ts { margin-top: 4px; font-size: 11px; color: var(--text-3); }
.meta { margin: 0; font-size: 12px; }

.how ul { margin: 0; padding: 0; list-style: none; display: grid; gap: 8px; color: var(--text-2); font-size: 14px; }
.how li { position: relative; padding-left: 18px; }
.how li::before { content: ''; position: absolute; left: 2px; top: .6em; width: 6px; height: 6px; background: var(--accent); box-shadow: 0 0 6px var(--accent); }

.hist-head { display: flex; justify-content: space-between; align-items: center; gap: 10px; }
.small-btn { padding: 5px 10px; font-size: 11px; }
.table-wrap { overflow-x: auto; }
.hist { width: 100%; border-collapse: collapse; font-size: 12.5px; }
.hist th { text-align: left; font: 600 10.5px var(--mono); text-transform: uppercase; letter-spacing: .1em; color: var(--text-3); padding: 6px 8px; border-bottom: 1px solid var(--border); white-space: nowrap; }
.hist td { padding: 6px 8px; border-bottom: 1px solid rgba(27, 42, 61, .5); color: var(--text-2); white-space: nowrap; }
.bad { color: var(--danger) !important; }

@media (max-width: 640px) {
  .card { padding: 12px; }
  .adapter { margin-left: 0; width: 100%; }
  .bl { max-width: 100%; }
}
</style>
