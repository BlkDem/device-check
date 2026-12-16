<script setup lang="ts">
import type { Field } from '~/lib/types'

/** Health Engine verdict for a device: healthy | good | warning | critical, or why there is none. */
const props = defineProps<{ field: Field<string> }>()
const { t } = useI18n()
const value = computed(() => (props.field.confidence !== 'unavailable' ? props.field.value : null))
const title = computed(() => [props.field.source, props.field.note ? t(`note.${props.field.note}`) : ''].filter(Boolean).join(' · '))
</script>

<template>
  <span class="hs mono" :class="value ?? 'none'" :title="title">
    <i aria-hidden="true" />{{ value ? t(`hs.${value}`) : t(`reason.${field.reason ?? 'not_evaluated'}`) }}
    <span v-if="value && field.note" class="note">· {{ t(`note.${field.note}`) }}</span>
  </span>
</template>

<style scoped>
.hs { display: inline-flex; align-items: center; gap: 7px; padding: 4px 10px; font-size: 11.5px; letter-spacing: .08em; text-transform: uppercase; color: var(--c); box-shadow: inset 0 0 0 1px var(--c); --c: var(--text-3); white-space: nowrap; }
.hs i { width: 7px; height: 7px; background: var(--c); box-shadow: 0 0 6px var(--c); }
.healthy, .good { --c: var(--c-exact); }
.warning { --c: var(--c-approximate); }
.critical { --c: var(--danger); }
.none { text-transform: none; letter-spacing: .02em; }
.none i { box-shadow: none; }
.note { text-transform: none; letter-spacing: .02em; color: var(--text-3); }
</style>
