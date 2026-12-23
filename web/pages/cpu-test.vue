<script setup lang="ts">
import { AgentError, agentCpuTest, agentCpuTestImage, agentEnableCpuSensors, agentSensors, agentStartCpuTest, agentStopCpuTest } from '~/lib/agent'
import { coreMap, cpuVerdict, mergeTimeline, type CpuLoad, type CpuMode, type CpuSample, type CpuTestReport } from '~/lib/cputest'
import { val, type SensorsSnapshot } from '~/lib/sensors'
import type { ChartSeries } from '~/components/TestChart.vue'

const { t, locale } = useI18n()
const { agent } = useScan()
const { show: toast } = useToast()

useSeoMeta({
  title: () => t('seo.cpu.title'),
  description: () => t('seo.cpu.desc'),
  ogTitle: () => `${t('seo.cpu.title')} — Device Check`,
  ogDescription: () => t('seo.cpu.desc'),
})

const supported = computed(() => !!agent.value?.features.includes('cpu_test'))
const mode = ref<CpuMode>('benchmark')
const load = ref<CpuLoad>('render')
const duration = ref<number | null>(600)
const report = ref<CpuTestReport | null>(null)
const timeline = ref<CpuSample[]>([])
const sensors = ref<SensorsSnapshot | null>(null)
const starting = ref(false)
const startError = ref<string | null>(null)
const tempStatus = ref<string | null>(null)
const tempBusy = ref(false)
const picture = ref<HTMLCanvasElement | null>(null)

const running = computed(() => report.value?.state === 'running')
const modeOpts = computed(() => [
  { value: 'benchmark' as CpuMode, label: t('cpu.mode.benchmark') },
  { value: 'stress' as CpuMode, label: t('cpu.mode.stress') },
])
const loadOpts = computed(() => (['render', 'heat', 'cycle'] as CpuLoad[]).map((l) => ({ value: l, label: t(`cpu.load.${l}`), hint: t(`cpu.load_hint.${l}`) })))
const durOpts = computed(() => [300, 900, 1800, null].map((s) => ({ value: s, label: s ? t('tst.minutes', { n: s / 60 }) : t('tst.until_stop') })))

// ---------------------------------------------------------------- polling

let timer: ReturnType<typeof setInterval> | undefined
let imageVersion = -1
let imageAt = 0

async function poll() {
  const a = agent.value
  if (!a || !supported.value) return
  try {
    const r = await agentCpuTest(a.link, report.value && report.value.id === lastId ? timeline.value.length : 0)
    if (r.id !== lastId) timeline.value = []
    lastId = r.id
    timeline.value = mergeTimeline(timeline.value, r)
    report.value = r
    void refreshImage(r)
  } catch (e) {
    if (!(e instanceof AgentError && e.code === 'no_test')) console.warn('[device-check] cpu test', e)
  }
  if (a.features.includes('sensors')) {
    try { sensors.value = await agentSensors(a.link) } catch {}
  }
}
let lastId = ''

/** The picture changes while the first (reference) frame renders: reload it then, at most twice a second. */
async function refreshImage(r: CpuTestReport) {
  const a = agent.value
  if (!a || r.load === 'heat' || r.image.version === imageVersion || Date.now() - imageAt < 450) return
  imageAt = Date.now()
  const version = r.image.version
  try {
    const bmp = await createImageBitmap(await agentCpuTestImage(a.link))
    const c = picture.value
    if (!c) return
    c.width = bmp.width
    c.height = bmp.height
    c.getContext('2d')?.drawImage(bmp, 0, 0)
    bmp.close()
    imageVersion = version
  } catch {}
}

onMounted(() => {
  void poll()
  timer = setInterval(poll, 1000)
})
onBeforeUnmount(() => clearInterval(timer))
watch(supported, (s) => { if (s) void poll() })

async function start() {
  const a = agent.value
  if (!a || running.value) return
  starting.value = true
  startError.value = null
  try {
    const r = await agentStartCpuTest(a.link, mode.value, load.value, mode.value === 'stress' ? duration.value : null)
    lastId = r.id
    timeline.value = []
    imageVersion = -1
    report.value = r
  } catch (e) {
    startError.value = e instanceof AgentError ? e.code : 'unknown'
  } finally {
    starting.value = false
  }
}

