<script setup lang="ts" generic="T extends string | number | null">
/** Segmented choice (radio group styled as HUD buttons). */
defineProps<{ options: { value: T; label: string; hint?: string }[]; label: string; disabled?: boolean }>()
const model = defineModel<T>({ required: true })
</script>

<template>
  <div class="seg" role="radiogroup" :aria-label="label">
    <span class="sl">{{ label }}</span>
    <div class="opts">
      <button
        v-for="o in options" :key="String(o.value)" type="button" role="radio" :aria-checked="o.value === model"
        :class="{ on: o.value === model }" :disabled="disabled" :title="o.hint" @click="model = o.value"
      >{{ o.label }}</button>
    </div>
  </div>
</template>

<style scoped>
.seg { display: grid; gap: 6px; min-width: 0; }
.sl { font: 600 10.5px/1.2 var(--mono); text-transform: uppercase; letter-spacing: .16em; color: var(--text-3); }
.opts { display: flex; flex-wrap: wrap; gap: 2px; }
button {
  padding: 7px 11px; border: 0; cursor: pointer; white-space: nowrap;
  background: var(--surface-2); color: var(--text-2); box-shadow: inset 0 0 0 1px var(--border);
  font: 600 11.5px/1.2 var(--mono); text-transform: uppercase; letter-spacing: .08em;
  transition: color .15s, background-color .15s, box-shadow .15s;
}
button:hover:not(:disabled) { color: var(--text); box-shadow: inset 0 0 0 1px var(--accent-line); }
button.on { color: #001218; background: var(--accent); box-shadow: 0 0 10px rgba(25, 230, 255, .35); }
button:disabled { opacity: .45; cursor: not-allowed; }
button:focus-visible { outline: none; box-shadow: inset 0 0 0 2px var(--yellow); }
</style>
