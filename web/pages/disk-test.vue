<script setup lang="ts">
import type { ChartSeries } from '~/components/TestChart.vue'
import { AgentError, agentDiskTest, agentStartDiskTest, agentStopDiskTest, agentStorage } from '~/lib/agent'
import { DISK_OPS, DISK_TESTS, diskResult, diskVerdict, mergeSamples, pcieLabel, testVolumes, type DiskMode, type DiskSample, type DiskTestReport } from '~/lib/disktest'
import { formatBytes } from '~/lib/format'
import type { StorageHealthReport } from '~/lib/storage'

const { t, locale } = useI18n()
const { agent } = useScan()

useSeoMeta({
  title: () => t('seo.disk.title'),
  description: () => t('seo.disk.desc'),
  ogTitle: () => `${t('seo.disk.title')} — Device Check`,
  ogDescription: () => t('seo.disk.desc'),
})

const supported = computed(() => !!agent.value?.features.includes('disk_test'))
const storage = ref<StorageHealthReport | null>(null)
const volumes = computed(() => testVolumes(storage.value))
const volume = ref<string>('')
const mode = ref<DiskMode>('speed')
const sizeMb = ref<number>(1024)
const totalGb = ref<number>(10)
const report = ref<DiskTestReport | null>(null)
const samples = ref<DiskSample[]>([])
const starting = ref(false)
const startError = ref<string | null>(null)

const running = computed(() => report.value?.state === 'running')
const selected = computed(() => volumes.value.find((v) => v.letter === volume.value) ?? null)
const volOpts = computed(() => volumes.value.map((v) => ({
  value: v.letter,
  label: `${v.letter} ${v.total ? formatBytes(v.total, t) : ''}`.trim(),
  hint: [v.label, v.filesystem, v.model].filter(Boolean).join(' · '),
})))
const modeOpts = computed(() => [
  { value: 'speed' as DiskMode, label: t('disk.mode.speed') },
  { value: 'sustained' as DiskMode, label: t('disk.mode.sustained') },
])
const sizeOpts = computed(() => [256, 1024, 4096].map((mb) => ({ value: mb, label: formatBytes(mb * 2 ** 20, t) })))
/** Sustained sizes that fit in half the free space (the agent refuses more). */
const totalOpts = computed(() => {
  const free = selected.value?.free ?? Infinity
  return [10, 50, 100].filter((gb) => gb * 1e9 <= free / 2).map((gb) => ({ value: gb, label: t('dt.gb', { n: gb }) }))
})
watch(totalOpts, (o) => { if (o.length && !o.some((x) => x.value === totalGb.value)) totalGb.value = o[o.length - 1]!.value })
watch(volumes, (v) => {
  if (!volume.value && v.length) volume.value = v.find((x) => x.letter === 'C:')?.letter ?? v[0]!.letter
})

// ---------------------------------------------------------------- polling (it also tells the agent the page is open)

let timer: ReturnType<typeof setInterval> | undefined
let lastId = ''

async function poll() {
  const a = agent.value
  if (!a || !supported.value) return
  try {
    const r = await agentDiskTest(a.link, report.value?.id === lastId ? samples.value.length : 0)
    if (r.id !== lastId) samples.value = []
    lastId = r.id
    samples.value = mergeSamples(samples.value, r)
    report.value = r
  } catch (e) {
    if (!(e instanceof AgentError && e.code === 'no_test')) console.warn('[device-check] disk test', e)
  }
}

async function loadVolumes() {
  const a = agent.value
  if (!a || storage.value) return
  try { storage.value = await agentStorage(a.link) } catch {}
}

onMounted(() => {
  void loadVolumes()
  void poll()
  timer = setInterval(poll, 1000)
})
onBeforeUnmount(() => clearInterval(timer))
watch(supported, (s) => { if (s) { void loadVolumes(); void poll() } })

