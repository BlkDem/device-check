<script setup lang="ts">
import { barPercent, toGbps } from '~/lib/benchmark'
import { formatBytes } from '~/lib/format'
import type { Field } from '~/lib/types'

const { t, locale } = useI18n()
const { agent, memBench, memBenchStatus, runMemoryBenchmark } = useScan()

const supported = computed(() => !!agent.value?.features.includes('memory_benchmark'))
const running = computed(() => memBenchStatus.value === 'running')
const b = computed(() => memBench.value?.memory_benchmark ?? null)
const has = <T,>(f?: Field<T>): f is Field<T> & { value: T } => !!f && f.confidence !== 'unavailable' && f.value !== null
const why = (f?: Field) => (f?.reason ? t(`reason.${f.reason}`) : t('status.unavailable_value'))
const gbps = (n: number) => toGbps(n).toLocaleString(locale.value, { minimumFractionDigits: 1, maximumFractionDigits: 1 })

interface Tile { key: string; field: Field<number>; value: string | null; bar?: number; sub?: string }

const tiles = computed<Tile[]>(() => {
  const r = b.value
  if (!r) return []
  const peak = has(r.theoretical_bandwidth_bytes_per_sec) ? r.theoretical_bandwidth_bytes_per_sec.value : null
  const bw = (key: string, f: Field<number>, sub?: string): Tile => ({
    key, field: f, value: has(f) ? `${gbps(f.value)} ${t('unit.gbps')}` : null, bar: has(f) && peak ? barPercent(f.value, peak) : undefined, sub,
  })
  return [
    bw('read', r.read_bytes_per_sec, has(r.read_efficiency_percent) ? t('mb.efficiency', { p: r.read_efficiency_percent.value.toLocaleString(locale.value) }) : undefined),
    bw('write', r.write_bytes_per_sec),
    bw('copy', r.copy_bytes_per_sec, t('mb.copy_hint')),
    { key: 'latency', field: r.latency_ns, value: has(r.latency_ns) ? `${r.latency_ns.value.toLocaleString(locale.value)} ${t('unit.ns')}` : null, sub: t('mb.latency_hint') },
  ]
})

const meta = computed(() => {
  const r = b.value
  if (!r) return ''
  return [
    has(r.threads) ? t('mb.threads', { n: r.threads.value }) : '',
    has(r.instruction_set) ? r.instruction_set.value : '',
    has(r.buffer_bytes) ? t('mb.buffer', { size: formatBytes(r.buffer_bytes.value, t) }) : '',
    memBench.value ? new Date(memBench.value.collected_at).toLocaleString(locale.value) : '',
  ].filter(Boolean).join(' · ')
})
</script>

<template>
  <div class="mb">
    <p v-if="!supported" class="notice"><HwIcon name="info" :size="16" /><span>{{ t('mb.update_agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
    <template v-else>
      <div class="head">
        <p class="dim">{{ t('mb.intro') }}</p>
        <button class="btn primary" :disabled="running" @click="runMemoryBenchmark">
          <HwIcon name="memory" :size="16" />{{ running ? t('mb.running') : b ? t('mb.rerun') : t('mb.run') }}
        </button>
      </div>
      <p v-if="running" class="muted">{{ t('mb.running_hint') }}</p>
      <p v-if="memBenchStatus === 'error'" class="notice warn"><HwIcon name="alert" :size="16" />{{ t('mb.error') }}</p>

      <template v-if="b">
        <div class="tiles">
          <div v-for="m in tiles" :key="m.key" class="tile" :class="{ off: m.value === null }" :title="m.field.source">
            <div class="tk">{{ t(`mb.m.${m.key}`) }}</div>
            <div class="tv mono">{{ m.value ?? why(m.field) }}</div>
            <div v-if="m.bar !== undefined" class="tbar"><i :style="{ width: m.bar + '%' }" /></div>
            <div v-if="m.sub" class="ts">{{ m.sub }}</div>
          </div>
        </div>
        <p class="peak mono">
          <template v-if="has(b.theoretical_bandwidth_bytes_per_sec)">
            {{ t('mb.peak') }}: {{ gbps(b.theoretical_bandwidth_bytes_per_sec.value) }} {{ t('unit.gbps') }}
            <span class="dim">({{ b.memory_type.value ?? '' }}-{{ b.speed_mts.value ?? '?' }}, {{ has(b.channels) ? t(`enum.${b.channels.value}`) : '?' }})</span>
          </template>
          <template v-else>{{ t('mb.peak') }}: {{ why(b.theoretical_bandwidth_bytes_per_sec) }}</template>
        </p>
        <p class="meta muted">{{ meta }}</p>
        <ul v-if="memBench?.limitations.length" class="lims">
          <li v-for="l in memBench.limitations" :key="l.code"><HwIcon name="info" :size="14" /><span>{{ t(`lim.${l.code}`) }}</span></li>
        </ul>
      </template>
    </template>
  </div>
</template>

<style scoped>
.mb { display: grid; gap: 12px; }
.head { display: flex; gap: 14px; align-items: center; justify-content: space-between; flex-wrap: wrap; }
.head .dim { margin: 0; max-width: 640px; font-size: 13.5px; }
.tiles { display: grid; grid-template-columns: repeat(auto-fill, minmax(170px, 1fr)); gap: 8px; }
.tile { padding: 10px 12px; background: rgba(8, 12, 20, .6); box-shadow: inset 2px 0 0 var(--c-approximate), inset 0 0 0 1px var(--border); min-width: 0; }
.tk { font: 600 10.5px/1.3 var(--mono); text-transform: uppercase; letter-spacing: .1em; color: var(--text-3); }
.tv { margin-top: 4px; font-size: 20px; color: var(--text); }
.off .tv { font-size: 12px; color: var(--text-3); font-style: italic; }
.tbar { margin-top: 6px; height: 4px; background: var(--border); }
.tbar i { display: block; height: 100%; background: var(--accent); box-shadow: 0 0 6px var(--accent); }
.ts { margin-top: 4px; font-size: 11px; color: var(--text-3); }
.peak { margin: 0; font-size: 12.5px; color: var(--text-2); }
.dim { color: var(--text-3); }
.meta { margin: 0; font-size: 12px; }
.lims { margin: 0; padding: 0; list-style: none; display: grid; gap: 6px; font-size: 12.5px; color: var(--text-2); }
.lims li { display: flex; gap: 8px; align-items: flex-start; }
@media (max-width: 640px) {
  .head .btn { width: 100%; justify-content: center; }
}
</style>
