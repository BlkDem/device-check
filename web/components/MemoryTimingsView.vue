<script setup lang="ts">
import * as S from '~/lib/sections'
import type { MemoryInfo } from '~/lib/types'

const props = defineProps<{ memory: MemoryInfo }>()
const { t } = useI18n()
const { agent, origin, timingsStatus, readMemoryTimings } = useScan()

const timings = computed(() => props.memory.timings)
const anyValue = computed(() => !!timings.value && Object.values(timings.value).some((f) => f && f.confidence !== 'unavailable'))
/** Rated timings per part number, deduplicated across identical modules. */
const rated = computed(() => [...new Set(props.memory.modules
  .filter((m) => m.part_speed_mts?.confidence !== 'unavailable' && m.part_speed_mts?.value)
  .map((m) => `${m.part_speed_mts!.value} ${t('unit.mts')}${m.part_timings?.value ? ' ' + m.part_timings.value : ''}`))])
const canRead = computed(() => !!agent.value?.features.includes('memory_timings') && origin.value === 'scan')
const reading = computed(() => timingsStatus.value === 'reading')
const outcome = computed(() => (['idle', 'reading', 'ok'].includes(timingsStatus.value) ? null : timingsStatus.value))
</script>

<template>
  <div v-if="timings" class="tm">
    <FieldList v-if="anyValue" :defs="S.TIMING_FIELDS" :data="timings" />
    <template v-else>
      <p class="notice">
        <HwIcon name="info" :size="16" />
        <span>{{ t('mem.timings_driver') }}{{ rated.length ? ' ' + t('mem.timings_rated', { v: rated.join(', ') }) : '' }}</span>
      </p>
      <div v-if="canRead" class="read">
        <button class="btn primary" :disabled="reading" @click="readMemoryTimings">
          <HwIcon name="memory" :size="16" />{{ reading ? t('mem.reading') : t('mem.read_timings') }}
        </button>
        <span class="dim">{{ reading ? t('mem.reading_hint') : t('mem.read_hint') }}</span>
      </div>
      <p v-if="outcome" class="notice warn">
        <HwIcon name="alert" :size="16" />
        <span>{{ t(`mem.t.${outcome}`) }}<code v-if="outcome === 'pawnio_not_installed'"> winget install namazso.PawnIO</code></span>
      </p>
    </template>
  </div>
</template>

<style scoped>
.tm { display: grid; gap: 10px; }
.read { display: flex; gap: 12px; align-items: center; flex-wrap: wrap; }
.read .dim { color: var(--text-3); font-size: 12.5px; max-width: 620px; }
.notice code { margin-left: 4px; }
@media (max-width: 640px) {
  .read .btn { width: 100%; justify-content: center; }
}
</style>
