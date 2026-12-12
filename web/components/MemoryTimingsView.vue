<script setup lang="ts">
import * as S from '~/lib/sections'
import type { MemoryInfo } from '~/lib/types'

const props = defineProps<{ memory: MemoryInfo }>()
const { t } = useI18n()

const timings = computed(() => props.memory.timings)
const anyValue = computed(() => !!timings.value && Object.values(timings.value).some((f) => f && f.confidence !== 'unavailable'))
/** Rated timings per part number, deduplicated across identical modules. */
const rated = computed(() => [...new Set(props.memory.modules
  .filter((m) => m.part_speed_mts?.confidence !== 'unavailable' && m.part_speed_mts?.value)
  .map((m) => `${m.part_speed_mts!.value} ${t('unit.mts')}${m.part_timings?.value ? ' ' + m.part_timings.value : ''}`))])
</script>

<template>
  <div v-if="timings" class="tm">
    <FieldList v-if="anyValue" :defs="S.TIMING_FIELDS" :data="timings" />
    <p v-else class="notice">
      <HwIcon name="info" :size="16" />
      <span>{{ t('mem.timings_driver') }}{{ rated.length ? ' ' + t('mem.timings_rated', { v: rated.join(', ') }) : '' }}</span>
    </p>
  </div>
</template>

<style scoped>
.tm { display: grid; gap: 8px; }
</style>
