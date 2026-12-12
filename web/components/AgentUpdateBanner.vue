<script setup lang="ts">
const { t } = useI18n()
const { agent, updateStatus, updateError, installUpdate } = useScan()

const u = computed(() => agent.value?.update ?? null)
const installing = computed(() => updateStatus.value === 'installing' || !!u.value?.installing)
</script>

<template>
  <div v-if="u" class="upd card" :class="{ busy: installing }" role="status">
    <HwIcon name="download" :size="20" />
    <div class="txt">
      <strong>{{ t('upd.available', { v: u.version, current: agent?.version ?? '' }) }}</strong>
      <span v-if="installing" class="dim">{{ t('upd.installing') }}</span>
      <span v-else-if="updateStatus === 'error'" class="err">{{ t('upd.failed') }} <code>{{ updateError }}</code></span>
      <span v-else-if="u.can_install" class="dim">{{ t('upd.install_hint') }}</span>
      <span v-else class="dim">{{ t('upd.download_hint') }}</span>
    </div>
    <div class="acts">
      <a v-if="u.release_url" :href="u.release_url" target="_blank" rel="noopener" class="btn">{{ t('upd.whats_new') }}</a>
      <button v-if="u.can_install" class="btn primary" :disabled="installing" @click="installUpdate">
        {{ installing ? t('upd.installing_short') : t('upd.install') }}
      </button>
      <a v-else :href="u.download_url" target="_blank" rel="noopener" class="btn primary">{{ t('upd.download') }}</a>
    </div>
  </div>
</template>

<style scoped>
.upd {
  display: flex; align-items: center; gap: 14px; padding: 12px 16px; color: var(--accent);
  box-shadow: inset 2px 0 0 var(--accent), inset 0 0 0 1px var(--accent-line);
}
.upd.busy { opacity: .85; }
.txt { display: grid; gap: 2px; flex: 1; min-width: 0; color: var(--text); }
.txt .dim { color: var(--text-2); font-size: 13px; }
.txt .err { color: var(--danger); font-size: 13px; }
.acts { display: flex; gap: 8px; flex-wrap: wrap; }
@media (max-width: 640px) {
  .upd { flex-wrap: wrap; }
  .acts { width: 100%; }
  .acts .btn { flex: 1; justify-content: center; }
}
</style>
