<script setup lang="ts">
const { t } = useI18n()
const { agent } = useScan()

useSeoMeta({
  title: () => t('seo.tests.title'),
  description: () => t('seo.tests.desc'),
  ogTitle: () => `${t('seo.tests.title')} — Device Check`,
  ogDescription: () => t('seo.tests.desc'),
})

const cards = [
  { to: '/gpu-test', icon: 'gpu', key: 'gpu', agent: false },
  { to: '/cpu-test', icon: 'cpu', key: 'cpu', agent: true },
  { to: '/disk-test', icon: 'storage', key: 'disk', agent: true },
] as const
</script>

<template>
  <article class="tests">
    <section class="hero">
      <span class="kicker">{{ t('tests.kicker') }}</span>
      <h1>{{ t('tests.h1') }}</h1>
      <p class="dim">{{ t('tests.lead') }}</p>
    </section>
    <div class="cards">
      <NuxtLink v-for="c in cards" :key="c.to" :to="c.to" class="card tc">
        <span class="ico"><HwIcon :name="c.icon" :size="26" /></span>
        <h2>{{ t(`tests.${c.key}.title`) }}</h2>
        <p class="dim">{{ t(`tests.${c.key}.text`) }}</p>
        <ul><li v-for="i in 3" :key="i">{{ t(`tests.${c.key}.p${i}`) }}</li></ul>
        <span class="need mono" :class="{ ok: !c.agent || agent }">{{ c.agent ? (agent ? t('tests.agent_connected') : t('tests.needs_agent')) : t('tests.browser_only') }}</span>
        <span class="go mono">{{ t('tst.open') }} →</span>
      </NuxtLink>
    </div>
  </article>
</template>

<style scoped>
.tests { display: grid; grid-template-columns: minmax(0, 1fr); gap: 18px; padding: 30px 0 0; }
.hero { display: grid; gap: 8px; }
.hero .dim { max-width: 760px; }
.cards { display: grid; grid-template-columns: repeat(auto-fill, minmax(min(320px, 100%), 1fr)); gap: 14px; }
.tc { display: grid; gap: 10px; align-content: start; padding: 20px 20px 18px; color: var(--text); text-decoration: none; }
.tc:hover { text-decoration: none; --fill: linear-gradient(180deg, rgba(20, 34, 52, .96), rgba(10, 16, 26, .96)); }
.ico { color: var(--accent); filter: drop-shadow(0 0 6px rgba(25, 230, 255, .55)); }
.tc h2 { font-size: 20px; }
.tc .dim { font-size: 14px; }
.tc ul { margin: 0; padding-left: 18px; color: var(--text-2); font-size: 13.5px; display: grid; gap: 4px; }
.need { font-size: 11px; letter-spacing: .1em; text-transform: uppercase; color: var(--c-approximate); }
.need.ok { color: var(--c-exact); }
.go { color: var(--accent); font-size: 12px; letter-spacing: .1em; text-transform: uppercase; }
</style>
