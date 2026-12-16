<script setup lang="ts">
import { severityRank, type HealthAlert } from '~/lib/storage'

/** Health Engine findings of the agent (storage + battery), most severe first. `subject` names the disk, volume or battery. */
const props = defineProps<{ alerts: HealthAlert[]; subject: (a: HealthAlert) => string }>()
const { t, has, locale } = useI18n()

const sorted = computed(() => [...props.alerts].sort((a, b) => severityRank(a.severity) - severityRank(b.severity)))
const num = (v: number) => v.toLocaleString(locale.value, { maximumFractionDigits: 1 })
const unit = (a: HealthAlert) => (a.unit === 'celsius' ? ' °C' : a.unit === 'percent' ? '%' : '')

function figures(a: HealthAlert): string {
  if (a.value === null) return ''
  const v = `${num(a.value)}${unit(a)}`
  // Counters (sectors, errors) are alarming above zero: the threshold "0" adds nothing.
  return a.threshold !== null && a.unit !== 'count' ? `${v} · ${t('alert.threshold')} ${num(a.threshold)}${unit(a)}` : v
}
const rec = (a: HealthAlert) => (has(`alert.rec.${a.type}`) ? t(`alert.rec.${a.type}`) : '')
</script>

<template>
  <div class="alerts">
    <p v-if="!sorted.length" class="ok"><HwIcon name="check" :size="16" />{{ t('alert.none') }}</p>
    <ul v-else>
      <li v-for="a in sorted" :key="a.id" :class="a.severity">
        <span class="sev mono">{{ t(`alert.sev.${a.severity}`) }}</span>
        <div class="txt">
          <div class="title">{{ t(`alert.${a.type}`, { subject: subject(a) }) }}<span v-if="figures(a)" class="fig mono">{{ figures(a) }}</span></div>
          <div class="why">{{ t(`alert.reason.${a.reason}`) }}</div>
          <div v-if="rec(a)" class="rec">{{ rec(a) }}</div>
          <div class="src mono">{{ a.source }}</div>
        </div>
      </li>
    </ul>
  </div>
</template>

<style scoped>
.alerts { display: grid; gap: 8px; }
.ok { display: flex; gap: 8px; align-items: center; margin: 0; padding: 10px 12px; color: var(--c-exact); box-shadow: inset 2px 0 0 var(--c-exact), inset 0 0 0 1px var(--border); }
ul { margin: 0; padding: 0; list-style: none; display: grid; gap: 8px; }
li { display: grid; grid-template-columns: 92px minmax(0, 1fr); gap: 12px; padding: 10px 12px; background: rgba(8, 12, 20, .6); box-shadow: inset 2px 0 0 var(--sev), inset 0 0 0 1px var(--border); --sev: var(--text-3); }
li.warning { --sev: var(--c-approximate); }
li.critical, li.emergency { --sev: var(--danger); box-shadow: inset 2px 0 0 var(--sev), inset 0 0 0 1px rgba(255, 77, 109, .45); }
li.info { --sev: var(--accent); }
.sev { font-size: 10.5px; font-weight: 600; text-transform: uppercase; letter-spacing: .1em; color: var(--sev); padding-top: 2px; }
.title { color: var(--text); font-weight: 600; }
.fig { margin-left: 10px; font-size: 12px; font-weight: 400; color: var(--sev); }
.why, .rec { margin-top: 3px; font-size: 13px; color: var(--text-2); }
.rec { color: var(--text); }
.src { margin-top: 4px; font-size: 10.5px; color: var(--text-3); }
@media (max-width: 560px) { li { grid-template-columns: minmax(0, 1fr); gap: 4px; } }
</style>