async function stop() {
  const a = agent.value
  if (!a) return
  try { report.value = await agentStopCpuTest(a.link) } catch {}
}

async function enableTemperature() {
  const a = agent.value
  if (!a || tempBusy.value) return
  tempBusy.value = true
  try {
    tempStatus.value = (await agentEnableCpuSensors(a.link)).status
    if (tempStatus.value === 'ok') toast(t('cpu.sensor.ok'))
  } catch {
    tempStatus.value = 'failed'
  } finally {
    tempBusy.value = false
  }
}

// ---------------------------------------------------------------- display

const n0 = (v: number | null | undefined, d = 0) => (typeof v === 'number' ? v.toLocaleString(locale.value, { maximumFractionDigits: d, minimumFractionDigits: d }) : '—')
const clock = (ms: number) => { const s = Math.floor(ms / 1000); return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}` }
const tempField = computed(() => sensors.value?.cpu.temperature_c ?? null)
const tempReason = computed(() => (tempField.value && val(tempField.value) === null ? tempField.value.reason ?? null : null))
const cores = computed(() => (report.value ? coreMap(report.value.workers) : []))
const threadClock = computed(() => new Map((sensors.value?.cpu.threads ?? []).map((x) => [x.index, x])))
const maxThreadClock = computed(() => Math.max(1, ...(sensors.value?.cpu.threads ?? []).map((x) => x.clock_mhz)))
const verdict = computed(() => (report.value && report.value.state !== 'running' ? cpuVerdict(report.value) : null))
const showPicture = computed(() => !!report.value && report.value.load !== 'heat')

function tileStyle(tile: number) {
  const im = report.value!.image
  const x = (tile % im.tiles_x) * im.tile, y = Math.floor(tile / im.tiles_x) * im.tile
  return {
    left: `${(x / im.width) * 100}%`, top: `${(y / im.height) * 100}%`,
    width: `${(Math.min(im.tile, im.width - x) / im.width) * 100}%`, height: `${(Math.min(im.tile, im.height - y) / im.height) * 100}%`,
  }
}

const chartX = computed(() => timeline.value.map((p) => p.t_ms / 1000))
const chartSeries = computed(() => {
  const tl = timeline.value
  const cycle = report.value?.load === 'cycle'
  const s: ChartSeries[] = [
    { key: 'clock', label: cycle ? t('cpu.max_clock') : t('cpu.avg_clock'), color: '#19e6ff', unit: t('unit.mhz'), values: tl.map((p) => (cycle ? p.max_clock_mhz : p.clock_mhz)), min: 0 },
    { key: 'load', label: t('tst.load'), color: '#36f59a', unit: '%', values: tl.map((p) => p.load_percent), min: 0, max: 100 },
  ]
  if (tl.some((p) => p.temperature_c !== null)) s.push({ key: 'temp', label: t('tst.temp'), color: '#ff2ec4', unit: '°C', values: tl.map((p) => p.temperature_c), digits: 1 })
  if (tl.some((p) => p.power_w !== null)) s.push({ key: 'power', label: t('cpu.power'), color: '#f6e94a', unit: t('unit.w'), values: tl.map((p) => p.power_w), digits: 1 })
  return s
})

const live = computed(() => {
  const c = sensors.value?.cpu
  return {
    clock: val(c?.clock_mhz), max: val(c?.max_clock_mhz), base: val(c?.base_clock_mhz), load: val(c?.load_percent),
    temp: val(c?.temperature_c), power: val(c?.package_power_w),
  }
})
</script>

<template>
  <article class="ct">
    <section class="hero">
      <span class="kicker">{{ t('ct.kicker') }}</span>
      <h1>{{ t('ct.h1') }}</h1>
      <p class="dim">{{ t('ct.lead') }}</p>
    </section>

    <section v-if="!agent" class="card need">
      <p class="notice"><HwIcon name="info" :size="16" /><span>{{ t('ct.need_agent') }}</span></p>
      <NuxtLink to="/agent" class="btn primary"><HwIcon name="download" :size="16" />{{ t('cta.go') }}</NuxtLink>
      <ul class="what"><li v-for="i in 3" :key="i">{{ t(`ct.what${i}`) }}</li></ul>
    </section>
    <section v-else-if="!supported" class="card need">
      <p class="notice"><HwIcon name="info" :size="16" /><span>{{ t('tst.update_agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
    </section>

    <template v-else>
      <section class="card main">
        <div class="controls">
          <SegPick v-model="mode" :options="modeOpts" :label="t('tst.mode')" :disabled="running" />
          <SegPick v-if="mode === 'stress'" v-model="load" :options="loadOpts" :label="t('ct.load')" :disabled="running" />
          <SegPick v-if="mode === 'stress'" v-model="duration" :options="durOpts" :label="t('tst.duration')" :disabled="running" />
        </div>
        <p class="muted small">{{ mode === 'benchmark' ? t('ct.bench_note') : t(`cpu.load_hint.${load}`) }}</p>
        <div class="actions">
          <button v-if="!running" class="btn primary" :disabled="starting" @click="start">
            <HwIcon name="cpu" :size="16" />{{ mode === 'benchmark' ? t('ct.run_bench') : t('ct.run_stress') }}
          </button>
          <button v-else class="btn danger" @click="stop"><HwIcon name="stop" :size="16" />{{ t('tst.stop') }}</button>
          <template v-if="tempReason === 'requires_admin' || tempReason === 'sensor_stopped'">
            <button class="btn" :disabled="tempBusy" @click="enableTemperature"><HwIcon name="heart" :size="16" />{{ tempBusy ? t('cpu.sensor.waiting') : t('cpu.sensor.enable') }}</button>
          </template>
          <span v-else-if="tempReason" class="muted small">{{ t('ct.temp_unavailable') }}: {{ t(`reason.${tempReason}`) }}</span>
        </div>
        <p v-if="tempStatus && tempStatus !== 'ok'" class="notice warn"><HwIcon name="alert" :size="16" />{{ t(`cpu.sensor.${tempStatus}`) }}</p>
        <p v-if="startError" class="notice warn"><HwIcon name="alert" :size="16" />{{ t(`cpu.err.${startError}`) }}</p>
        <p v-if="tempReason === 'requires_admin'" class="muted small">{{ t('ct.temp_hint') }}</p>

        <div v-if="report" class="live">
          <div class="progress" :class="{ indeterminate: running && report.progress === null }">
            <i :style="{ width: `${Math.round((report.progress ?? (running ? 1 : 0)) * 100)}%` }" />
          </div>
          <div class="state mono">
            <span>{{ t(`cpu.phase.${report.phase}`) }}</span>
            <span>{{ clock(report.elapsed_ms) }}<template v-if="report.duration_s"> / {{ clock(report.duration_s * 1000) }}</template></span>
            <span v-if="report.stress?.active_core !== null && report.stress?.active_core !== undefined">{{ t('ct.core_n', { n: report.stress.active_core + 1, total: report.stress.cores ?? '?' }) }}</span>
            <span :class="{ bad: report.errors > 0 }">{{ t('gt.errors', { n: report.errors }) }}</span>
          </div>
          <div class="tiles">
            <div class="tile"><div class="tk">{{ t('cpu.avg_clock') }}</div><div class="tv mono">{{ n0(live.clock) }} <small>{{ t('unit.mhz') }}</small></div><div class="ts">{{ t('ct.max_base', { max: n0(live.max), base: n0(live.base) }) }}</div></div>
            <div class="tile"><div class="tk">{{ t('tst.load') }}</div><div class="tv mono">{{ n0(live.load) }}%</div></div>
            <div class="tile"><div class="tk">{{ t('tst.temp') }}</div><div class="tv mono">{{ live.temp !== null ? `${n0(live.temp, 1)} °C` : '—' }}</div></div>
            <div class="tile"><div class="tk">{{ t('cpu.power') }}</div><div class="tv mono">{{ live.power !== null ? `${n0(live.power, 1)} ${t('unit.w')}` : '—' }}</div></div>
          </div>
        </div>

        <div v-if="report" class="view" :class="{ heat: !showPicture }">
          <div v-show="showPicture" class="picture">
            <canvas ref="picture" />
            <span v-for="tile in report.image.active" :key="`a${tile}`" class="bracket" :style="tileStyle(tile)" />
            <span v-for="tile in report.image.error_tiles" :key="`e${tile}`" class="bracket err" :style="tileStyle(tile)" />
            <span v-if="report.phase === 'reference'" class="pic-tag mono">{{ t('ct.reference', { done: report.image.tiles_done, total: report.image.tiles_x * report.image.tiles_y }) }}</span>
          </div>
          <div class="cores">
            <h3>{{ t('ct.cores') }}</h3>
            <div class="core-grid">
              <div v-for="c in cores" :key="c.core" class="core" :class="{ active: c.active, bad: c.errors > 0, focus: report.stress?.active_core === c.core }">
                <div class="ch mono">{{ t('ct.core', { n: c.core + 1 }) }}<span v-if="c.errors" class="err-n">✕{{ c.errors }}</span></div>
                <div v-for="cpu in c.cpus" :key="cpu" class="thr">
                  <span class="bar"><i :style="{ width: `${Math.round(((threadClock.get(cpu)?.clock_mhz ?? 0) / maxThreadClock) * 100)}%` }" /></span>
                  <span class="mono">{{ n0(threadClock.get(cpu)?.clock_mhz) }}</span>
                </div>
              </div>
            </div>
          </div>
        </div>
      </section>

      <section v-if="timeline.length > 1" class="card">
        <h3>{{ t('tst.timeline') }}</h3>
        <TestChart :x="chartX" :series="chartSeries" :span="report?.duration_s ?? null" />
      </section>

      <section v-if="report && verdict" class="card result" :class="verdict">
        <div class="verdict">
          <HwIcon :name="verdict === 'stable' ? 'check' : 'alert'" :size="22" />
          <div>
            <strong>{{ t(`cpu.verdict.${verdict}`) }}</strong>
            <p class="dim">{{ t(`cpu.verdict_text.${verdict}`, { n: report.errors, drop: n0(report.summary.clock_drop_percent, 1) }) }}</p>
            <p v-if="report.stop_reason && report.stop_reason !== 'user'" class="muted small">{{ t(`cpu.stop.${report.stop_reason}`) }}</p>
          </div>
        </div>
        <div class="tiles">
          <template v-if="report.benchmark">
            <div class="tile main-tile"><div class="tk">{{ t('ct.mt') }}</div><div class="tv mono">{{ n0(report.benchmark.multi_thread_score) }}</div><div class="ts">{{ t('ct.threads', { n: report.threads }) }}</div></div>
            <div class="tile main-tile"><div class="tk">{{ t('ct.st') }}</div><div class="tv mono">{{ n0(report.benchmark.single_thread_score) }}</div></div>
            <div class="tile"><div class="tk">{{ t('ct.scaling') }}</div><div class="tv mono">×{{ n0(report.benchmark.scaling, 1) }}</div></div>
          </template>
          <div v-else class="tile"><div class="tk">{{ t('ct.units') }}</div><div class="tv mono">{{ n0(report.stress?.units) }}</div><div class="ts">{{ t(`cpu.load.${report.load}`) }}</div></div>
          <div class="tile" :class="{ bad: report.errors > 0 }"><div class="tk">{{ t('gt.errors_title') }}</div><div class="tv mono">{{ report.errors }}</div></div>
          <div v-if="report.summary.avg_clock_mhz" class="tile"><div class="tk">{{ t('cpu.avg_clock') }}</div><div class="tv mono">{{ n0(report.summary.avg_clock_mhz) }}</div><div class="ts">{{ t('ct.min_max', { min: n0(report.summary.min_clock_mhz), max: n0(report.summary.max_clock_mhz) }) }}</div></div>
          <div v-if="report.summary.max_temperature_c !== null" class="tile"><div class="tk">{{ t('tst.max_temp') }}</div><div class="tv mono">{{ n0(report.summary.max_temperature_c, 1) }} °C</div></div>
          <div v-if="report.summary.avg_power_w !== null" class="tile"><div class="tk">{{ t('cpu.power') }}</div><div class="tv mono">{{ n0(report.summary.avg_power_w, 1) }} {{ t('unit.w') }}</div><div class="ts">{{ t('ct.peak', { v: n0(report.summary.max_power_w, 1) }) }}</div></div>
          <div v-if="report.summary.clock_drop_percent !== null" class="tile"><div class="tk">{{ t('ct.drop') }}</div><div class="tv mono">{{ n0(report.summary.clock_drop_percent, 1) }}%</div></div>
        </div>
        <p class="meta muted">{{ report.cpu_model }} · {{ t('ct.threads', { n: report.threads }) }} · {{ report.instruction_set }} · {{ clock(report.elapsed_ms) }}</p>
        <ul v-if="report.limitations.length" class="lims">
          <li v-for="l in report.limitations" :key="l.code"><HwIcon name="info" :size="14" /><span>{{ t(`lim.${l.code}`) }}</span></li>
        </ul>
      </section>

      <section class="card how">
        <h3>{{ t('gt.how') }}</h3>
        <ul><li v-for="i in 4" :key="i">{{ t(`ct.how${i}`) }}</li></ul>
      </section>
    </template>
  </article>
</template>

<style scoped>
.ct { display: grid; grid-template-columns: minmax(0, 1fr); gap: 16px; padding: 30px 0 0; }
.hero { display: grid; gap: 8px; }
.hero .dim { max-width: 760px; }
.card { padding: 16px 18px 18px; display: grid; gap: 14px; }
.need { justify-items: start; }
.what { margin: 0; padding-left: 18px; color: var(--text-2); display: grid; gap: 6px; font-size: 14px; }
.controls { display: flex; flex-wrap: wrap; gap: 14px 22px; }
.actions { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }
.btn.danger { background: linear-gradient(180deg, #ff7a93, var(--danger)); color: #1a0006; font-weight: 700; box-shadow: none; }
.small { font-size: 12.5px; margin: 0; }

.live { display: grid; gap: 10px; }
.progress { height: 4px; background: var(--border); overflow: hidden; }
.progress i { display: block; height: 100%; background: linear-gradient(90deg, var(--accent), var(--magenta)); box-shadow: 0 0 8px var(--accent); transition: width .6s linear; }
.progress.indeterminate i { width: 30% !important; animation: slide 1.6s ease-in-out infinite; }
@keyframes slide { 0% { transform: translateX(-100%); } 100% { transform: translateX(340%); } }
.state { display: flex; flex-wrap: wrap; gap: 6px 18px; font-size: 12.5px; color: var(--text-2); text-transform: uppercase; letter-spacing: .06em; }
.tiles { display: grid; grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 8px; }
.tile { padding: 10px 12px; background: rgba(8, 12, 20, .6); box-shadow: inset 2px 0 0 var(--accent), inset 0 0 0 1px var(--border); min-width: 0; }
.tile.main-tile { box-shadow: inset 2px 0 0 var(--magenta), inset 0 0 0 1px var(--magenta-line); }
.tile.bad { box-shadow: inset 2px 0 0 var(--danger), inset 0 0 0 1px rgba(255, 77, 109, .5); }
.tk { font: 600 10.5px/1.3 var(--mono); text-transform: uppercase; letter-spacing: .1em; color: var(--text-3); }
.tv { margin-top: 4px; font-size: 21px; color: var(--text); }
.tv small { font-size: 12px; color: var(--text-3); }
.ts { margin-top: 4px; font-size: 11px; color: var(--text-3); }

.view { display: grid; grid-template-columns: minmax(0, 3fr) minmax(220px, 1fr); gap: 14px; align-items: start; }
.view.heat { grid-template-columns: minmax(0, 1fr); }
.picture { position: relative; aspect-ratio: 16 / 9; background: #070b12; box-shadow: inset 0 0 0 1px var(--border); }
.picture canvas { width: 100%; height: 100%; display: block; }
.bracket { position: absolute; pointer-events: none; box-sizing: border-box;
  background:
    linear-gradient(var(--accent), var(--accent)) left top / 6px 2px no-repeat, linear-gradient(var(--accent), var(--accent)) left top / 2px 6px no-repeat,
    linear-gradient(var(--accent), var(--accent)) right top / 6px 2px no-repeat, linear-gradient(var(--accent), var(--accent)) right top / 2px 6px no-repeat,
    linear-gradient(var(--accent), var(--accent)) left bottom / 6px 2px no-repeat, linear-gradient(var(--accent), var(--accent)) left bottom / 2px 6px no-repeat,
    linear-gradient(var(--accent), var(--accent)) right bottom / 6px 2px no-repeat, linear-gradient(var(--accent), var(--accent)) right bottom / 2px 6px no-repeat;
  filter: drop-shadow(0 0 3px var(--accent)); }
.bracket.err { background: rgba(255, 77, 109, .25); box-shadow: inset 0 0 0 2px var(--danger); filter: none; }
.pic-tag { position: absolute; left: 10px; bottom: 8px; font-size: 11px; padding: 3px 8px; background: rgba(0, 0, 0, .6); color: var(--text-2); }
.cores h3 { margin-bottom: 8px; }
.core-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(104px, 1fr)); gap: 6px; }
.view.heat .core-grid { grid-template-columns: repeat(auto-fill, minmax(140px, 1fr)); }
.core { padding: 7px 8px; background: rgba(8, 12, 20, .6); box-shadow: inset 0 0 0 1px var(--border); display: grid; gap: 4px; }
.core.active { box-shadow: inset 0 0 0 1px var(--accent-line); }
.core.focus { box-shadow: inset 0 0 0 2px var(--yellow); }
.core.bad { box-shadow: inset 0 0 0 2px var(--danger); }
.ch { font-size: 10.5px; color: var(--text-3); text-transform: uppercase; letter-spacing: .1em; display: flex; justify-content: space-between; }
.err-n { color: var(--danger); }
.thr { display: grid; grid-template-columns: 1fr auto; gap: 6px; align-items: center; font-size: 11px; color: var(--text-2); }
.bar { height: 4px; background: var(--border); }
.bar i { display: block; height: 100%; background: var(--accent); box-shadow: 0 0 5px var(--accent); transition: width .8s; }

.result { --bracket: var(--c-exact); }
.result.errors, .result.failed { --bracket: var(--danger); }
.result.throttling, .result.stopped { --bracket: var(--c-approximate); }
.verdict { display: flex; gap: 12px; align-items: flex-start; }
.verdict strong { font: 700 16px var(--display); text-transform: uppercase; letter-spacing: .06em; }
.verdict :deep(svg) { flex: none; margin-top: 2px; color: var(--c-exact); }
.result.errors .verdict :deep(svg), .result.failed .verdict :deep(svg) { color: var(--danger); }
.result.throttling .verdict :deep(svg), .result.stopped .verdict :deep(svg) { color: var(--c-approximate); }
.meta { margin: 0; font-size: 12px; }
.lims { margin: 0; padding: 0; list-style: none; display: grid; gap: 6px; font-size: 12.5px; color: var(--text-2); }
.lims li { display: flex; gap: 8px; align-items: flex-start; }
.how ul { margin: 0; padding: 0; list-style: none; display: grid; gap: 8px; color: var(--text-2); font-size: 14px; }
.how li { position: relative; padding-left: 18px; }
.how li::before { content: ''; position: absolute; left: 2px; top: .6em; width: 6px; height: 6px; background: var(--accent); box-shadow: 0 0 6px var(--accent); }
.bad { color: var(--danger) !important; }

@media (max-width: 860px) {
  .view { grid-template-columns: minmax(0, 1fr); }
}
@media (max-width: 640px) {
  .card { padding: 12px; }
}
</style>
