<script setup lang="ts">
import { freeSlots } from '~/lib/report'
import type { HealthAlert } from '~/lib/storage'
import * as S from '~/lib/sections'

const { t, has, locale } = useI18n()
const { report, origin, agent, storage, storageStatus, battery } = useScan()
const hide = useState('hideUnavailable', () => false)
const savedOpen = ref(false)

useSeoMeta({
  title: () => t('seo.home.title'),
  description: () => t('seo.home.desc'),
  ogTitle: () => `${t('seo.home.title')} — Device Check`,
  ogDescription: () => t('seo.home.desc'),
})

// ---- health: Health Engine alerts of the agent (≥ 0.7 — the version that also reports the battery)
const engine = computed(() => !!agent.value?.features.includes('battery_health'))
const batteries = computed(() => battery.value?.battery_health.batteries ?? [])
const alerts = computed(() => [...(storage.value?.storage_health.alerts ?? []), ...(battery.value?.battery_health.alerts ?? [])])
function alertSubject(a: HealthAlert): string {
  const sh = storage.value?.storage_health
  if (a.volume_id && sh) {
    const v = [...sh.devices.flatMap((d) => d.volumes), ...sh.other_volumes].find((x) => x.id === a.volume_id)
    if (v?.letter.value) return v.letter.value
  }
  const d = sh?.devices.find((x) => x.id === a.device_id)
  if (d) return d.model.value ?? `${t('sh.disk')} ${d.disk_number.value}`
  const b = batteries.value.find((x) => x.id === a.device_id)
  return b?.name.value ?? t('bat.battery')
}

const memoryView = computed(() => (report.value ? { ...report.value.memory, slots_free: freeSlots(report.value.memory) } : null))
const confidences = ['exact', 'approximate', 'detected', 'unavailable'] as const

// ---- tabs: one section at a time; the active tab lives in the URL fragment (#memory) for links, Back and the overview tiles
const nav = ['cpu', 'motherboard', 'memory', 'gpu', 'storage', 'health', 'displays', 'system', 'browser', 'limitations'] as const
type Tab = (typeof nav)[number]
const shown = (n: Tab) => (n === 'browser' ? !!report.value?.browser : n === 'health' ? !!agent.value : true)
const tabs = computed(() => nav.filter(shown))
const active = useState<Tab>('dashTab', () => 'cpu')
const current = computed<Tab>(() => (tabs.value.includes(active.value) ? active.value : 'cpu'))
const tabIndex = computed(() => tabs.value.indexOf(current.value))
const tabbar = ref<HTMLElement | null>(null)

const isTab = (h: string): h is Tab => (nav as readonly string[]).includes(h)

/**
 * Shows the start of the new tab right under the sticky tab bar: always for links and overview tiles ("force"),
 * otherwise only when the page is already scrolled past the bar (else the reader stays where they are).
 */
function revealPanel(force: boolean) {
  const bar = tabbar.value
  const panel = document.querySelector<HTMLElement>('.sections[role="tabpanel"]')
  if (!bar || !panel) return
  const stickyTop = parseFloat(getComputedStyle(bar).top) || 0
  const barRect = bar.getBoundingClientRect()
  if (!force && barRect.top > stickyTop + 1) return
  const target = panel.getBoundingClientRect().top + scrollY - stickyTop - barRect.height - 12
  scrollTo({ top: Math.max(0, target), behavior: 'instant' })
}

function select(tab: Tab, opts: { focus?: boolean; reveal?: false | 'auto' | 'force' } = {}) {
  active.value = tab
  if (location.hash !== `#${tab}`) history.replaceState(history.state, '', `${location.pathname}${location.search}#${tab}`)
  nextTick(() => {
    const btn = document.getElementById(`tab-${tab}`)
    btn?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
    if (opts.focus) btn?.focus()
    const reveal = opts.reveal ?? 'auto'
    if (reveal) revealPanel(reveal === 'force')
  })
}