async function start() {
  const a = agent.value
  if (!a || running.value || !volume.value) return
  starting.value = true
  startError.value = null
  try {
    const r = await agentStartDiskTest(a.link, volume.value.replace(':', ''), mode.value, sizeMb.value, totalGb.value)
    lastId = r.id
    samples.value = []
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
  try { report.value = await agentStopDiskTest(a.link) } catch {}
}

// ---------------------------------------------------------------- display

const n0 = (v: number | null | undefined, d = 0) => (typeof v === 'number' ? v.toLocaleString(locale.value, { maximumFractionDigits: d, minimumFractionDigits: d }) : '—')
const mbps = (v: number) => n0(v, v >= 100 ? 0 : 1)
const clock = (ms: number) => { const s = Math.floor(ms / 1000); return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}` }
const temp = computed(() => [...samples.value].reverse().find((s) => s.temperature_c !== null)?.temperature_c ?? null)
const verdict = computed(() => (report.value && report.value.state !== 'running' ? diskVerdict(report.value) : null))
const link = computed(() => report.value?.link ?? null)
const isCurrent = (test: string, op: string) => report.value?.current === `${test}:${op}`

const writeSamples = computed(() => samples.value.filter((s) => s.phase === 'write'))
const chartX = computed(() => writeSamples.value.map((s) => s.bytes / 1e9))
const chartSeries = computed(() => {
  const s: ChartSeries[] = [{ key: 'w', label: t('dt.write_speed'), color: '#19e6ff', unit: t('dt.mbps'), values: writeSamples.value.map((x) => x.mbps), min: 0 }]
  if (writeSamples.value.some((x) => x.temperature_c !== null)) s.push({ key: 't', label: t('tst.temp'), color: '#ff2ec4', unit: '°C', values: writeSamples.value.map((x) => x.temperature_c) })
  return s
})
const gbLabel = (v: number) => `${n0(v, v < 10 ? 1 : 0)} ${t('unit.gb')}`
const gbStep = computed(() => { const max = (report.value?.file_bytes ?? 0) / 1e9; return max > 60 ? 20 : max > 20 ? 10 : max > 5 ? 2 : 0.5 })
</script>

<template>
  <article class="dt">
    <section class="hero">
      <span class="kicker">{{ t('dt.kicker') }}</span>
      <h1>{{ t('dt.h1') }}</h1>
      <p class="dim">{{ t('dt.lead') }}</p>
    </section>

    <section v-if="!agent" class="card need">
      <p class="notice"><HwIcon name="info" :size="16" /><span>{{ t('dt.need_agent') }}</span></p>
      <NuxtLink to="/agent" class="btn primary"><HwIcon name="download" :size="16" />{{ t('cta.go') }}</NuxtLink>
      <ul class="what"><li v-for="i in 3" :key="i">{{ t(`dt.what${i}`) }}</li></ul>
    </section>
    <section v-else-if="!supported" class="card need">
      <p class="notice"><HwIcon name="info" :size="16" /><span>{{ t('dt.update_agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
    </section>

    <template v-else>
      <section class="card main">
        <div class="controls">
          <SegPick v-if="volOpts.length" v-model="volume" :options="volOpts" :label="t('dt.volume')" :disabled="running" />
          <span v-else class="muted small">{{ t('dt.loading_volumes') }}</span>
          <SegPick v-model="mode" :options="modeOpts" :label="t('tst.mode')" :disabled="running" />
          <SegPick v-if="mode === 'speed'" v-model="sizeMb" :options="sizeOpts" :label="t('dt.file')" :disabled="running" />
          <SegPick v-else-if="totalOpts.length" v-model="totalGb" :options="totalOpts" :label="t('dt.amount')" :disabled="running" />
        </div>
        <p class="muted small">{{ mode === 'speed' ? t('dt.speed_note') : t('dt.sustained_note', { gb: totalGb }) }}</p>
        <p v-if="selected" class="vol muted small mono">
          {{ selected.letter }} {{ selected.label ?? '' }} · {{ selected.filesystem ?? '?' }} · {{ selected.model ?? '' }}
          · {{ t('dt.free', { v: selected.free !== null ? formatBytes(selected.free, t) : '?' }) }}
        </p>
        <div class="actions">
          <button v-if="!running" class="btn primary" :disabled="starting || !volume || (mode === 'sustained' && !totalOpts.length)" @click="start">
            <HwIcon name="storage" :size="16" />{{ mode === 'speed' ? t('dt.run_speed') : t('dt.run_sustained') }}
          </button>
          <button v-else class="btn danger" @click="stop"><HwIcon name="stop" :size="16" />{{ t('tst.stop') }}</button>
        </div>
        <p v-if="startError" class="notice warn"><HwIcon name="alert" :size="16" />{{ t(`disk.err.${startError}`) }}</p>
        <p v-if="mode === 'sustained' && !totalOpts.length && selected" class="notice warn"><HwIcon name="alert" :size="16" />{{ t('disk.err.not_enough_space') }}</p>

        <div v-if="report" class="live">
          <div class="progress"><i :style="{ width: `${Math.round((report.progress ?? 0) * 100)}%` }" /></div>
          <div class="state mono">
            <span>{{ t(`disk.phase.${report.phase}`) }}</span>
            <span>{{ clock(report.elapsed_ms) }}</span>
            <span>{{ report.target.volume }} {{ report.target.model ?? '' }}</span>
            <span v-if="pcieLabel(link?.current_gen ?? null, link?.current_width ?? null)" :class="{ warn: link?.downgraded }">
              {{ pcieLabel(link!.current_gen, link!.current_width) }}<template v-if="link?.downgraded"> ({{ t('dt.max', { v: pcieLabel(link.max_gen, link.max_width) ?? '?' }) }})</template>
            </span>
            <span v-if="temp !== null">{{ n0(temp) }} °C</span>
            <span v-if="report.mode === 'sustained'">{{ t('dt.written', { v: formatBytes(report.written_bytes, t) }) }}<template v-if="report.verified_bytes"> · {{ t('dt.verified', { v: formatBytes(report.verified_bytes, t) }) }}</template></span>
            <span v-if="report.verify_errors" class="bad">{{ t('dt.errors', { n: report.verify_errors }) }}</span>
          </div>

          <table v-if="report.mode === 'speed'" class="grid">
            <thead><tr><th /><th v-for="op in DISK_OPS" :key="op">{{ t(`disk.op.${op}`) }}<small>{{ t('dt.mbps') }}</small></th></tr></thead>
            <tbody>
              <tr v-for="test in DISK_TESTS" :key="test">
                <th scope="row" class="mono">{{ t(`disk.test.${test}`) }}</th>
                <td v-for="op in DISK_OPS" :key="op" :class="{ now: isCurrent(test, op), done: !!diskResult(report, test, op) }">
                  <template v-if="diskResult(report, test, op)">
                    <b class="mono">{{ mbps(diskResult(report, test, op)!.mbps) }}</b>
                    <small class="mono">{{ test.includes('q1t1') ? `${n0(diskResult(report, test, op)!.latency_us)} µs` : `${n0(diskResult(report, test, op)!.iops)} IOPS` }}</small>
                  </template>
                  <span v-else-if="isCurrent(test, op)" class="mono pulse">…</span>
                  <span v-else class="muted">—</span>
                </td>
              </tr>
            </tbody>
          </table>

          <TestChart v-else-if="writeSamples.length > 1" :x="chartX" :series="chartSeries" :span="report.file_bytes / 1e9" :x-label="gbLabel" :x-step="gbStep" />
        </div>
      </section>

      <section v-if="report && verdict" class="card result" :class="verdict">
        <div class="verdict">
          <HwIcon :name="verdict === 'good' ? 'check' : 'alert'" :size="22" />
          <div>
            <strong>{{ t(`dt.verdict.${verdict}`) }}</strong>
            <p class="dim">{{ t(`dt.verdict_text.${verdict}`, {
              n: report.verify_errors, link: pcieLabel(link?.current_gen ?? null, link?.current_width ?? null) ?? '', max: pcieLabel(link?.max_gen ?? null, link?.max_width ?? null) ?? '',
              error: report.error ? (report.error === 'disk_full' ? t('disk.err.disk_full') : report.error) : '' }) }}</p>
            <p v-if="report.stop_reason && report.stop_reason !== 'user'" class="muted small">{{ t(`disk.stop.${report.stop_reason}`) }}</p>
          </div>
        </div>
        <div v-if="report.mode === 'sustained'" class="tiles">
          <div class="tile main-tile">
            <div class="tk">{{ t('dt.cache') }}</div>
            <div class="tv mono">{{ report.cache?.exhausted && report.cache.cache_bytes !== null ? formatBytes(report.cache.cache_bytes, t) : `> ${formatBytes(report.written_bytes, t)}` }}</div>
            <div class="ts">{{ report.cache?.exhausted ? t('dt.cache_hint', { before: n0(report.cache.before_mbps), after: n0(report.cache.after_mbps) }) : t('dt.cache_none', { v: n0(report.cache?.before_mbps) }) }}</div>
          </div>
          <div class="tile"><div class="tk">{{ t('dt.avg_write') }}</div><div class="tv mono">{{ n0(report.summary.avg_write_mbps) }}</div><div class="ts">{{ t('dt.mbps') }}</div></div>
          <div class="tile"><div class="tk">{{ t('dt.avg_read') }}</div><div class="tv mono">{{ n0(report.summary.avg_read_mbps) }}</div><div class="ts">{{ t('dt.mbps') }}</div></div>
          <div class="tile" :class="{ bad: report.verify_errors > 0 }"><div class="tk">{{ t('dt.verify_errors') }}</div><div class="tv mono">{{ report.verify_errors }}</div><div class="ts">{{ t('dt.verified', { v: formatBytes(report.verified_bytes, t) }) }}</div></div>
          <div v-if="report.summary.max_temperature_c !== null" class="tile"><div class="tk">{{ t('tst.max_temp') }}</div><div class="tv mono">{{ n0(report.summary.max_temperature_c) }} °C</div></div>
        </div>
        <div v-else class="tiles">
          <div v-if="report.summary.seq_read_percent_of_link !== null" class="tile"><div class="tk">{{ t('dt.of_link') }}</div><div class="tv mono">{{ n0(report.summary.seq_read_percent_of_link) }}%</div><div class="ts">{{ t('dt.of_link_hint', { v: n0(link?.current_mbps) }) }}</div></div>
          <div v-if="report.summary.max_temperature_c !== null" class="tile"><div class="tk">{{ t('tst.max_temp') }}</div><div class="tv mono">{{ n0(report.summary.max_temperature_c) }} °C</div></div>
        </div>
        <ul v-if="report.limitations.length" class="lims">
          <li v-for="l in report.limitations" :key="l.code"><HwIcon name="info" :size="14" /><span>{{ t(`lim.${l.code}`) }}</span></li>
        </ul>
      </section>

      <section class="card how">
        <h3>{{ t('gt.how') }}</h3>
        <ul><li v-for="i in 4" :key="i">{{ t(`dt.how${i}`) }}</li></ul>
      </section>
    </template>
  </article>
</template>

<style scoped>
.dt { display: grid; grid-template-columns: minmax(0, 1fr); gap: 16px; padding: 30px 0 0; }
.hero { display: grid; gap: 8px; }
.hero .dim { max-width: 760px; }
.card { padding: 16px 18px 18px; display: grid; gap: 14px; }
.need { justify-items: start; }
.what { margin: 0; padding-left: 18px; color: var(--text-2); display: grid; gap: 6px; font-size: 14px; }
.controls { display: flex; flex-wrap: wrap; gap: 14px 22px; }
.actions { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }
.btn.danger { background: linear-gradient(180deg, #ff7a93, var(--danger)); color: #1a0006; font-weight: 700; box-shadow: none; }
.small { font-size: 12.5px; margin: 0; }
.vol { margin: 0; }

.live { display: grid; gap: 12px; }
.progress { height: 4px; background: var(--border); overflow: hidden; }
.progress i { display: block; height: 100%; background: linear-gradient(90deg, var(--accent), var(--magenta)); box-shadow: 0 0 8px var(--accent); transition: width .6s linear; }
.state { display: flex; flex-wrap: wrap; gap: 6px 18px; font-size: 12.5px; color: var(--text-2); text-transform: uppercase; letter-spacing: .06em; }
.state .warn { color: var(--c-approximate); }

.grid { width: 100%; max-width: 760px; border-collapse: separate; border-spacing: 6px; }
.grid thead th { font: 600 11px var(--mono); text-transform: uppercase; letter-spacing: .12em; color: var(--text-2); text-align: center; }
.grid thead th small { display: block; font-size: 10px; color: var(--text-3); letter-spacing: .06em; text-transform: none; }
.grid tbody th { text-align: left; font-size: 12.5px; color: var(--accent); white-space: nowrap; padding-right: 6px; }
.grid td { text-align: right; padding: 10px 14px; background: rgba(8, 12, 20, .7); box-shadow: inset 0 0 0 1px var(--border); min-width: 150px; }
.grid td b { display: block; font-size: 24px; color: var(--text); font-weight: 600; }
.grid td small { display: block; font-size: 11px; color: var(--text-3); }
.grid td.done { box-shadow: inset 2px 0 0 var(--accent), inset 0 0 0 1px var(--border); }
.grid td.now { box-shadow: inset 0 0 0 1px var(--yellow), 0 0 12px rgba(246, 233, 74, .25); }
.pulse { color: var(--yellow); font-size: 22px; animation: hud-blink 1s steps(1) infinite; }

.result { --bracket: var(--c-exact); }
.result.errors, .result.failed { --bracket: var(--danger); }
.result.link_downgraded, .result.low_space, .result.usb2, .result.stopped { --bracket: var(--c-approximate); }
.verdict { display: flex; gap: 12px; align-items: flex-start; }
.verdict strong { font: 700 16px var(--display); text-transform: uppercase; letter-spacing: .06em; }
.verdict :deep(svg) { flex: none; margin-top: 2px; color: var(--c-exact); }
.result.errors .verdict :deep(svg), .result.failed .verdict :deep(svg) { color: var(--danger); }
.result.link_downgraded .verdict :deep(svg), .result.low_space .verdict :deep(svg), .result.usb2 .verdict :deep(svg), .result.stopped .verdict :deep(svg) { color: var(--c-approximate); }
.tiles { display: grid; grid-template-columns: repeat(auto-fill, minmax(160px, 1fr)); gap: 8px; }
.tile { padding: 10px 12px; background: rgba(8, 12, 20, .6); box-shadow: inset 2px 0 0 var(--accent), inset 0 0 0 1px var(--border); min-width: 0; }
.tile.main-tile { box-shadow: inset 2px 0 0 var(--magenta), inset 0 0 0 1px var(--magenta-line); }
.tile.bad { box-shadow: inset 2px 0 0 var(--danger), inset 0 0 0 1px rgba(255, 77, 109, .5); }
.tk { font: 600 10.5px/1.3 var(--mono); text-transform: uppercase; letter-spacing: .1em; color: var(--text-3); }
.tv { margin-top: 4px; font-size: 21px; color: var(--text); }
.ts { margin-top: 4px; font-size: 11px; color: var(--text-3); }
.lims { margin: 0; padding: 0; list-style: none; display: grid; gap: 6px; font-size: 12.5px; color: var(--text-2); }
.lims li { display: flex; gap: 8px; align-items: flex-start; }
.how ul { margin: 0; padding: 0; list-style: none; display: grid; gap: 8px; color: var(--text-2); font-size: 14px; }
.how li { position: relative; padding-left: 18px; }
.how li::before { content: ''; position: absolute; left: 2px; top: .6em; width: 6px; height: 6px; background: var(--accent); box-shadow: 0 0 6px var(--accent); }
.bad { color: var(--danger) !important; }

@media (max-width: 640px) {
  .card { padding: 12px; }
  .grid td { min-width: 0; padding: 8px; }
  .grid td b { font-size: 18px; }
}
</style>
