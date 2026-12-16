<script setup lang="ts">
import type { Battery } from '~/lib/battery'
import type { Field } from '~/lib/types'

defineProps<{ batteries: Battery[] }>()
const { t, has: hasKey, locale } = useI18n()

const has = <T,>(f?: Field<T>): f is Field<T> & { value: T } => !!f && f.confidence !== 'unavailable' && f.value !== null
const why = (f?: Field) => (f?.reason ? t(`reason.${f.reason}`) : t('status.unavailable_value'))
const num = (v: number, d = 1) => v.toLocaleString(locale.value, { maximumFractionDigits: d })
const wh = (f: Field<number>) => (has(f) ? `${num(f.value / 1000)} ${t('bat.wh')}` : null)
const chem = (c: string) => (hasKey(`bat.chem.${c}`) ? t(`bat.chem.${c}`) : c)

interface Metric { key: string; value: string | null; field?: Field; sub?: string; bar?: number; level?: string }

function metrics(b: Battery): Metric[] {
  const level = b.health.status.value === 'critical' ? 'critical' : b.health.status.value === 'warning' ? 'warning' : has(b.capacity_percent) ? 'ok' : undefined
  const state = has(b.power_state) ? t(`bat.state.${b.power_state.value}`) : ''
  return [
    { key: 'capacity', field: b.capacity_percent, value: has(b.capacity_percent) ? `${num(b.capacity_percent.value)}%` : null,
      bar: has(b.capacity_percent) ? Math.min(100, b.capacity_percent.value) : undefined, level, sub: t('bat.capacity_hint') },
    { key: 'wear', field: b.wear_percent, value: has(b.wear_percent) ? `${num(b.wear_percent.value)}%` : null },
    { key: 'design', field: b.design_capacity_mwh, value: wh(b.design_capacity_mwh) },
    { key: 'full', field: b.full_charge_capacity_mwh, value: wh(b.full_charge_capacity_mwh) },
    { key: 'cycles', field: b.cycle_count, value: has(b.cycle_count) ? num(b.cycle_count.value, 0) : null },
    { key: 'charge', field: b.charge_percent, value: has(b.charge_percent) ? `${num(b.charge_percent.value, 0)}%` : null, sub: state || undefined },
    { key: 'rate', field: b.rate_mw, value: has(b.rate_mw) ? `${num(b.rate_mw.value / 1000)} ${t('bat.w')}` : null },
    { key: 'voltage', field: b.voltage_mv, value: has(b.voltage_mv) ? `${num(b.voltage_mv.value / 1000, 2)} ${t('bat.v')}` : null },
  ]
}
</script>

<template>
  <div class="bats">
    <div v-for="b in batteries" :key="b.id" class="bat card">
      <div class="bh">
        <div>
          <div class="model">{{ b.name.value ?? t('bat.battery') }}</div>
          <div class="chips mono">
            <span v-if="has(b.manufacturer)" class="chip">{{ b.manufacturer.value }}</span>
            <span v-if="has(b.chemistry)" class="chip">{{ chem(b.chemistry.value) }}</span>
          </div>
        </div>
        <HealthStatus :field="b.health.status" />
      </div>
      <div class="metrics">
        <div v-for="m in metrics(b)" :key="m.key" class="metric" :class="[m.level, { off: m.value === null }]" :title="m.field?.source">
          <div class="mk">{{ t(`bat.m.${m.key}`) }}</div>
          <div class="mv mono">{{ m.value ?? why(m.field) }}</div>
          <div v-if="m.bar !== undefined" class="mbar"><i :style="{ width: m.bar + '%' }" /></div>
          <div v-if="m.sub" class="ms">{{ m.sub }}</div>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.bats { display: grid; gap: 14px; }
.bat { padding: 16px; display: grid; gap: 14px; }
.bh { display: flex; justify-content: space-between; gap: 12px; flex-wrap: wrap; align-items: flex-start; }
.model { font: 600 16px/1.3 var(--display); letter-spacing: .04em; color: var(--text); }
.chips { display: flex; gap: 6px; flex-wrap: wrap; margin-top: 6px; font-size: 11px; }
.chip { padding: 2px 7px; box-shadow: inset 0 0 0 1px var(--border-strong); color: var(--text-2); text-transform: uppercase; letter-spacing: .08em; }
.metrics { display: grid; grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 8px; }
.metric { padding: 10px 12px; background: rgba(8, 12, 20, .6); box-shadow: inset 0 0 0 1px var(--border); min-width: 0; }
.metric.ok { box-shadow: inset 2px 0 0 var(--c-exact), inset 0 0 0 1px var(--border); }
.metric.warning { box-shadow: inset 2px 0 0 var(--c-approximate), inset 0 0 0 1px var(--border); }
.metric.critical { box-shadow: inset 2px 0 0 var(--danger), inset 0 0 0 1px rgba(255, 77, 109, .45); }
.mk { font: 600 10.5px/1.3 var(--mono); text-transform: uppercase; letter-spacing: .1em; color: var(--text-3); }
.mv { margin-top: 4px; font-size: 16px; color: var(--text); word-break: break-word; }
.off .mv { font-size: 12px; color: var(--text-3); font-style: italic; }
.ms { margin-top: 3px; font-size: 11px; color: var(--text-3); }
.mbar { margin-top: 6px; height: 4px; background: var(--border); }
.mbar i { display: block; height: 100%; background: var(--c-exact); }
.warning .mbar i { background: var(--c-approximate); }
.critical .mbar i { background: var(--danger); }
</style>