function onKey(e: KeyboardEvent) {
  const i = tabIndex.value
  const last = tabs.value.length - 1
  const next = { ArrowRight: i === last ? 0 : i + 1, ArrowLeft: i === 0 ? last : i - 1, Home: 0, End: last }[e.key]
  if (next === undefined) return
  e.preventDefault()
  select(tabs.value[next]!, { focus: true })
}

/** #memory from a link or an overview tile: switch the tab and show it. */
function fromHash() {
  const h = decodeURIComponent(location.hash.slice(1))
  if (isTab(h)) select(h, { reveal: 'force' })
}

onMounted(() => {
  const h = decodeURIComponent(location.hash.slice(1))
  if (isTab(h)) select(h, { reveal: false })
  addEventListener('hashchange', fromHash)
})
onBeforeUnmount(() => removeEventListener('hashchange', fromHash))
</script>

<template>
  <div class="dash">
    <section class="hero">
      <span class="kicker">{{ t('hud.kicker') }}</span>
      <h1>{{ t('dash.title') }}</h1>
      <p class="dim">{{ agent ? t('dash.subtitle_agent') : t('dash.subtitle') }}</p>
    </section>

    <ScanBar @open-saved="savedOpen = true" />

    <AgentUpdateBanner v-if="agent" />

    <NuxtLink v-if="!agent" to="/agent" class="cta card">
      <HwIcon name="download" :size="20" />
      <span><strong>{{ t('cta.title') }}</strong><span class="dim">{{ t('cta.text') }}</span></span>
      <span class="mono go">{{ t('cta.go') }} →</span>
    </NuxtLink>

    <div class="legend">
      <span class="lg-title">{{ t('hud.legend') }}</span>
      <span v-for="c in confidences" :key="c" class="lg"><ConfidenceBadge :c="c" /><span class="muted">{{ t(`status.desc.${c}`) }}</span></span>
    </div>

    <template v-if="report && memoryView">
      <div v-if="origin === 'saved'" class="notice warn">
        <HwIcon name="alert" :size="16" />
        {{ t('saved.banner', { date: new Date(report.scan.created_at).toLocaleString(locale) }) }}
      </div>

      <h3 class="sec-title">{{ t('section.overview') }}</h3>
      <OverviewGrid :report="report" />

      <div ref="tabbar" class="subnav">
        <div class="links" role="tablist" :aria-label="t('section.overview')" @keydown="onKey">
          <button
            v-for="(n, i) in tabs" :id="`tab-${n}`" :key="n" type="button" role="tab"
            :aria-selected="n === current" :aria-controls="`panel-${n}`" :tabindex="n === current ? 0 : -1"
            :class="{ on: n === current }" @click="select(n)"
          >
            <span class="num" aria-hidden="true">{{ String(i + 1).padStart(2, '0') }}</span>{{ has(`tab.${n}`) ? t(`tab.${n}`) : t(`section.${n}`) }}
          </button>
        </div>
        <label class="toggle"><input v-model="hide" type="checkbox" /> {{ t('action.hide_unavailable') }}</label>
      </div>

      <div :id="`panel-${current}`" class="sections" role="tabpanel" :aria-labelledby="`tab-${current}`"
        :style="{ counterReset: `sec ${tabIndex}` }">
        <SectionCard v-if="current === 'cpu'" id="cpu" icon="cpu" :title="t('section.cpu')">
          <FieldList :defs="S.CPU_FIELDS" :data="report.cpu" />
          <NuxtLink to="/cpu-test" class="test-link"><HwIcon name="cpu" :size="18" /><span><strong>{{ t('ct.h1') }}</strong><span class="dim">{{ t('dash.cpu_test') }}</span></span><span class="mono go">{{ t('tst.open') }} →</span></NuxtLink>
        </SectionCard>

        <SectionCard v-if="current === 'motherboard'" id="motherboard" icon="board" :title="t('section.motherboard')">
          <p v-if="report.scan.source === 'browser'" class="notice"><HwIcon name="info" :size="16" /><span>{{ t('notice.agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
          <FieldList :defs="S.BOARD_FIELDS" :data="report.motherboard" />
        </SectionCard>

        <SectionCard v-if="current === 'memory'" id="memory" icon="memory" :title="t('section.memory')">
          <FieldList :defs="S.MEMORY_FIELDS" :data="memoryView" />
          <template v-if="report.memory.timings">
            <h3>{{ t('mem.timings') }}</h3>
            <MemoryTimingsView :memory="report.memory" />
          </template>
          <template v-if="agent && origin === 'scan'">
            <h3>{{ t('mb.title') }}</h3>
            <MemoryBench />
          </template>
          <h3>{{ t('slots.title') }}</h3>
          <MemorySlots :memory="report.memory" />
          <h3>{{ t('section.modules') }}</h3>
          <p v-if="!report.memory.modules.length" class="notice"><HwIcon name="info" :size="16" />{{ t('notice.modules') }}</p>
          <div v-else class="sub-grid">
            <div v-for="(m, i) in report.memory.modules" :key="i" class="sub card">
              <h3>{{ t('section.module') }} {{ i + 1 }}</h3>
              <FieldList :defs="S.MODULE_FIELDS" :data="m" />
            </div>
          </div>
        </SectionCard>

        <SectionCard v-if="current === 'gpu'" id="gpu" icon="gpu" :title="t('section.gpu')" :subtitle="report.scan.source === 'browser' ? t('gpu.single_note') : undefined">
          <p v-if="!report.gpu.length" class="notice"><HwIcon name="info" :size="16" />{{ t('reason.api_unsupported') }}</p>
          <div v-for="(g, i) in report.gpu" :key="i">
            <h3 v-if="report.gpu.length > 1">{{ t('gpu.adapter', { n: i + 1 }) }}</h3>
            <FieldList :defs="S.GPU_FIELDS" :data="g" />
          </div>
          <NuxtLink to="/gpu-test" class="test-link"><HwIcon name="gpu" :size="18" /><span><strong>{{ t('gt.h1') }}</strong><span class="dim">{{ t('dash.gpu_test') }}</span></span><span class="mono go">{{ t('tst.open') }} →</span></NuxtLink>
        </SectionCard>

        <SectionCard v-if="current === 'storage'" id="storage" icon="storage" :title="t('section.storage')">
          <p v-if="!report.storage.length" class="notice"><HwIcon name="info" :size="16" /><span>{{ t('notice.storage') }} {{ t('notice.agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
          <div v-for="(d, i) in report.storage" :key="i" class="sub card">
            <FieldList :defs="S.STORAGE_FIELDS" :data="d" />
          </div>
          <h3>{{ t('section.volumes') }}</h3>
          <p v-if="!report.volumes.length" class="notice"><HwIcon name="info" :size="16" />{{ t('notice.volumes') }}</p>
          <VolumeTable v-else :volumes="report.volumes" />
          <NuxtLink to="/disk-test" class="test-link"><HwIcon name="storage" :size="18" /><span><strong>{{ t('dt.h1') }}</strong><span class="dim">{{ t('dash.disk_test') }}</span></span><span class="mono go">{{ t('tst.open') }} →</span></NuxtLink>
        </SectionCard>

        <SectionCard v-if="current === 'health' && agent" id="health" icon="heart" :title="t('section.health')" :subtitle="t(engine ? 'health.subtitle2' : 'health.subtitle')">
          <template v-if="engine && (storage || battery)">
            <h3>{{ t('health.alerts') }}</h3>
            <HealthAlerts :alerts="alerts" :subject="alertSubject" />
          </template>
          <h3 v-if="engine">{{ t('health.drives') }}</h3>
          <p v-if="storageStatus === 'loading'" class="muted">{{ t('health.loading') }}</p>
          <p v-else-if="storageStatus === 'error'" class="notice warn"><HwIcon name="alert" :size="16" />{{ t('health.error') }}</p>
          <p v-else-if="!agent.features.includes('storage_health')" class="notice"><HwIcon name="info" :size="16" /><span>{{ t('health.update_agent') }} <NuxtLink to="/agent">{{ t('cta.go') }}</NuxtLink></span></p>
          <StorageHealth v-else-if="storage" :report="storage" :engine="engine" />
          <template v-if="batteries.length">
            <h3>{{ t('health.battery') }}</h3>
            <BatteryHealth :batteries="batteries" />
          </template>
        </SectionCard>

        <SectionCard v-if="current === 'displays'" id="displays" icon="display" :title="t('section.displays')" :subtitle="report.scan.source === 'browser' ? t('display.only_current') : undefined">
          <div v-for="(d, i) in report.displays" :key="i">
            <h3 v-if="report.displays.length > 1">{{ t('display.n', { n: i + 1 }) }}</h3>
            <FieldList :defs="S.DISPLAY_FIELDS" :data="d" />
          </div>
        </SectionCard>

        <SectionCard v-if="current === 'system'" id="system" icon="system" :title="t('section.system')">
          <FieldList :defs="S.SYSTEM_FIELDS" :data="report.system" />
        </SectionCard>

        <SectionCard v-if="current === 'browser' && report.browser" id="browser" icon="browser" :title="t('section.browser')">
          <FieldList :defs="S.BROWSER_FIELDS" :data="report.browser" />
        </SectionCard>

        <SectionCard v-if="current === 'limitations'" id="limitations" icon="alert" :title="t('section.limitations')">
          <ul class="lims">
            <li v-for="l in report.limitations" :key="l.code"><span class="mono tag">{{ l.section }}</span><span>{{ t(`lim.${l.code}`) }}</span></li>
          </ul>
          <NuxtLink to="/limitations" class="more">{{ t('nav.limitations') }} →</NuxtLink>
        </SectionCard>
      </div>
    </template>

    <section v-else class="card empty">
      <div class="reticle" aria-hidden="true">
        <span class="ring" />
        <span class="art">
          <HwIcon name="cpu" :size="30" /><HwIcon name="memory" :size="30" /><HwIcon name="gpu" :size="30" /><HwIcon name="display" :size="30" />
        </span>
      </div>
      <span class="kicker">{{ t('hud.awaiting') }}</span>
      <h2>{{ t('empty.title') }}</h2>
      <p class="dim">{{ t('empty.text') }}</p>
      <ul>
        <li v-for="i in 4" :key="i"><span class="ok mono" aria-hidden="true">[+]</span>{{ t(`empty.p${i}`) }}</li>
      </ul>
    </section>

    <SavedPanel v-if="savedOpen" @close="savedOpen = false" />
  </div>
</template>

<style scoped>
.dash { display: grid; grid-template-columns: minmax(0, 1fr); gap: 16px; padding: 30px 0 0; }
.hero { display: grid; gap: 8px; padding-bottom: 4px; }
.hero .dim { max-width: 720px; }

.legend {
  display: flex; flex-wrap: wrap; align-items: center; gap: 8px 18px; font-size: 12px;
  padding: 10px 14px; background: rgba(8, 12, 20, .6); box-shadow: inset 0 0 0 1px var(--border);
  clip-path: var(--chamfer-br);
}
.lg-title { font: 600 10.5px/1 var(--mono); text-transform: uppercase; letter-spacing: .2em; color: var(--yellow); }
.lg { display: inline-flex; align-items: center; gap: 8px; min-width: 0; }

.sec-title { margin-top: 10px; }
.test-link {
  display: flex; align-items: center; gap: 12px; padding: 12px 14px; color: var(--text); text-decoration: none;
  background: rgba(25, 230, 255, .04); box-shadow: inset 2px 0 0 var(--magenta), inset 0 0 0 1px var(--border); clip-path: var(--chamfer-br);
}
.test-link:hover { text-decoration: none; background: rgba(25, 230, 255, .08); }
.test-link > :deep(svg) { color: var(--magenta); flex: none; }
.test-link > span:nth-child(2) { display: grid; gap: 2px; flex: 1; }
.test-link .dim { font-size: 13px; }
.test-link .go { color: var(--accent); font-size: 12px; letter-spacing: .1em; text-transform: uppercase; white-space: nowrap; }

.cta { display: flex; align-items: center; gap: 14px; padding: 14px 16px; color: var(--text); text-decoration: none; box-shadow: inset 2px 0 0 var(--accent), inset 0 0 0 1px var(--accent-line); }
.cta:hover { text-decoration: none; background: rgba(25, 230, 255, .05); }
.cta > span:nth-child(2) { display: grid; gap: 2px; flex: 1; }
.cta .go { color: var(--accent); white-space: nowrap; font-size: 12px; letter-spacing: .1em; text-transform: uppercase; }

.subnav {
  position: sticky; top: 60px; z-index: 20; display: flex; align-items: center; gap: 12px; justify-content: space-between;
  padding: 8px 0; background: linear-gradient(180deg, rgba(5, 7, 12, .985), rgba(5, 7, 12, .96));
  border-bottom: 1px solid var(--border);
}
/* wide screens: every tab visible, wrapping to a second row if needed; phones: one scrolling row (see media query) */
.links { display: flex; flex-wrap: wrap; gap: 2px; min-width: 0; flex: 1; }
.links::-webkit-scrollbar { display: none; }
.links button {
  display: inline-flex; align-items: baseline; gap: 6px; flex: none; cursor: pointer;
  padding: 7px 10px; border: 0; background: transparent; color: var(--text-2); white-space: nowrap;
  font: 600 11.5px/1.2 var(--mono); text-transform: uppercase; letter-spacing: .1em;
  box-shadow: inset 0 -2px 0 transparent; transition: color .15s, box-shadow .15s, background-color .15s;
}
.links .num { font-size: 9.5px; color: var(--magenta); letter-spacing: 0; }
.links button:hover { color: var(--text); background: rgba(25, 230, 255, .05); }
.links button.on { color: var(--accent); background: var(--accent-soft); box-shadow: inset 0 -2px 0 var(--accent); }
.links button:focus-visible { outline: none; box-shadow: inset 0 0 0 2px var(--yellow); }

.toggle {
  display: flex; align-items: center; gap: 8px; cursor: pointer; white-space: nowrap; flex: none;
  font: 600 11px/1.2 var(--mono); text-transform: uppercase; letter-spacing: .1em; color: var(--text-2);
}
.toggle input {
  appearance: none; -webkit-appearance: none; margin: 0; flex: none; cursor: pointer;
  position: relative; width: 34px; height: 16px;
  background: var(--surface-3); box-shadow: inset 0 0 0 1px var(--border-strong);
  clip-path: polygon(4px 0, 100% 0, 100% calc(100% - 4px), calc(100% - 4px) 100%, 0 100%, 0 4px);
  transition: background-color .15s;
}
.toggle input::before {
  content: ''; position: absolute; top: 3px; left: 3px; width: 12px; height: 10px; background: var(--text-3);
  transition: transform .15s, background-color .15s;
}
.toggle input:checked { background: rgba(25, 230, 255, .2); box-shadow: inset 0 0 0 1px var(--accent); }
.toggle input:checked::before { transform: translateX(16px); background: var(--accent); box-shadow: 0 0 8px var(--accent); }
.toggle input:focus-visible { outline: none; box-shadow: inset 0 0 0 2px var(--yellow); }
.toggle:hover { color: var(--text); }

.sections { display: grid; grid-template-columns: minmax(0, 1fr); gap: 18px; counter-reset: sec; }
.sub-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(min(320px, 100%), 1fr)); gap: 12px; }
.sub {
  padding: 12px 14px; display: grid; gap: 6px;
  --cut: 10px;
  --frame: linear-gradient(135deg, var(--accent-line), var(--border) 30%);
  --fill: rgba(5, 8, 14, .85);
  --bracket: var(--border-strong);
}

.lims { margin: 0; padding: 0; list-style: none; display: grid; gap: 8px; color: var(--text-2); font-size: 14px; }
.lims li { display: flex; gap: 10px; align-items: baseline; min-width: 0; }
.tag {
  flex: none; font-size: 10.5px; font-weight: 700; padding: 2px 7px; text-transform: uppercase; letter-spacing: .08em;
  color: var(--yellow); background: var(--yellow-soft); box-shadow: inset 0 0 0 1px rgba(246, 233, 74, .3);
}
.more { font: 600 12px var(--mono); text-transform: uppercase; letter-spacing: .1em; justify-self: start; }

/* idle state — "awaiting scan" */
.empty { padding: 40px 24px 36px; display: grid; gap: 12px; justify-items: center; text-align: center; }
.reticle { position: relative; display: grid; place-items: center; width: 240px; max-width: 100%; height: 96px; margin-bottom: 6px; }
.reticle .ring {
  position: absolute; inset: 0;
  background:
    linear-gradient(var(--accent), var(--accent)) left top / 18px 2px no-repeat,
    linear-gradient(var(--accent), var(--accent)) left top / 2px 18px no-repeat,
    linear-gradient(var(--accent), var(--accent)) right top / 18px 2px no-repeat,
    linear-gradient(var(--accent), var(--accent)) right top / 2px 18px no-repeat,
    linear-gradient(var(--magenta), var(--magenta)) left bottom / 18px 2px no-repeat,
    linear-gradient(var(--magenta), var(--magenta)) left bottom / 2px 18px no-repeat,
    linear-gradient(var(--magenta), var(--magenta)) right bottom / 18px 2px no-repeat,
    linear-gradient(var(--magenta), var(--magenta)) right bottom / 2px 18px no-repeat,
    linear-gradient(90deg, transparent, rgba(25, 230, 255, .35), transparent) center / 100% 1px no-repeat;
  animation: reticle 2.8s ease-in-out infinite;
}
@keyframes reticle { 50% { inset: 8px 14px; opacity: .7; } }
.art { display: flex; gap: 18px; color: var(--accent); filter: drop-shadow(0 0 6px rgba(25, 230, 255, .55)); }
.empty h2 { font-size: clamp(18px, 3vw, 24px); }
.empty .dim { max-width: 620px; }
.empty ul { list-style: none; padding: 0; margin: 10px 0 0; display: grid; gap: 8px; text-align: left; }
.empty li { display: flex; gap: 10px; align-items: baseline; color: var(--text-2); }
.empty .ok { color: var(--c-exact); font-weight: 700; font-size: 12px; flex: none; }

@media (max-width: 760px) {
  .subnav { top: 77px; flex-wrap: wrap; }
  .links {
    flex-wrap: nowrap; overflow-x: auto; scrollbar-width: none; flex-basis: 100%;
    -webkit-mask-image: linear-gradient(90deg, #000 85%, transparent); mask-image: linear-gradient(90deg, #000 85%, transparent);
  }
  .sub-grid { grid-template-columns: minmax(0, 1fr); }
}
@media (max-width: 640px) {
  .legend { padding: 10px 12px; gap: 8px 12px; }
  .lg-title { width: 100%; }
  .empty { padding: 32px 16px 28px; }
  .art { gap: 12px; }
  .art :deep(svg) { width: 26px; height: 26px; }
}
</style>
